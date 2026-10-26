//! Gerenciador de acesso remoto WAN via Cloudflare Quick Tunnel (`cloudflared`).
//!
//! Cria um túnel reverso HTTPS zero-config apontando para a porta local do
//! agente — sem abertura de portas no roteador e funcionando sob CGNAT.
//! O binário `cloudflared` roda como filho supervisionado em Job Object
//! kill-on-close (nunca fica órfão) e a URL pública `*.trycloudflare.com`
//! é capturada em tempo real da saída do processo.

use std::sync::{Arc, Mutex, OnceLock};
use std::time::{Duration, Instant};

use crate::agent_supervisor;
use crate::job::{self, LineSink, TrackedChild};

/// Sufixo das URLs de Quick Tunnel.
const TRYCLOUDFLARE_SUFFIX: &str = ".trycloudflare.com";

/// Tempo máximo esperando a URL pública aparecer na saída do cloudflared.
pub const TUNNEL_URL_TIMEOUT: Duration = Duration::from_secs(30);

struct TunnelState {
    child: Option<TrackedChild>,
    url: Option<String>,
}

static TUNNEL: OnceLock<Mutex<TunnelState>> = OnceLock::new();

fn state() -> &'static Mutex<TunnelState> {
    TUNNEL.get_or_init(|| {
        Mutex::new(TunnelState {
            child: None,
            url: None,
        })
    })
}

/// Estado do túnel para exibição na interface.
#[derive(serde::Serialize, Clone)]
pub struct TunnelStatus {
    /// `true` quando a URL pública está ativa.
    pub active: bool,
    /// URL pública HTTPS (`https://*.trycloudflare.com`).
    pub url: Option<String>,
    /// `true` enquanto o cloudflared sobe mas a URL ainda não saiu.
    pub starting: bool,
}

/// Extrai a URL `https://<subdomínio>.trycloudflare.com` de uma linha/saída
/// do cloudflared (tolerante às bordas de `|` do banner oficial).
///
/// Exemplo de linha real:
/// `... INF |  https://exemplo-random-4321.trycloudflare.com   |`
pub fn parse_tunnel_url(output: &str) -> Option<String> {
    for raw in output.split_whitespace() {
        let token = raw.trim_matches(|c: char| c == '|' || c == '\u{2502}' || c == '"');
        let Some(rest) = token.strip_prefix("https://") else {
            continue;
        };
        if !rest.ends_with(TRYCLOUDFLARE_SUFFIX) {
            continue;
        }
        let subdomain = &rest[..rest.len() - TRYCLOUDFLARE_SUFFIX.len()];
        let host_valido = !subdomain.is_empty()
            && subdomain
                .chars()
                .all(|c| c.is_ascii_alphanumeric() || c == '-');
        if host_valido {
            return Some(format!("https://{rest}"));
        }
    }
    None
}

/// Varre o `PATH` (separador `;`) procurando um executável.
fn which_in_path(name: &str) -> Option<String> {
    let path = std::env::var("PATH").ok()?;
    for dir in path.split(';') {
        if dir.is_empty() {
            continue;
        }
        let candidate = std::path::Path::new(dir).join(name);
        if candidate.is_file() {
            return Some(candidate.to_string_lossy().into_owned());
        }
    }
    None
}

/// Localiza o binário `cloudflared`: sidecars do bundle, pasta do executável,
/// instalação padrão em `Program Files (x86)` e por fim o `PATH`.
pub fn find_cloudflared(app: &tauri::AppHandle) -> Option<String> {
    use tauri::Manager;

    let mut candidates: Vec<std::path::PathBuf> = Vec::new();

    if let Ok(resource_dir) = app.path().resource_dir() {
        candidates.push(resource_dir.join("sidecars").join("cloudflared.exe"));
        candidates.push(resource_dir.join("cloudflared.exe"));
    }
    if let Ok(me) = std::env::current_exe() {
        if let Some(dir) = me.parent() {
            candidates.push(dir.join("sidecars").join("cloudflared.exe"));
            candidates.push(dir.join("cloudflared.exe"));
        }
    }
    candidates.push(std::path::PathBuf::from(
        r"C:\Program Files (x86)\cloudflared\cloudflared.exe",
    ));

    for candidate in &candidates {
        if candidate.is_file() {
            return Some(candidate.to_string_lossy().into_owned());
        }
    }
    which_in_path("cloudflared.exe").or_else(|| which_in_path("cloudflared"))
}

/// Argumentos do Quick Tunnel apontando para a porta local do agente.
fn cloudflared_args(target_port: u16) -> Vec<String> {
    vec![
        "tunnel".to_string(),
        "--url".to_string(),
        format!("http://localhost:{target_port}"),
        "--no-autoupdate".to_string(),
        // http2 força TCP/443 — mais compatível com CGNAT rígido que QUIC/UDP.
        "--protocol".to_string(),
        "http2".to_string(),
    ]
}

