# Implementação: Aplicativo Desktop Nativo Host & Instalador Windows (Tauri)

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Criar um aplicativo desktop nativo para Windows em Tauri v2 que empacota o Second Monitor Host com System Tray, painel visual com PIN e QR Code, túnel de acesso remoto WAN e instalador oficial do Windows (`.exe` NSIS / `.msi`).

**Architecture:** A aplicação Tauri em Rust atua como shell supervisor gerenciando o `SecondMonitor.Agent.exe` silenciosamente via Win32 Job Object (com encerramento automático garantido). O frontend WebView2 nativo conecta à API local do agente para telemetria/PIN e ao gerenciador de túnel remoto (Cloudflare Tunnel zero-config). O Tauri Bundler empacota o sidecar .NET, recursos estáticos web e scripts em um instalador oficial do Windows.

**Tech Stack:** Tauri v2 (Rust 1.98+, Cargo), Win32 API (`windows-sys` / `windows` crate), HTML5/CSS/Vanilla JS (com gerador de QR Code embutido), .NET 8 SDK (C# Agent sidecar).

**Spec:** [`docs/superpowers/specs/2026-10-18-tauri-desktop-host-installer-design.md`](file:///c:/Users/lucas/OneDrive/Documentos/Second-Monitor-Web/docs/superpowers/specs/2026-10-18-tauri-desktop-host-installer-design.md)

## Global Constraints

- O agente .NET deve ser executado com flag Win32 `CREATE_NO_WINDOW = 0x08000000`, sem jamais exibir janela preta de console (CMD).
- O processo do agente C# deve estar obrigatoriamente associado a um Windows Job Object com `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` para prevenir processos órfãos na memória.
- A janela principal do desktop deve minimizar para o System Tray ao clicar no botão fechar `[X]`.
- O acesso remoto deve operar via túnel reverso seguro sem exigir abertura manual de portas ou quebra de CGNAT.
- O instalador final gerado deve ser compatível com Windows 10/11 x64 e registrar desinstalador limpo no sistema.
- A suíte de testes de 166 testes do backend C# e 11 testes do frontend web deve permanecer 100% aprovada.

## Review Focus

1. **Processo Órfão do Agente**: Se o app Tauri for encerrado abruptamente pelo usuário via Gerenciador de Tarefas, o processo `SecondMonitor.Agent.exe` deve ser eliminado automaticamente pelo kernel do Windows via Job Object.
2. **Colisão de Portas (5000/5001)**: Se uma instância anterior já estiver em execução ou as portas estiverem ocupadas, o supervisor deve detectar o conflito e exibir aviso claro na interface em vez de travar silenciosamente.
3. **Falha na Conexão do Túnel Remoto**: Se a rede do usuário estiver instável ou offline durante a ativação do túnel, o estado deve retornar a "Erro de Conexão" com botão de tentar novamente, sem travar o painel local.
4. **Fechamento para o Tray**: Clicar no `[X]` deve esconder a janela e emitir tooltip suave na primeira vez, permitindo restaurar a janela pelo clique no ícone do relógio do Windows.
5. **Permissões de UAC para Instalação de Driver**: Ao acionar "Instalar Driver Virtual", o executável deve disparar a elevação UAC do Windows sem congelar a thread da interface gráfica.

---

### Task 1: Scaffolding do Projeto Tauri Desktop (`desktop-host/`)

**Files:**
- Create: `desktop-host/src-tauri/Cargo.toml`
- Create: `desktop-host/src-tauri/tauri.conf.json`
- Create: `desktop-host/src-tauri/src/main.rs`
- Create: `desktop-host/ui/index.html`
- Create: `desktop-host/ui/styles.css`
- Create: `desktop-host/ui/app.js`

**Interfaces:**
- Produces: Estrutura inicial do Tauri v2 com janela configurada (480x640), System Tray habilitado e bundle targets definidos para `nsis` e `msi`.

- [ ] **Step 1: Criar a estrutura do `Cargo.toml` com dependências do Tauri v2 e crates Windows**
- [ ] **Step 2: Configurar o `tauri.conf.json` com identificador `com.secondmonitor.host`, janela 480x640, tray icon e sidecar definitions**
- [ ] **Step 3: Criar esqueleto do `src/main.rs` inicializando a aplicação Tauri**
- [ ] **Step 4: Criar UI HTML/CSS/JS inicial com layout dark mode Fluent**
- [ ] **Step 5: Executar `cargo check` em `desktop-host/src-tauri/` para validar a compilação do scaffolding**
- [ ] **Step 6: Commit**

---

### Task 2: Supervisor de Processo do Agente com Win32 Job Object (`agent_supervisor.rs`)

**Files:**
- Create: `desktop-host/src-tauri/src/agent_supervisor.rs`
- Modify: `desktop-host/src-tauri/src/main.rs`
- Test: `desktop-host/src-tauri/tests/agent_supervisor_tests.rs`

**Interfaces:**
- Consumes: Binário compilado `SecondMonitor.Agent.exe` em `dist/SecondMonitor-Windows-x64/` ou sidecar.
- Produces: 
  - `pub fn start_agent(app_handle: &tauri::AppHandle) -> Result<(), String>`
  - `pub fn stop_agent() -> Result<(), String>`
  - `pub fn is_agent_running() -> bool`
  - `pub fn get_agent_port() -> u16`

- [ ] **Step 1: Escrever teste de ciclo de vida do processo filho e validação do Job Object em `agent_supervisor_tests.rs`**
- [ ] **Step 2: Executar teste e validar falha inicial (TDD)**
- [ ] **Step 3: Implementar `agent_supervisor.rs` com Win32 `CreateJobObjectW`, `SetInformationJobObject` (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`), e criação com `CREATE_NO_WINDOW`**
- [ ] **Step 4: Implementar captura assíncrona de logs de stdout/stderr para buffer circular em memória**
- [ ] **Step 5: Executar testes de integração via `cargo test --test agent_supervisor_tests` e garantir PASS**
- [ ] **Step 6: Commit**

---

### Task 3: Gerenciador de Acesso Remoto WAN (`tunnel_manager.rs`)

**Files:**
- Create: `desktop-host/src-tauri/src/tunnel_manager.rs`
- Modify: `desktop-host/src-tauri/src/main.rs`
- Test: `desktop-host/src-tauri/tests/tunnel_manager_tests.rs`

**Interfaces:**
- Produces:
  - `pub async fn start_remote_tunnel() -> Result<String, String>` (retorna URL pública HTTPS)
  - `pub fn stop_remote_tunnel() -> Result<(), String>`
  - `pub fn get_remote_tunnel_url() -> Option<String>`

- [ ] **Step 1: Escrever teste unitário para parsing e validação de URL de túnel reverso em `tunnel_manager_tests.rs`**
- [ ] **Step 2: Executar teste para verificar falha inicial (TDD)**
- [ ] **Step 3: Implementar `tunnel_manager.rs` com suporte a Cloudflare Quick Tunnel (`cloudflared tunnel --url https://localhost:5001`), extração regex da URL `.trycloudflare.com` e encerramento limpo**
- [ ] **Step 4: Executar testes em `desktop-host/src-tauri/` e garantir aprovação**
- [ ] **Step 5: Commit**

---

### Task 4: Interface Gráfica, QR Code e System Tray (`ui/` e `commands.rs`)

**Files:**
- Create: `desktop-host/src-tauri/src/commands.rs`
- Create: `desktop-host/ui/qrcode.min.js`
- Modify: `desktop-host/ui/index.html`
- Modify: `desktop-host/ui/styles.css`
- Modify: `desktop-host/ui/app.js`
- Modify: `desktop-host/src-tauri/src/main.rs`

**Interfaces:**
- Consumes: Comandos Tauri IPC de `commands.rs` vinculados a `agent_supervisor` e `tunnel_manager`.
- Produces: Painel desktop interativo completo com QR Code, System Tray com menu de contexto e minimização para bandeja ao fechar.

- [ ] **Step 1: Implementar os comandos IPC em `commands.rs` (`get_status`, `copy_pin`, `get_network_addresses`, `toggle_tunnel`, `install_driver`, `toggle_autostart`)**
- [ ] **Step 2: Configurar o System Tray nativo com ícone do Second Monitor e menu com *Abrir*, *Copiar PIN*, *Reiniciar*, *Sair***
- [ ] **Step 3: Implementar o interceptador do evento fechar janela (`tauri::WindowEvent::CloseRequested`) para ocultar a janela para a bandeja em vez de fechar**
- [ ] **Step 4: Adicionar renderizador local de QR Code (`qrcode.min.js`) e sincronização de dados via polling com `/api/health`, `/api/pin` e `/api/metrics`**
- [ ] **Step 5: Testar interatividade do painel, cópia de PIN e alternância de abas Local/Remoto**
- [ ] **Step 6: Commit**

---

### Task 5: Pipeline Automatizado de Build e Geração do Instalador Windows (`scripts/build-installer.ps1`)

**Files:**
- Create: `scripts/build-installer.ps1`
- Modify: `scripts/publish-agent.ps1`
- Test: Validação end-to-end do pacote `.exe` gerado em `dist/installer/`

**Interfaces:**
- Consumes: Agente C# em `windows-agent/SecondMonitor.Agent`, `web-client`, scripts de driver e código Rust em `desktop-host/`.
- Produces: Arquivo `dist/installer/SecondMonitor-Setup.exe` (Instalador oficial NSIS) pronto para distribuição.

- [ ] **Step 1: Criar o script `scripts/build-installer.ps1` que automatiza a publicação do .NET 8 em Release, copia os recursos para a pasta do sidecar e executa `cargo tauri build`**
- [ ] **Step 2: Executar o script `build-installer.ps1` gerando o instalador `.exe` em `dist/installer/`**
- [ ] **Step 3: Validar a integridade do instalador gerado (verificar tamanho, estrutura e metadados de versão)**
- [ ] **Step 4: Executar suítes de testes completas (.NET 166 testes e Node.js 11 testes) para garantir regressão zero**
- [ ] **Step 5: Commit**
