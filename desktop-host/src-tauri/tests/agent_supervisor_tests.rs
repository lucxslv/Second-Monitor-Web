//! Testes do supervisor do agente (Task 2 do plano Tauri):
//! Job Object kill-on-close, CREATE_NO_WINDOW, captura de logs e portas.

use std::net::TcpListener;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use second_monitor_desktop_host::agent_supervisor::is_agent_running;
use second_monitor_desktop_host::job::{
    is_port_available, spawn_with_job_object, TrackedChild, CREATION_FLAGS_NO_WINDOW,
};
use second_monitor_desktop_host::ringbuf::RingBuffer;

/// Spawna `cmd.exe` completo (com o TrackedChild inteiro — nunca mover o
/// `child` para fora, pois isso fecha o handle do job e mata o processo).
fn spawn_cmd_tracked(args: &[&str], on_line: Option<Arc<dyn Fn(String) + Send + Sync>>) -> TrackedChild {
    let owned: Vec<String> = args.iter().map(|s| s.to_string()).collect();
    spawn_with_job_object("cmd.exe", &owned, None, on_line, None).expect("spawn cmd.exe com job object")
}

/// O env repassado ao filho e o mecanismo pelo qual a config de TURN do painel
/// chega ao agente (.NET: Agent__CloudflareTurn__*). Sem isso, TURN nunca aplica.
#[test]
fn variaveis_de_ambiente_sao_repassadas_ao_processo_filho() {
    let lines: Arc<Mutex<Vec<String>>> = Arc::new(Mutex::new(Vec::new()));
    let sink_lines = lines.clone();
    let on_line: Option<Arc<dyn Fn(String) + Send + Sync>> = Some(Arc::new(move |line: String| {
        sink_lines.lock().unwrap().push(line);
    }));

    let envs = vec![(
        "SM_TEST_TURN_KEY".to_string(),
        "chave-de-teste".to_string(),
    )];
    let mut child = spawn_with_job_object(
        "cmd.exe",
        &["/C".to_string(), "echo TURN=%SM_TEST_TURN_KEY%".to_string()],
        None,
        on_line,
        Some(&envs),
    )
    .expect("spawn cmd.exe com env");

    let deadline = Instant::now() + Duration::from_secs(5);
    let encontrou = loop {
        let l = lines.lock().unwrap();
        if l.iter().any(|line| line.contains("TURN=chave-de-teste")) {
            break true;
        }
        drop(l);
        if Instant::now() > deadline {
            break false;
        }
        std::thread::sleep(Duration::from_millis(50));
    };

    let _ = child.child.kill();
    let _ = child.child.wait();
    assert!(encontrou, "env esperado nao apareceu no stdout do filho");
}

#[test]
fn flag_create_no_window_tem_valor_win32_correto() {
    assert_eq!(CREATION_FLAGS_NO_WINDOW, 0x0800_0000);
}

#[test]
fn job_object_mata_processo_filho_quando_handle_e_fechado() {
    let mut tracked = spawn_cmd_tracked(&["/c", "ping", "-n", "30", "127.0.0.1"], None);
    assert!(tracked.is_running(), "processo supervisionado deve estar vivo apos o spawn");

    // Fecha o handle do job: o kernel deve matar a arvore inteira (KILL_ON_JOB_CLOSE).
    tracked.close_job_handle();

    let deadline = Instant::now() + Duration::from_secs(10);
    while tracked.is_running() {
        assert!(
            Instant::now() < deadline,
            "o kernel deveria ter matado o filho ao fechar o handle do job (sem orfaos)"
        );
        std::thread::sleep(Duration::from_millis(100));
    }
    assert!(!tracked.is_running(), "filho morto pelo Job Object");
}

#[test]
fn terminate_tree_encerra_processo_filho_imediatamente() {
    let mut tracked = spawn_cmd_tracked(&["/c", "ping", "-n", "30", "127.0.0.1"], None);
    assert!(tracked.is_running());
    tracked.terminate_tree();
    assert!(!tracked.is_running(), "terminate_tree deve finalizar o filho");
}

#[test]
fn stdout_do_filho_e_capturado_assincronamente() {
    let received: Arc<Mutex<Vec<String>>> = Arc::new(Mutex::new(Vec::new()));
    let sink = received.clone();
    let on_line = Arc::new(move |l: String| {
        sink.lock().unwrap().push(l);
    }) as Arc<dyn Fn(String) + Send + Sync>;

    let mut tracked = spawn_cmd_tracked(&["/c", "echo", "SECOND-MONITOR-PROBE-42"], Some(on_line));
    let _ = tracked.child.wait();

    let deadline = Instant::now() + Duration::from_secs(5);
    loop {
        let found = received
            .lock()
            .unwrap()
            .iter()
            .any(|l| l.contains("SECOND-MONITOR-PROBE-42"));
        if found || Instant::now() >= deadline {
            assert!(found, "log do stdout deveria chegar ao callback: {:?}", received.lock().unwrap());
            break;
        }
        std::thread::sleep(Duration::from_millis(50));
    }
}

#[test]
fn ring_buffer_mantem_apenas_as_ultimas_500_linhas() {
    let mut buf = RingBuffer::new(500);
    for i in 0..750 {
        buf.push_line(format!("linha-{i}"));
    }
    assert_eq!(buf.len(), 500);
    let snap = buf.snapshot();
    assert_eq!(snap.first().map(String::as_str), Some("linha-250"));
    assert_eq!(snap.last().map(String::as_str), Some("linha-749"));
}

#[test]
fn porta_ocupada_e_detectada_e_liberada_ao_fechar_listener() {
    let listener = TcpListener::bind("127.0.0.1:0").expect("bind efemero");
    let port = listener.local_addr().unwrap().port();
    assert!(!is_port_available(port), "porta com listener ativo nao esta disponivel");
    drop(listener);
    assert!(is_port_available(port), "porta liberada apos fechar o listener");
}

#[test]
fn supervisor_comeca_sem_agente_em_execucao() {
    assert!(!is_agent_running(), "estado inicial: nenhum agente supervisionado");
}
