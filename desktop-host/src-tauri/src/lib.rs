//! Second Monitor Desktop Host — biblioteca principal (Tauri v2).
//!
//! Modulos:
//! - [`job`]: util Win32 — Job Object com kill-on-close, CREATE_NO_WINDOW,
//!   captura de stdout/stderr e checagem de portas.
//! - [`ringbuf`]: buffer circular de logs em memoria.
//! - [`agent_supervisor`]: ciclo de vida do sidecar `SecondMonitor.Agent.exe`.

pub mod agent_supervisor;
pub mod job;
pub mod ringbuf;
pub mod tunnel_manager;

/// Ponto de entrada do app desktop.
pub fn run() {
    tauri::Builder::default()
        .plugin(tauri_plugin_autostart::init(
            tauri_plugin_autostart::MacosLauncher::LaunchAgent,
            None,
        ))
        .run(tauri::generate_context!())
        .expect("falha ao iniciar o Second Monitor Desktop Host");
}
