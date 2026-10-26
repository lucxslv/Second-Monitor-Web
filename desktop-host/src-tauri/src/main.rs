// Second Monitor Desktop Host — Tauri v2
// Entrada binaria fina; toda a logica vive na crate de biblioteca.
//
// GUI subsystem SEMPRE (debug incluso): app de bandeja/painel nunca abre
// terminal — em debug o cargo run sem console alocava uma janela conhost do
// Windows ao lado do painel. Logs ficam no painel ("Ver logs do agente").
#![windows_subsystem = "windows"]

fn main() {
    second_monitor_desktop_host::run()
}
