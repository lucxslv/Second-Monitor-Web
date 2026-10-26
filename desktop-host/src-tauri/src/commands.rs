//! Comandos IPC expostos ao painel WebView (Task 4 do plano Tauri).
//!
//! Consulta o agente localmente via HTTP loopback (o endpoint `/api/pin`
//! nega acesso externo), gerencia túnel/autostart/driver e fornece o estado
//! consolidado para o polling da interface.

use std::time::Duration;

use serde::Serialize;
use tauri::{AppHandle, Manager};
use tauri_plugin_autostart::ManagerExt;

use crate::agent_supervisor;
use crate::host_config;
use crate::job;
use crate::tunnel_manager;

/// Cliente HTTP com timeout curto (900ms) para consultas locais ao agente.
fn http() -> ureq::Agent {
    ureq::AgentBuilder::new()
        .timeout(Duration::from_millis(900))
        .build()
}

fn base_url() -> String {
    format!("http://127.0.0.1:{}", agent_supervisor::get_agent_port())
}

// ---------------------------------------------------------------------------
// Consultas ao agente (loopback)
// ---------------------------------------------------------------------------

#[derive(Serialize, Clone)]
pub struct PinPayload {
    pub pin: Option<String>,
    pub expires_at_utc: Option<String>,
}

/// Busca o PIN ativo via loopback (o endpoint nega acesso externo).
pub fn fetch_pin() -> PinPayload {
    if !agent_supervisor::is_agent_running() {
        return PinPayload { pin: None, expires_at_utc: None };
    }
    let url = format!("{}/api/pin", base_url());
    match http().get(&url).call() {
        Ok(resp) => match resp.into_json::<serde_json::Value>() {
            Ok(v) => PinPayload {
                pin: v.get("pin").and_then(|p| p.as_str()).map(str::to_owned),
                expires_at_utc: v
                    .get("expiresAtUtc")
                    .and_then(|p| p.as_str())
                    .map(str::to_owned),
            },
            Err(_) => PinPayload { pin: None, expires_at_utc: None },
        },
        Err(_) => PinPayload { pin: None, expires_at_utc: None },
    }
}

#[derive(Default)]
struct HealthPayload {
    session_state: Option<String>,
    driver_installed: Option<bool>,
    driver_name: Option<String>,
    virtual_display_active: Option<bool>,
}

fn fetch_health() -> HealthPayload {
    if !agent_supervisor::is_agent_running() {
        return HealthPayload::default();
    }
    let url = format!("{}/api/health", base_url());
    let Ok(resp) = http().get(&url).call() else {
        return HealthPayload::default();
    };
    let Ok(v) = resp.into_json::<serde_json::Value>() else {
        return HealthPayload::default();
    };
    HealthPayload {
        session_state: v.get("sessionState").and_then(|s| s.as_str()).map(str::to_owned),
        driver_installed: v.get("virtualDisplaySupported").and_then(|s| s.as_bool()),
        driver_name: v.get("virtualDisplayDriverName").and_then(|s| s.as_str()).map(str::to_owned),
        virtual_display_active: v.get("virtualDisplayActive").and_then(|s| s.as_bool()),
    }
}

// ---------------------------------------------------------------------------
// Endereços locais
// ---------------------------------------------------------------------------

/// Endereço IPv4 local com classificação de alcançabilidade.
#[derive(serde::Serialize, Clone)]
pub struct LocalAddress {
    pub ip: String,
    /// `true` = adaptador com gateway padrão (rede real: Wi-Fi/Ethernet,
    /// alcançável de outras máquinas). VirtualBox/WSL/host-only ficam `false`.
    pub primary: bool,
}

