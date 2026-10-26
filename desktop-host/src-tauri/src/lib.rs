//! Second Monitor Desktop Host — biblioteca principal (Tauri v2).
//!
//! Modulos:
//! - [`job`]: util Win32 — Job Object com kill-on-close, CREATE_NO_WINDOW,
//!   captura de stdout/stderr e checagem de portas.
//! - [`ringbuf`]: buffer circular de logs em memoria.
//! - [`agent_supervisor`]: ciclo de vida do sidecar `SecondMonitor.Agent.exe`.

pub mod agent_supervisor;
pub mod commands;
pub mod host_config;
pub mod job;
pub mod ringbuf;
pub mod tunnel_manager;

use std::sync::atomic::{AtomicBool, Ordering};

use tauri::{
    menu::{MenuBuilder, MenuItemBuilder, PredefinedMenuItem},
    tray::{MouseButton, MouseButtonState, TrayIconBuilder, TrayIconEvent},
    App, AppHandle, Manager, WindowEvent,
};
use tauri_plugin_notification::NotificationExt;

/// Aviso de "minimizado para a bandeja" já exibido uma vez?
static AVISO_TRAY_EXIBIDO: AtomicBool = AtomicBool::new(false);

/// Ponto de entrada do app desktop.
pub fn run() {
    tauri::Builder::default()
        .plugin(tauri_plugin_autostart::init(
            tauri_plugin_autostart::MacosLauncher::LaunchAgent,
            None,
        ))
        .plugin(tauri_plugin_notification::init())
        .invoke_handler(tauri::generate_handler![
            commands::get_status,
            commands::get_agent_logs,
            commands::copy_pin,
            commands::copy_text,
            commands::get_network_addresses,
            commands::toggle_tunnel,
            commands::toggle_server,
            commands::restart_server,
            commands::toggle_autostart,
            commands::is_autostart_enabled,
            commands::install_driver,
            commands::get_turn_config,
            commands::set_turn_config,
        ])
        .setup(|app| {
            montar_tray(app)?;

            // Sobe o agente silenciosamente no arranque, sem travar o setup.
            let handle = app.handle().clone();
            std::thread::spawn(move || {
                if let Err(err) = agent_supervisor::start_agent(&handle) {
                    agent_supervisor::push_log(format!(
                        "[supervisor] erro ao iniciar o agente: {err}"
                    ));
                }
            });
            Ok(())
        })
        .on_window_event(|window, event| {
            // Review Focus 4: fechar [X] esconde para a bandeja, sem encerrar.
            if let WindowEvent::CloseRequested { api, .. } = event {
                if window.label() == "main" {
                    api.prevent_close();
                    let _ = window.hide();
                    if !AVISO_TRAY_EXIBIDO.swap(true, Ordering::Relaxed) {
                        let _ = window
                            .app_handle()
                            .notification()
                            .builder()
                            .title("Second Monitor continua rodando")
                            .body("O painel foi minimizado para a bandeja (perto do relógio do Windows).")
                            .show();
                    }
                }
            }
        })
        .run(tauri::generate_context!())
        .expect("falha ao iniciar o Second Monitor Desktop Host");
}

/// Mostra, restaura e foca a janela principal.
fn mostrar_janela_principal(app: &AppHandle) {
    if let Some(janela) = app.get_webview_window("main") {
        let _ = janela.unminimize();
        let _ = janela.show();
        let _ = janela.set_focus();
    }
}

fn notificar(app: &AppHandle, titulo: &str, corpo: &str) {
    let _ = app.notification().builder().title(titulo).body(corpo).show();
}

/// Monta o System Tray: menu de contexto + clique esquerdo abre o painel.
fn montar_tray(app: &App) -> tauri::Result<()> {
    let abrir = MenuItemBuilder::with_id("abrir", "Abrir painel").build(app)?;
    let copiar_pin = MenuItemBuilder::with_id("copiar_pin", "Copiar PIN").build(app)?;
    let copiar_link =
        MenuItemBuilder::with_id("copiar_link", "Copiar link de conexão").build(app)?;
    let reiniciar = MenuItemBuilder::with_id("reiniciar", "Reiniciar servidor").build(app)?;
    let separador = PredefinedMenuItem::separator(app)?;
    let sair = MenuItemBuilder::with_id("sair", "Sair").build(app)?;

    let menu = MenuBuilder::new(app)
        .items(&[&abrir, &copiar_pin, &copiar_link, &reiniciar, &separador, &sair])
        .build()?;

    let _tray = TrayIconBuilder::with_id("second-monitor")
        .icon(app.default_window_icon().expect("ícone padrão ausente").clone())
        .menu(&menu)
        .show_menu_on_left_click(false)
        .tooltip("Second Monitor — Host")
        .on_menu_event(|app, event| match event.id().as_ref() {
            "abrir" => mostrar_janela_principal(app),
            "copiar_pin" => match commands::fetch_pin().pin {
                Some(pin) => {
                    if commands::set_clipboard(&pin).is_ok() {
                        notificar(app, "Second Monitor", "PIN copiado para a área de transferência.");
                    }
                }
                None => notificar(app, "Second Monitor", "PIN indisponível — o servidor está parado."),
            },
            "copiar_link" => {
                let link = tunnel_manager::get_remote_tunnel_url()
                    .or_else(|| commands::local_urls().into_iter().next());
                match link {
                    Some(link) => {
                        if commands::set_clipboard(&link).is_ok() {
                            notificar(app, "Second Monitor", "Link copiado para a área de transferência.");
                        }
                    }
                    None => notificar(app, "Second Monitor", "Nenhum link disponível."),
                }
            }
            "reiniciar" => {
                let handle = app.clone();
                std::thread::spawn(move || {
                    if let Err(err) = agent_supervisor::restart_agent(&handle) {
                        agent_supervisor::push_log(format!("[supervisor] erro ao reiniciar: {err}"));
                    }
                });
            }
            "sair" => {
                // Encerramento limpo: derruba túnel + agente antes de sair.
                let _ = tunnel_manager::stop_remote_tunnel();
                let _ = agent_supervisor::stop_agent();
                app.exit(0);
            }
            _ => {}
        })
        .on_tray_icon_event(|tray, event| {
            // Clique simples (esquerdo) mostra/oculta o painel.
            if let TrayIconEvent::Click {
                button: MouseButton::Left,
                button_state: MouseButtonState::Up,
                ..
            } = event
            {
                mostrar_janela_principal(tray.app_handle());
            }
        })
        .build(app)?;

    Ok(())
}
