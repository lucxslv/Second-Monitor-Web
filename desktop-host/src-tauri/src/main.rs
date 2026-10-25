// Second Monitor Desktop Host — Tauri v2
// Entrada binaria fina; toda a logica vive na crate de biblioteca.
#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

fn main() {
    second_monitor_desktop_host::run()
}