/// Enumera adaptadores via `GetAdaptersAddresses` e coleta os IPv4 de cada
/// um, marcando quem tem gateway padrão (rede real) — adaptadores virtuais
/// (VirtualBox host-only, WSL, Hyper-V) não têm gateway.
fn adapter_ipv4s() -> Vec<LocalAddress> {
    use windows_sys::Win32::NetworkManagement::IpHelper::{
        GetAdaptersAddresses, IP_ADAPTER_ADDRESSES_LH, IP_ADAPTER_UNICAST_ADDRESS_LH,
    };
    use windows_sys::Win32::Networking::WinSock::SOCKADDR_IN;

    const AF_INET: u32 = 2;
    const GAA_FLAGS: u32 =
        0x02 | 0x04 | 0x08 | 0x80; // SKIP_ANYCAST | SKIP_MULTICAST | SKIP_DNS_SERVER | INCLUDE_GATEWAYS
    const ERROR_BUFFER_OVERFLOW: u32 = 111;
    const IF_OPER_STATUS_UP: i32 = 1;
    const IF_TYPE_SOFTWARE_LOOPBACK: u32 = 24;

    let mut size: u32 = 16 * 1024;
    let mut buffer: Vec<u8> = vec![0u8; size as usize];
    loop {
        let rc = unsafe {
            GetAdaptersAddresses(
                AF_INET,
                GAA_FLAGS,
                std::ptr::null_mut(),
                buffer.as_mut_ptr() as *mut IP_ADAPTER_ADDRESSES_LH,
                &mut size,
            )
        };
        if rc == ERROR_BUFFER_OVERFLOW {
            buffer = vec![0u8; size as usize];
            continue;
        }
        if rc != 0 {
            return Vec::new(); // sem adaptadores utilizáveis
        }
        break;
    }

    let mut out = Vec::new();
    let mut adapter = buffer.as_ptr() as *const IP_ADAPTER_ADDRESSES_LH;
    while !adapter.is_null() {
        let a = unsafe { &*adapter };
        adapter = a.Next;

        if a.IfType == IF_TYPE_SOFTWARE_LOOPBACK || a.OperStatus != IF_OPER_STATUS_UP {
            continue;
        }
        let has_gateway = !a.FirstGatewayAddress.is_null();

        let mut unicast = a.FirstUnicastAddress as *const IP_ADAPTER_UNICAST_ADDRESS_LH;
        while !unicast.is_null() {
            let ua = unsafe { &*unicast };
            unicast = ua.Next;
            let sockaddr = ua.Address.lpSockaddr as *const SOCKADDR_IN;
            if sockaddr.is_null() {
                continue;
            }
            let sin = unsafe { &*sockaddr };
            if sin.sin_family != AF_INET as u16 {
                continue;
            }
            // Endianness-proof: lê os 4 octetos na ordem da rede.
            let octets = unsafe {
                std::slice::from_raw_parts(&sin.sin_addr as *const _ as *const u8, 4)
            };
            out.push(LocalAddress {
                ip: format!("{}.{}.{}.{}", octets[0], octets[1], octets[2], octets[3]),
                primary: has_gateway,
            });
        }
    }
    out
}

/// IPs IPv4 ordenados por alcançabilidade na LAN: gateway primeiro, APIPA fora.
///
/// APIPA (`169.254.*`) nunca é roteável para outra máquina; adaptadores com
/// gateway (Wi-Fi/Ethernet reais) vêm primeiro — é o endereço que o QR Code
/// e o topo da lista usam.
pub fn local_ipv4s() -> Vec<String> {
    let mut list = adapter_ipv4s();
    list.retain(|a| !a.ip.starts_with("169.254."));
    list.sort_by_key(|a| !a.primary);
    list.into_iter().map(|a| a.ip).collect()
}

/// URLs LAN (`http://<ip>:<porta>`) para conectar no Wi-Fi local,
/// com a rede principal primeiro.
pub fn local_urls() -> Vec<String> {
    let port = agent_supervisor::get_agent_port();
    local_ipv4s()
        .into_iter()
        .map(|ip| format!("http://{ip}:{port}"))
        .collect()
}

// ---------------------------------------------------------------------------
// Clipboard
// ---------------------------------------------------------------------------

/// Escreve texto na área de transferência (usado pela UI e pelo menu do tray).
pub fn set_clipboard(text: &str) -> Result<(), String> {
    let mut clipboard = arboard::Clipboard::new().map_err(|e| format!("clipboard: {e}"))?;
    clipboard
        .set_text(text.to_string())
        .map_err(|e| format!("clipboard: {e}"))
}

// ---------------------------------------------------------------------------
// Estado consolidado
// ---------------------------------------------------------------------------

#[derive(Serialize)]
pub struct StatusPayload {
    pub agent_running: bool,
    pub port: u16,
    pub port_conflict: Option<String>,
    pub pin: Option<String>,
    pub pin_expires_at_utc: Option<String>,
    pub session_state: Option<String>,
    pub driver_installed: Option<bool>,
    pub driver_name: Option<String>,
    pub virtual_display_active: Option<bool>,
    pub local_urls: Vec<String>,
    pub tunnel: tunnel_manager::TunnelStatus,
    pub autostart_enabled: bool,
    pub version: String,
}

/// Estado consolidado do host: agente, PIN, driver, túnel e autostart
/// (polling da interface a cada 2s).
///
/// ASSÍNCRONO DE PROPÓSITO: no Tauri v2, comandos síncronos rodam na thread
/// principal — HTTP ao agente (até 900ms), enumeração FFI de adaptadores e
/// probes de porta travariam a janela inteira (congelamento ao parar/iniciar
/// o servidor). Com spawn_blocking, nada pesado toca a main thread.
#[tauri::command]
pub async fn get_status(app: AppHandle) -> Result<StatusPayload, String> {
    tauri::async_runtime::spawn_blocking(move || get_status_blocking(app))
        .await
        .map_err(|e| format!("join: {e}"))
}

