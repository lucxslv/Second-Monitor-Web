//! Supervisor do sidecar `SecondMonitor.Agent.exe` (C# .NET 8).
//!
//! Responsabilidades:
//! - Localizar o executavel do agente (sidecar instalado ou `dist/` em dev).
//! - Inicia-lo com `CREATE_NO_WINDOW` dentro de um Job Object
//!   `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` (nunca fica orfao na memoria).
//! - Detectar conflito de porta (5000 ocupada) com aviso claro em vez de travar.
//! - Reter os ultimos 500 logs stdout/stderr em buffer circular em memoria.

use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex, OnceLock};
use std::time::Duration;

use crate::job::{self, LineSink, TrackedChild};
use crate::ringbuf::RingBuffer;

/// Porta padrao do agente (Agent.HttpPort em appsettings.json).
pub const DEFAULT_AGENT_PORT: u16 = 5000;

/// Capacidade do ring buffer de logs do agente (500 linhas, por especificacao).
pub const LOG_RING_CAPACITY: usize = 500;

struct AgentState {
    child: Option<TrackedChild>,
    port: u16,
}

static AGENT: OnceLock<Mutex<AgentState>> = OnceLock::new();
static LOGS: OnceLock<Mutex<RingBuffer>> = OnceLock::new();

fn state() -> &'static Mutex<AgentState> {
    AGENT.get_or_init(|| {
        Mutex::new(AgentState {
            child: None,
            port: DEFAULT_AGENT_PORT,
        })
    })
}

fn logs() -> &'static Mutex<RingBuffer> {
    LOGS.get_or_init(|| Mutex::new(RingBuffer::new(LOG_RING_CAPACITY)))
}

/// Registra uma linha de log do agente no ring buffer em memoria.
pub fn push_log(line: String) {
    if let Ok(mut ring) = logs().lock() {
        ring.push_line(line);
    }
}

/// Copia das ultimas linhas de log do agente (stdout/stderr capturados).
pub fn get_agent_logs() -> Vec<String> {
    logs().lock().map(|r| r.snapshot()).unwrap_or_default()
}

/// Porta HTTP/WS atual do agente (5000 por padrao).
pub fn get_agent_port() -> u16 {
    state().lock().map(|s| s.port).unwrap_or(DEFAULT_AGENT_PORT)
}

/// `true` se o agente esta vivo sob supervisao deste app.
pub fn is_agent_running() -> bool {
    state()
        .lock()
        .map(|mut s| match &mut s.child {
            Some(child) => child.is_running(),
            None => false,
        })
        .unwrap_or(false)
}

/// Localiza o executavel do agente:
/// 1. sidecar empacotado (`<recurso>/sidecars/SecondMonitor.Agent.exe`);
/// 2. arvore ascendente do executavel atual — modo dev via `dist/SecondMonitor-Windows-x64`.
pub fn resolve_agent_exe(app: &tauri::AppHandle) -> Option<PathBuf> {
    use tauri::Manager;

    const AGENT_EXE: &str = "SecondMonitor.Agent.exe";
    let mut candidates: Vec<PathBuf> = Vec::new();

    if let Ok(resource_dir) = app.path().resource_dir() {
        candidates.push(resource_dir.join("sidecars").join(AGENT_EXE));
        candidates.push(resource_dir.join(AGENT_EXE));
    }

    if let Ok(me) = std::env::current_exe() {
        if let Some(dir) = me.parent().map(Path::to_path_buf) {
            candidates.push(dir.join("sidecars").join(AGENT_EXE));
            candidates.push(dir.join(AGENT_EXE));
            let mut ancestor = dir;
            for _ in 0..12 {
                candidates.push(
                    ancestor
                        .join("dist")
                        .join("SecondMonitor-Windows-x64")
                        .join(AGENT_EXE),
                );
                match ancestor.parent() {
                    Some(parent) => ancestor = parent.to_path_buf(),
                    None => break,
                }
            }
        }
    }

    candidates.into_iter().find(|p| p.is_file())
}

/// Inicia o agente silenciosamente (idempotente).
///
/// Erros claros: executavel ausente ou porta em uso por outro processo
/// (Review Focus 2 do plano — conflito de portas nunca trava em silencio).
pub fn start_agent(app: &tauri::AppHandle) -> Result<(), String> {
    if is_agent_running() {
        return Ok(());
    }

    let exe = resolve_agent_exe(app).ok_or_else(|| {
        "SecondMonitor.Agent.exe nao encontrado. Gere os sidecars com \
         scripts/build-installer.ps1 ou publique o agente com scripts/publish-agent.ps1 \
         e tente novamente."
            .to_string()
    })?;
    let dir = exe
        .parent()
        .map(Path::to_path_buf)
        .unwrap_or_else(|| PathBuf::from("."));
    let port = parse_port_from_appsettings(&dir).unwrap_or(DEFAULT_AGENT_PORT);

    if !job::is_port_available(port) {
        return Err(format!(
            "A porta {port} ja esta em uso por outro programa. Feche a instancia anterior \
             do Second Monitor (ou do Agente) antes de iniciar o servidor."
        ));
    }

    push_log(format!("[supervisor] iniciando agente: {}", exe.display()));

    // Config do painel (TURN Cloudflare) vira variavel de ambiente do agente —
    // o config do .NET vincula Agent__CloudflareTurn__* a secao Agent:CloudflareTurn.
    let host_config = crate::host_config::load();
    let agent_envs = crate::host_config::agent_env(&host_config);
    let has_turn = !agent_envs.is_empty();

    let sink: LineSink = Arc::new(|line: String| push_log(line));
    let tracked = job::spawn_with_job_object(
        &exe.to_string_lossy(),
        &[],
        Some(&dir),
        Some(sink),
        Some(&agent_envs),
    )?;
    if has_turn {
        push_log("[supervisor] TURN Cloudflare ativo (env repassado ao agente)".to_string());
    }

    {
        let mut s = state()
            .lock()
            .map_err(|_| "lock do supervisor envenenado".to_string())?;
        s.port = port;
        s.child = Some(tracked);
    }

    if !job::wait_for_port(port, Duration::from_secs(20)) {
        push_log(format!(
            "[supervisor] aviso: a porta {port} do agente nao respondeu em 20s"
        ));
    }

    Ok(())
}

/// Para o agente e a arvore dele (terminate do job + espera a porta liberar).
pub fn stop_agent() -> Result<(), String> {
    // Tira o filho do estado sob lock curto; espera FORA do lock para nao
    // travar consultas de status concorrentes da UI.
    let taken = {
        let mut s = state()
            .lock()
            .map_err(|_| "lock do supervisor envenenado".to_string())?;
        s.child.take()
    };

    if let Some(mut child) = taken {
        let port = get_agent_port();
        child.terminate_tree();
        let _ = job::wait_port_free(port, Duration::from_secs(5));
        push_log("[supervisor] agente finalizado".to_string());
    }

    Ok(())
}

/// Reinicia o agente (stop + start).
pub fn restart_agent(app: &tauri::AppHandle) -> Result<(), String> {
    stop_agent()?;
    start_agent(app)
}

/// Extrai `Agent.HttpPort` do `appsettings.json` ao lado do executavel do agente.
pub fn parse_port_from_appsettings(dir: &Path) -> Option<u16> {
    let text = std::fs::read_to_string(dir.join("appsettings.json")).ok()?;
    let value: serde_json::Value = serde_json::from_str(&text).ok()?;
    value.get("Agent")?.get("HttpPort")?.as_u64().map(|p| p as u16)
}