/// Inicia o túnel com o binário/argumentos informados e aguarda a URL pública.
/// (Público para os testes de integração usarem um binário falso.)
pub fn start_tunnel_with_args(binary: &str, args: &[String]) -> Result<String, String> {
    // Túnel já ativo? Devolve a URL existente (idempotente).
    if let Some(url) = get_remote_tunnel_url() {
        return Ok(url);
    }
    // Evita dois start concorrentes.
    {
        let s = state()
            .lock()
            .map_err(|_| "lock do túnel envenenado".to_string())?;
        if s.child.as_ref().is_some() {
            return Err("o túnel já está sendo iniciado".into());
        }
    }

    let sink: LineSink = Arc::new(|line: String| {
        agent_supervisor::push_log(format!("[túnel] {line}"));
        if let Some(url) = parse_tunnel_url(&line) {
            if let Ok(mut s) = state().lock() {
                s.url = Some(url);
            }
        }
    });

    let tracked = job::spawn_with_job_object(binary, args, None, Some(sink), None)?;

    {
        let mut s = state()
            .lock()
            .map_err(|_| "lock do túnel envenenado".to_string())?;
        s.url = None;
        s.child = Some(tracked);
    }

    agent_supervisor::push_log(format!("[túnel] iniciando cloudflared: {binary}"));

    let deadline = Instant::now() + TUNNEL_URL_TIMEOUT;
    loop {
        if let Some(url) = current_url_if_alive() {
            agent_supervisor::push_log(format!("[túnel] URL pública: {url}"));
            return Ok(url);
        }

        // cloudflared morreu antes de emitir a URL?
        let alive = state()
            .lock()
            .map(|mut s| s.child.as_mut().map(|c| c.is_running()).unwrap_or(false))
            .unwrap_or(false);
        if !alive {
            let _ = stop_remote_tunnel();
            return Err(
                "o cloudflared encerrou antes de criar o túnel — verifique os logs".into(),
            );
        }

        if Instant::now() >= deadline {
            let _ = stop_remote_tunnel();
            return Err(format!(
                "timeout de {}s esperando a URL do túnel — rede instável ou sem internet?",
                TUNNEL_URL_TIMEOUT.as_secs()
            ));
        }
        std::thread::sleep(Duration::from_millis(250));
    }
}

/// Inicia o Quick Tunnel com o binário localizado e a porta do agente.
pub fn start_tunnel_with_binary(binary: &str, target_port: u16) -> Result<String, String> {
    let args = cloudflared_args(target_port);
    start_tunnel_with_args(binary, &args)
}

/// Inicia o túnel remoto zero-config (localiza o cloudflared automaticamente).
///
/// Retorna a URL pública HTTPS (`https://*.trycloudflare.com`).
pub fn start_remote_tunnel(app: &tauri::AppHandle) -> Result<String, String> {
    let port = agent_supervisor::get_agent_port();
    let binary = find_cloudflared(app).ok_or_else(|| {
        "cloudflared não encontrado. Instale o Cloudflare Tunnel ou gere o instalador \
         com scripts/build-installer.ps1 para incluí-lo nos sidecars."
            .to_string()
    })?;
    start_tunnel_with_binary(&binary, port)
}

/// Encerra o túnel e o processo cloudflared (árvore inteira).
pub fn stop_remote_tunnel() -> Result<(), String> {
    let taken = {
        let mut s = state()
            .lock()
            .map_err(|_| "lock do túnel envenenado".to_string())?;
        (s.child.take(), s.url.take())
    };
    if let Some(mut child) = taken.0 {
        child.terminate_tree();
        if let Some(url) = taken.1 {
            agent_supervisor::push_log(format!("[túnel] túnel encerrado: {url}"));
        } else {
            agent_supervisor::push_log("[túnel] túnel encerrado".to_string());
        }
    }
    Ok(())
}

/// URL pública somente se o cloudflared ainda estiver vivo.
fn current_url_if_alive() -> Option<String> {
    let mut s = state().lock().ok()?;
    let alive = s.child.as_mut().map(|c| c.is_running()).unwrap_or(false);
    if alive {
        s.url.clone()
    } else {
        None
    }
}

/// URL pública do túnel ativo (ou `None`).
pub fn get_remote_tunnel_url() -> Option<String> {
    current_url_if_alive()
}

/// Estado consolidado do túnel para a interface.
pub fn tunnel_status() -> TunnelStatus {
    let Ok(mut s) = state().lock() else {
        return TunnelStatus { active: false, url: None, starting: false };
    };
    let alive = s.child.as_mut().map(|c| c.is_running()).unwrap_or(false);
    TunnelStatus {
        active: alive && s.url.is_some(),
        url: if alive { s.url.clone() } else { None },
        starting: alive && s.url.is_none(),
    }
}
