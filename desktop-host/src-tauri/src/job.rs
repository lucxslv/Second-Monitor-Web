//! Utilidades de processo Win32: Job Object com `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`,
//! criacao de filhos sem janela (`CREATE_NO_WINDOW`), captura assincrona de
//! stdout/stderr e verificacao de portas TCP.

use std::io::{BufRead, BufReader};
use std::os::windows::io::AsRawHandle;
use std::os::windows::process::CommandExt;
use std::path::Path;
use std::process::{Child, Command, Stdio};
use std::sync::Arc;
use std::thread;
use std::time::{Duration, Instant};


use windows_sys::Win32::Foundation::{CloseHandle, GetLastError, HANDLE};
use windows_sys::Win32::System::JobObjects::{
    AssignProcessToJobObject, CreateJobObjectW, JobObjectExtendedLimitInformation,
    SetInformationJobObject, TerminateJobObject, JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE,
    JOBOBJECT_EXTENDED_LIMIT_INFORMATION,
};

/// Flag Win32 `CREATE_NO_WINDOW` (0x08000000) — o filho nunca abre console.
pub const CREATION_FLAGS_NO_WINDOW: u32 = 0x0800_0000;

/// Handle de um Job Object Win32 com kill-on-close garantido pelo kernel.
pub struct JobHandle(HANDLE);

// SAFETY: `JobHandle` e apenas um valor de handle Win32, nao vinculado a thread
// criadora. Todas as operacoes (`assign_process`, `terminate`, `Drop`) sao
// chamadas FFI imutaveis seguras de qualquer thread; o acesso concorrente e
// serializado pelo `Mutex` do chamador.
unsafe impl Send for JobHandle {}
unsafe impl Sync for JobHandle {}

impl JobHandle {
    /// Handle "vazio" (ja liberado) — usado apenas para trocar o campo no Drop.
    fn released() -> Self {
        Self(std::ptr::null_mut())
    }

    /// Cria um Job Object com `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`.
    ///
    /// Garantia do kernel: quando este handle for fechado (inclusive por
    /// encerramento abrupto do processo dono), TODOS os processos associados
    /// sao finalizados imediatamente — sem orfaos.
    pub fn create_kill_on_close() -> Result<Self, String> {
        unsafe {
            let job = CreateJobObjectW(std::ptr::null(), std::ptr::null());
            if job.is_null() {
                return Err(format!(
                    "CreateJobObjectW falhou (GetLastError={})",
                    GetLastError()
                ));
            }
            let mut info: JOBOBJECT_EXTENDED_LIMIT_INFORMATION = std::mem::zeroed();
            info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            let ok = SetInformationJobObject(
                job,
                JobObjectExtendedLimitInformation,
                &info as *const _ as *const core::ffi::c_void,
                std::mem::size_of::<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>() as u32,
            );
            if ok == 0 {
                let err = GetLastError();
                CloseHandle(job);
                return Err(format!(
                    "SetInformationJobObject(KILL_ON_JOB_CLOSE) falhou (GetLastError={err})"
                ));
            }
            Ok(Self(job))
        }
    }

    /// Associa um processo filho ao job.
    pub fn assign_process(&self, child: &Child) -> Result<(), String> {
        unsafe {
            if AssignProcessToJobObject(self.0, child.as_raw_handle()) == 0 {
                return Err(format!(
                    "AssignProcessToJobObject falhou (GetLastError={})",
                    GetLastError()
                ));
            }
        }
        Ok(())
    }

    /// Encerra imediatamente todos os processos do job.
    pub fn terminate(&self) {
        unsafe { TerminateJobObject(self.0, 1) };
    }
}

impl Drop for JobHandle {
    fn drop(&mut self) {
        if !self.0.is_null() {
            unsafe { CloseHandle(self.0) };
        }
    }
}

/// Processo filho rastreado: acesso ao `Child` + job associado.
pub struct TrackedChild {
    pub child: Child,
    job: JobHandle,
}

impl TrackedChild {
    pub fn pid(&self) -> u32 {
        self.child.id()
    }

    /// `true` enquanto o processo nao tiver terminado.
    pub fn is_running(&mut self) -> bool {
        self.child.try_wait().map(|o| o.is_none()).unwrap_or(false)
    }

    /// Encerra a arvore inteira do job e espera o filho morrer — com limite.
    ///
    /// Nunca espera indefinidamente: após 3s devolve o controle (o Drop do
    /// TrackedChild fecha o handle do job e o KILL_ON_JOB_CLOSE do kernel
    /// finaliza qualquer remanescente).
    pub fn terminate_tree(&mut self) {
        self.job.terminate();
        let deadline = Instant::now() + Duration::from_secs(3);
        while self
            .child
            .try_wait()
            .map(|status| status.is_none())
            .unwrap_or(false)
        {
            if Instant::now() >= deadline {
                break;
            }
            thread::sleep(Duration::from_millis(50));
        }
    }