fn get_status_blocking(app: AppHandle) -> StatusPayload {
    let running = agent_supervisor::is_agent_running();
    let port = agent_supervisor::get_agent_port();
    let health = fetch_health();
    let pin = fetch_pin();

    // Review Focus 2: conflito de portas vira aviso claro na interface.
    let port_conflict = (!running && !job::is_port_available(port)).then(|| {
        format!(
            "A porta {port} está em uso por outro programa — feche a instância \
             anterior do Second Monitor (ou do Agente) antes de iniciar."
        )
    });

    StatusPayload {
        agent_running: running,
        port,
        port_conflict,
        pin: pin.pin,
        pin_expires_at_utc: pin.expires_at_utc,
        session_state: health.session_state,
        driver_installed: health.driver_installed,
        driver_name: health.driver_name,
        virtual_display_active: health.virtual_display_active,
        local_urls: local_urls(),
        tunnel: tunnel_manager::tunnel_status(),
        autostart_enabled: is_autostart_enabled_inner(&app),
        version: env!("CARGO_PKG_VERSION").to_string(),
    }
}

/// Últimas linhas de log do agente (ring buffer de 500 linhas em memória).
#[tauri::command]
pub fn get_agent_logs() -> Vec<String> {
    agent_supervisor::get_agent_logs()
}

/// Copia o PIN atual para a área de transferência (assíncrono: o clipboard do
/// Windows pode reter o lock por outro app, e o fetch do PIN é HTTP).
#[tauri::command]
pub async fn copy_pin() -> Result<String, String> {
    tauri::async_runtime::spawn_blocking(|| {
        let pin = fetch_pin()
            .pin
            .ok_or("PIN indisponível — o servidor está parado")?;
        set_clipboard(&pin).map(|_| pin)
    })
    .await
    .map_err(|e| format!("join: {e}"))?
}

/// Copia texto arbitrário (links de conexão etc) — assíncrono pelo mesmo motivo.
#[tauri::command]
pub async fn copy_text(text: String) -> Result<(), String> {
    tauri::async_runtime::spawn_blocking(move || set_clipboard(&text))
        .await
        .map_err(|e| format!("join: {e}"))?
}

/// Lista de endereços IPv4 locais da máquina (FFI — fora da main thread).
#[tauri::command]
pub async fn get_network_addresses() -> Vec<String> {
    tauri::async_runtime::spawn_blocking(local_ipv4s)
        .await
        .unwrap_or_default()
}

// ---------------------------------------------------------------------------
// Ações (assíncronas para nunca congelar a interface)
// ---------------------------------------------------------------------------

/// Liga/desliga o túnel remoto fora de casa (Review Focus 3: erro de rede
/// retorna mensagem clara; a UI segue responsiva).
#[tauri::command]
pub async fn toggle_tunnel(
    app: AppHandle,
    enable: bool,
) -> Result<tunnel_manager::TunnelStatus, String> {
    if enable {
        let handle = app.clone();
        tauri::async_runtime::spawn_blocking(move || tunnel_manager::start_remote_tunnel(&handle))
            .await
            .map_err(|e| format!("join: {e}"))??;
    } else {
        tunnel_manager::stop_remote_tunnel()?;
    }
    Ok(tunnel_manager::tunnel_status())
}

/// Inicia/para o servidor (agente .NET) sem travar a UI.
#[tauri::command]
pub async fn toggle_server(app: AppHandle, start: bool) -> Result<bool, String> {
    let handle = app.clone();
    tauri::async_runtime::spawn_blocking(move || {
        if start {
            agent_supervisor::start_agent(&handle)?;
        } else {
            agent_supervisor::stop_agent()?;
        }
        Ok::<(), String>(())
    })
    .await
    .map_err(|e| format!("join: {e}"))??;
    Ok(agent_supervisor::is_agent_running())
}

/// Reinicia o servidor (agente .NET) sem travar a UI.
#[tauri::command]
pub async fn restart_server(app: AppHandle) -> Result<bool, String> {
    let handle = app.clone();
    tauri::async_runtime::spawn_blocking(move || {
        agent_supervisor::restart_agent(&handle).map(|_| agent_supervisor::is_agent_running())
    })
    .await
    .map_err(|e| format!("join: {e}"))?
}

// ---------------------------------------------------------------------------
// Iniciar com o Windows (registro Run via tauri-plugin-autostart)
// ---------------------------------------------------------------------------

fn is_autostart_enabled_inner(app: &AppHandle) -> bool {
    app.autolaunch().is_enabled().unwrap_or(false)
}

