//! Testes do gerenciador de túnel remoto (Task 3 do plano Tauri):
//! parsing/validação da URL `.trycloudflare.com` e ciclo de vida do túnel.

use second_monitor_desktop_host::tunnel_manager::{self, parse_tunnel_url};

/// Saída real (formato) do cloudflared Quick Tunnel.
const SAIDA_REAL: &str = "\
2026-10-25T17:00:00.000Z INF Thank you for trying Cloudflare Tunnel. \
2026-10-25T17:00:01.000Z INF Requesting new quick Tunnel on trycloudflare.com...
2026-10-25T17:00:03.000Z INF |  Your quick Tunnel has been created! Visit it at (it may take some time to be reachable):  |
2026-10-25T17:00:03.000Z INF |  https://exemplo-random-4321.trycloudflare.com                                                     |
";

#[test]
fn parse_extrai_url_da_saida_real_do_cloudflared() {
    assert_eq!(
        parse_tunnel_url(SAIDA_REAL).as_deref(),
        Some("https://exemplo-random-4321.trycloudflare.com")
    );
}

#[test]
fn parse_aceita_url_solta_sem_bordas() {
    assert_eq!(
        parse_tunnel_url("INF url: https://abc-123.trycloudflare.com ready"),
        Some("https://abc-123.trycloudflare.com".to_string())
    );
}

#[test]
fn parse_rejeita_urls_de_outros_dominios() {
    assert_eq!(parse_tunnel_url("https://example.com https://outro.site/a"), None);
}

#[test]
fn parse_rejeita_subdominio_vazio() {
    assert_eq!(parse_tunnel_url("https://.trycloudflare.com"), None);
}

#[test]
fn parse_rejeita_subdominio_com_caracteres_invalidos() {
    assert_eq!(parse_tunnel_url("https://a b.trycloudflare.com"), None);
}

#[test]
fn parse_ignora_saida_sem_url() {
    assert_eq!(
        parse_tunnel_url("INF Starting tunnel\nERR failed to connect to origin"),
        None
    );
}

/// Ciclo de vida completo usando estado global — mantido num único #[test]
/// para não haver corrida com outros testes que tocam o estado.
#[test]
fn ciclo_de_vida_do_tunel_com_processo_real() {
    // 1) Estado inicial: sem túnel.
    assert_eq!(tunnel_manager::get_remote_tunnel_url(), None);

    // 2) Binário inexistente => erro claro, sem travar.
    let erro = tunnel_manager::start_tunnel_with_args("binario-que-nao-existe-xyz.exe", &[]);
    assert!(erro.is_err(), "binário inexistente deve falhar: {erro:?}");
    assert_eq!(tunnel_manager::get_remote_tunnel_url(), None);

    // 3) Binário "falso" (cmd) que imprime a URL e continua vivo: o túnel
    //    detecta a URL em tempo real pela saída do processo.
    let url = tunnel_manager::start_tunnel_with_args(
        "cmd.exe",
        &[
            "/c".to_string(),
            "echo https://fake-tunnel-test-42.trycloudflare.com & ping -n 60 127.0.0.1 > nul"
                .to_string(),
        ],
    )
    .expect("túnel falso deve subir");

    assert_eq!(url, "https://fake-tunnel-test-42.trycloudflare.com");
    assert_eq!(
        tunnel_manager::get_remote_tunnel_url().as_deref(),
        Some("https://fake-tunnel-test-42.trycloudflare.com")
    );

    // 4) Idempotência: iniciar de novo devolve a mesma URL.
    let url2 = tunnel_manager::start_tunnel_with_args("cmd.exe", &["/c".to_string()]);
    assert_eq!(url2.ok().as_deref(), Some("https://fake-tunnel-test-42.trycloudflare.com"));

    // 5) Encerrar limpa o estado e mata o processo.
    tunnel_manager::stop_remote_tunnel().expect("stop deve funcionar");
    assert_eq!(tunnel_manager::get_remote_tunnel_url(), None);

    // 6) Status consolidado coerente com o estado vazio.
    let status = tunnel_manager::tunnel_status();
    assert!(!status.active && !status.starting && status.url.is_none());
}