    /// Fecha o handle do job, disparando o kill automatico do kernel.
    pub fn close_job_handle(&mut self) {
        let old = std::mem::replace(&mut self.job, JobHandle::released());
        drop(old);
    }
}

/// Callback por linha capturada de stdout/stderr do filho.
pub type LineSink = Arc<dyn Fn(String) + Send + Sync>;

/// Inicia `program` com `CREATE_NO_WINDOW`, dentro de um Job Object
/// kill-on-close, capturando stdout/stderr assincronamente via `on_line`.
/// `env` adiciona variaveis de ambiente ao processo (ex.: config do agente .NET).
pub fn spawn_with_job_object(
    program: &str,
    args: &[String],
    current_dir: Option<&Path>,
    on_line: Option<LineSink>,
    env: Option<&[(String, String)]>,
) -> Result<TrackedChild, String> {
    let job = JobHandle::create_kill_on_close()?;

    let mut cmd = Command::new(program);
    cmd.args(args)
        .creation_flags(CREATION_FLAGS_NO_WINDOW)
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped());
    if let Some(dir) = current_dir {
        cmd.current_dir(dir);
    }
    if let Some(vars) = env {
        cmd.envs(vars.iter().cloned());
    }

    let mut child = cmd
        .spawn()
        .map_err(|e| format!("falha ao iniciar `{program}`: {e}"))?;

    if let Err(err) = job.assign_process(&child) {
        // Nunca vazar um processo fora do job: mata imediatamente.
        let _ = child.kill();
        let _ = child.wait();
        return Err(err);
    }

    if let Some(sink) = on_line {
        if let Some(stdout) = child.stdout.take() {
            spawn_pipe_reader(stdout, "out", sink.clone());
        }
        if let Some(stderr) = child.stderr.take() {
            spawn_pipe_reader(stderr, "err", sink);
        }
    }

    Ok(TrackedChild { child, job })
}

/// Timeout máximo de cada tentativa de conexão TCP (loopback). Um socket em
/// desmontagem (processo sendo morto) aceita o SYN e nunca responde — a
/// conexão padrão trava ~21s; com isso, no máximo 300ms.
const TCP_PROBE_TIMEOUT: Duration = Duration::from_millis(300);

/// Conecta em 127.0.0.1:port com timeout curto.
fn try_connect(port: u16) -> std::io::Result<std::net::TcpStream> {
    let addr = std::net::SocketAddr::from(([127, 0, 0, 1], port));
    std::net::TcpStream::connect_timeout(&addr, TCP_PROBE_TIMEOUT)
}

/// `true` se nada esta escutando na porta em loopback (porta disponivel).
pub fn is_port_available(port: u16) -> bool {
    try_connect(port).is_err()
}

/// Espera ate algum processo aceitar conexoes na porta, com timeout.
pub fn wait_for_port(port: u16, timeout: Duration) -> bool {
    let deadline = Instant::now() + timeout;
    loop {
        if try_connect(port).is_ok() {
            return true;
        }
        if Instant::now() >= deadline {
            return false;
        }
        thread::sleep(Duration::from_millis(200));
    }
}

/// Espera a porta ficar livre (processo que a ocupava finalizado), com timeout.
pub fn wait_port_free(port: u16, timeout: Duration) -> bool {
    let deadline = Instant::now() + timeout;
    loop {
        if is_port_available(port) {
            return true;
        }
        if Instant::now() >= deadline {
            return false;
        }
        thread::sleep(Duration::from_millis(100));
    }
}

/// Thread de leitura de pipe (stdout/stderr) com callback por linha.
fn spawn_pipe_reader<R: std::io::Read + Send + 'static>(
    pipe: R,
    prefix: &'static str,
    sink: LineSink,
) {
    thread::spawn(move || {
        // Lê bytes e converte com perda: `lines()` devolvia erro em linha que
        // não fosse UTF-8 válido (acentos na página de código do console) e
        // ela sumia do log.
        let mut reader = BufReader::new(pipe);
        let mut buf = Vec::new();
        loop {
            buf.clear();
            match reader.read_until(b'\n', &mut buf) {
                Ok(0) | Err(_) => break,
                Ok(_) => {
                    let line = String::from_utf8_lossy(&buf);
                    let trimmed = line.trim_end();
                    if !trimmed.is_empty() {
                        sink(format!("[{prefix}] {trimmed}"));
                    }
                }
            }
        }
    });
}