/// Marca/desmarca "Iniciar com o Windows" no registro Run do usuário.
#[tauri::command]
pub fn toggle_autostart(app: AppHandle, enable: bool) -> Result<bool, String> {
    let autostart = app.autolaunch();
    if enable {
        autostart.enable().map_err(|e| e.to_string())?;
    } else {
        autostart.disable().map_err(|e| e.to_string())?;
    }
    autostart.is_enabled().map_err(|e| e.to_string())
}

#[tauri::command]
pub fn is_autostart_enabled(app: AppHandle) -> bool {
    is_autostart_enabled_inner(&app)
}

// ---------------------------------------------------------------------------
// Driver de tela virtual (elevação UAC)
// ---------------------------------------------------------------------------

/// Dispara a instalação do driver de tela virtual com elevação UAC do Windows.
///
/// A elevação roda em thread separada via ShellExecuteW("runas"): o prompt
/// UAC aparece sem congelar a thread da interface (Review Focus 5).
#[tauri::command]
pub fn install_driver(app: AppHandle) -> Result<String, String> {
    let script = resolve_driver_script(&app).ok_or_else(|| {
        "Script de instalação do driver não encontrado \
         (virtual-display/scripts/install-virtual-display.ps1)"
            .to_string()
    })?;
    std::thread::spawn(move || run_elevated_powershell(&script));
    Ok("Elevação UAC disparada — confirme o prompt do Windows".to_string())
}

/// Localiza o script de instalação do driver (sidecar do bundle ou repo em dev).
fn resolve_driver_script(app: &AppHandle) -> Option<std::path::PathBuf> {
    const REL_SCRIPT: &str = "scripts/install-virtual-display.ps1";
    let mut candidates: Vec<std::path::PathBuf> = Vec::new();

    if let Ok(resource_dir) = app.path().resource_dir() {
        candidates.push(resource_dir.join("sidecars").join("virtual-display").join(REL_SCRIPT));
    }
    if let Ok(me) = std::env::current_exe() {
        if let Some(dir) = me.parent() {
            candidates.push(dir.join("sidecars").join("virtual-display").join(REL_SCRIPT));
            let mut ancestor = dir.to_path_buf();
            for _ in 0..12 {
                candidates.push(ancestor.join("virtual-display").join(REL_SCRIPT));
                match ancestor.parent() {
                    Some(parent) => ancestor = parent.to_path_buf(),
                    None => break,
                }
            }
        }
    }
    candidates.into_iter().find(|p| p.is_file())
}

/// Le a configuracao de TURN Cloudflare salva pelo painel (vazio = desligado).
#[tauri::command]
pub fn get_turn_config() -> host_config::HostConfig {
    host_config::load()
}

/// Salva as credenciais do Cloudflare Realtime TURN e reinicia o agente para
/// aplicar (as variaveis de ambiente so existem no spawn). Erro de restart nao
/// descarta o save — a config vale do proximo arranque.
#[tauri::command]
pub fn set_turn_config(
    key_id: String,
    api_token: String,
    app: AppHandle,
) -> Result<String, String> {
    let config = host_config::HostConfig {
        cf_turn_key_id: key_id,
        cf_turn_api_token: api_token,
    };
    host_config::save(&config)?;
    agent_supervisor::push_log(
        "[supervisor] configuracao TURN atualizada; reiniciando o agente para aplicar"
            .to_string(),
    );

    match agent_supervisor::restart_agent(&app) {
        Ok(()) => Ok("Config TURN salva e agente reiniciado.".to_string()),
        Err(err) => Ok(format!(
            "Config TURN salva, mas o agente nao reiniciou agora: {err} (vale do proximo arranque)"
        )),
    }
}

/// Executa o PowerShell elevado via ShellExecuteW("runas") — mostra o prompt UAC.
fn run_elevated_powershell(script: &std::path::Path) {
    use std::os::windows::ffi::OsStrExt;
    use windows_sys::Win32::UI::Shell::ShellExecuteW;
    use windows_sys::Win32::UI::WindowsAndMessaging::SW_SHOW;

    let to_wide = |s: &str| -> Vec<u16> {
        std::ffi::OsStr::new(s).encode_wide().chain(Some(0)).collect()
    };
    let verb = to_wide("runas");
    let file = to_wide("powershell.exe");
    let params = to_wide(&format!("-NoProfile -ExecutionPolicy Bypass -File \"{}\"", script.display()));

    let result = unsafe {
        ShellExecuteW(
            std::ptr::null_mut(),
            verb.as_ptr(),
            file.as_ptr(),
            params.as_ptr(),
            std::ptr::null(),
            SW_SHOW,
        )
    };
    // HINSTANCE > 32 = sucesso; menor indica UAC cancelado ou falha.
    if result as usize <= 32 {
        agent_supervisor::push_log(format!(
            "[driver] elevação UAC cancelada ou falhou (ShellExecuteW={:#x})",
            result as usize
        ));
    }
}
