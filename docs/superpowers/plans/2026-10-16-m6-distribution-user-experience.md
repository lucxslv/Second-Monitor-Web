# Marco 6 — Distribuição, Auto-start e Experiência de Uso Final Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Entregar o Marco 6 do Segundo Monitor Virtual via Navegador com inicialização automática no Windows (`--autostart enable/disable/status`), execução em segundo plano (`--minimized`), pareamento persistente do Chromebook ("Lembrar este dispositivo"), encerramento seguro sem slots órfãos de display IDD, diagnóstico pré-voo (`--check-setup`), scripts de publicação/setup e documentação operacional completa.

**Architecture:** O Agente Windows expõe comandos CLI e gerencia o registro HKCU Run e visibilidade de console via P/Invoke Win32. Um repositório de dispositivos lembrados (`IPairedDeviceStore`) armazena hashes SHA-256 de tokens criptográficos gerados para permitir reconexões instantâneas sem PIN após o boot. Um coordenador de encerramento (`GracefulShutdownCoordinator`) escuta `IHostApplicationLifetime` e `SetConsoleCtrlHandler` para garantir a liberação de teclas presas e a desmontagem síncrona do monitor virtual.

**Tech Stack:** C# 12 / .NET 8, ASP.NET Core Kestrel, P/Invoke Win32 (kernel32/user32), Microsoft.Win32.Registry, SHA-256 HMAC/Crypto, HTML5/ES Modules, PowerShell Core / Windows PowerShell, xUnit.

**Spec:** [`docs/superpowers/specs/2026-10-16-m6-distribution-user-experience-design.md`](file:///c:/Users/lucas/OneDrive/Documentos/Second-Monitor-Web/docs/superpowers/specs/2026-10-16-m6-distribution-user-experience-design.md)

---

## Global Constraints

- Compatibilidade estrita com Windows 11 (64-bit).
- Não exigir elevação UAC para uso cotidiano ou auto-start (utilizar `HKCU` em vez de `HKLM`).
- Zero vazamento de monitores virtuais IDD em reinicializações, desligamentos (`CTRL_SHUTDOWN_EVENT`) ou encerramentos forçados (`CancellationToken.None` com timeout de 2s).
- Tokens persistentes nunca são armazenados em texto claro (somente digest SHA-256 persistido no disco em `%APPDATA%\SecondMonitorAgent\paired_devices.json`).
- Resolução e framerate padrão do monitor virtual permanecem flexíveis (1280x720 ou 1920x1080 @ 30/60 FPS).
- Nenhuma dependência externa nativa no Chromebook — acesso puramente pelo navegador Chrome.

---

## Review Focus

1. **Tentativa de Auto-Start em Ambiente Não-Windows ou Sem Registro:** Garantir que `IAutoStartManager` trate exceções de I/O e de permissão sem abortar ou travar o processo.
2. **Corrupção ou Concorrência no Arquivo `paired_devices.json`:** Leitura e gravação assíncrona protegida por semáforo e recuperação resiliente se o arquivo estiver corrompido.
3. **Reconexão com Token Persistente Após Revogação no Console (`[R]`):** Rejeição imediata com `UNAUTHORIZED` e instrução para que o cliente web limpe o `localStorage`.
4. **Fechamento Repentino do Windows Durante Sessão Ativa:** `GracefulShutdownCoordinator` deve chamar `_virtualDisplayController.TeardownVirtualDisplayAsync(CancellationToken.None)` e `_inputCommandChannel.ReleaseAllPressedInputs()` antes do encerramento forçado do processo pelo Windows.
5. **Porta 5000 Ocupada:** O diagnóstico pré-voo (`--check-setup`) deve identificar o conflito de porta e alertar claramente sem lançar exceção não tratada.

---

## Tasks

### Task 1: Auto-Start Manager e Controle de Visibilidade de Janela

**Files:**
- Create: `windows-agent/SecondMonitor.Agent/Configuration/IAutoStartManager.cs`
- Create: `windows-agent/SecondMonitor.Agent/Configuration/WindowsRegistryAutoStartManager.cs`
- Create: `windows-agent/SecondMonitor.Agent/Configuration/WindowVisibilityController.cs`
- Create: `tests/SecondMonitor.Agent.Tests/AutoStartManagerTests.cs`
- Modify: `windows-agent/SecondMonitor.Agent/Program.cs`

**Interfaces:**
- Consumes: `Microsoft.Win32.Registry`, Win32 `user32.dll` / `kernel32.dll`.
- Produces: `IAutoStartManager` (`IsAutoStartEnabled()`, `EnableAutoStart(path, args)`, `DisableAutoStart()`, `GetCurrentRegistrationCommand()`), `WindowVisibilityController.HideConsoleWindow()`.

- [ ] **Step 1: Escrever testes unitários com falha para `WindowsRegistryAutoStartManager`**
  - Arquivo: `tests/SecondMonitor.Agent.Tests/AutoStartManagerTests.cs`
  - Testes: Validação de montagem do comando de registro (com aspas e argumentos), escape de caminhos nulos/vazios e validação de flags.

- [ ] **Step 2: Executar testes para confirmar falha (compilação)**
  - Comando: `$env:DOTNET_ROOT="C:\Users\lucas\.dotnet"; $env:PATH="C:\Users\lucas\.dotnet;$env:PATH"; dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --filter "FullyQualifiedName~AutoStartManagerTests"`
  - Esperado: FAIL (tipos não existem ainda).

- [ ] **Step 3: Implementar `IAutoStartManager.cs`, `WindowsRegistryAutoStartManager.cs` e `WindowVisibilityController.cs`**
  - Implementar verificação de chave `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\SecondMonitorAgent`.
  - Implementar `WindowVisibilityController.HideConsoleWindow()` via P/Invoke `ShowWindow(GetConsoleWindow(), 0)`.

- [ ] **Step 4: Executar testes para confirmar aprovação**
  - Comando: `$env:DOTNET_ROOT="C:\Users\lucas\.dotnet"; $env:PATH="C:\Users\lucas\.dotnet;$env:PATH"; dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --filter "FullyQualifiedName~AutoStartManagerTests"`
  - Esperado: PASS.

- [ ] **Step 5: Integrar flags CLI `--autostart enable|disable|status` e `--minimized` em `Program.cs`**
  - Se `args` contiver `--autostart`: executa a ação de registro solicitada, imprime status formatado e finaliza com código 0.
  - Se `args` contiver `--minimized`: invoca `WindowVisibilityController.HideConsoleWindow()` logo no início da execução.

- [ ] **Step 6: Executar todos os testes .NET e commitar**
  - Comando: `$env:DOTNET_ROOT="C:\Users\lucas\.dotnet"; $env:PATH="C:\Users\lucas\.dotnet;$env:PATH"; dotnet test SecondMonitor.sln`
  - Commit: `git commit -m "feat(autostart): implement WindowsRegistryAutoStartManager, WindowVisibilityController, and CLI verbs"`

---

### Task 2: Pareamento Persistente de Dispositivos (`IPairedDeviceStore`) e Autenticação Dual

**Files:**
- Create: `windows-agent/SecondMonitor.Agent/Session/IPairedDeviceStore.cs`
- Create: `windows-agent/SecondMonitor.Agent/Session/PairedDeviceStore.cs`
- Create: `tests/SecondMonitor.Agent.Tests/PairedDeviceStoreTests.cs`
- Modify: `windows-agent/SecondMonitor.Agent/Networking/SignalingMessages.cs`
- Modify: `windows-agent/SecondMonitor.Agent/Networking/SignalingWebSocketHandler.cs`
- Modify: `windows-agent/SecondMonitor.Agent/Program.cs`

**Interfaces:**
- Consumes: `IPairedDeviceStore`, `SessionManager`, `PairingPinManager`.
- Produces: `IPairedDeviceStore.RegisterDeviceAsync`, `ValidateDeviceTokenAsync`, `RevokeAllDevicesAsync`. Envelope `auth` estendido com `pairedToken`, `rememberDevice`, `clientName`.

- [ ] **Step 1: Escrever testes unitários com falha para `PairedDeviceStore`**
  - Arquivo: `tests/SecondMonitor.Agent.Tests/PairedDeviceStoreTests.cs`
  - Testes: Geração de token criptográfico de 256 bits, validação de hash SHA-256, persistência em arquivo JSON em diretório temporário isolado, revogação individual e revogação geral (`RevokeAllDevicesAsync`).

- [ ] **Step 2: Executar testes para confirmar falha**
  - Comando: `$env:DOTNET_ROOT="C:\Users\lucas\.dotnet"; $env:PATH="C:\Users\lucas\.dotnet;$env:PATH"; dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --filter "FullyQualifiedName~PairedDeviceStoreTests"`
  - Esperado: FAIL.

- [ ] **Step 3: Implementar `IPairedDeviceStore.cs` e `PairedDeviceStore.cs`**
  - Localização padrão: `%APPDATA%\SecondMonitorAgent\paired_devices.json` (com caminho configurável para testes).
  - Usar `SHA256` para hashear os tokens. Proteção de I/O concorrente via `SemaphoreSlim(1, 1)`.

- [ ] **Step 4: Executar testes de `PairedDeviceStore` para verificar aprovação**
  - Comando: `$env:DOTNET_ROOT="C:\Users\lucas\.dotnet"; $env:PATH="C:\Users\lucas\.dotnet;$env:PATH"; dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --filter "FullyQualifiedName~PairedDeviceStoreTests"`
  - Esperado: PASS.

- [ ] **Step 5: Estender `SignalingWebSocketHandler` para autenticação dual (PIN ou PairedToken)**
  - Em `HandleAuthMessageAsync`: Se `pairedToken` estiver presente, chamar `_pairedDeviceStore.ValidateDeviceTokenAsync(pairedToken)`. Se verdadeiro, gerar `sessionToken` e retornar `auth_ack`.
  - Se autenticado por PIN e `rememberDevice == true`: chamar `_pairedDeviceStore.RegisterDeviceAsync(clientName ?? "Chromebook")` e incluir o novo `pairedToken` no envelope `auth_ack`.
  - Em `HandleSessionRevocationAsync` e no comando de console `[R]`: invocar `_pairedDeviceStore.RevokeAllDevicesAsync()`.

- [ ] **Step 6: Executar todos os testes .NET e commitar**
  - Comando: `$env:DOTNET_ROOT="C:\Users\lucas\.dotnet"; $env:PATH="C:\Users\lucas\.dotnet;$env:PATH"; dotnet test SecondMonitor.sln`
  - Commit: `git commit -m "feat(auth): implement PairedDeviceStore with SHA-256 hashing and dual PIN/pairedToken signaling auth"`

---

### Task 3: Encerramento Seguro e Liberação Garantida de Recursos (`GracefulShutdownCoordinator`)

**Files:**
- Create: `windows-agent/SecondMonitor.Agent/Session/GracefulShutdownCoordinator.cs`
- Create: `tests/SecondMonitor.Agent.Tests/GracefulShutdownCoordinatorTests.cs`
- Modify: `windows-agent/SecondMonitor.Agent/Program.cs`

**Interfaces:**
- Consumes: `IHostApplicationLifetime`, `IVirtualDisplayController`, `IInputCommandChannel`, `SignalingWebSocketHandler`.
- Produces: `GracefulShutdownCoordinator.InitiateShutdownAsync()`, registro do manipulador Win32 `SetConsoleCtrlHandler`.

- [ ] **Step 1: Escrever testes unitários com falha para `GracefulShutdownCoordinator`**
  - Arquivo: `tests/SecondMonitor.Agent.Tests/GracefulShutdownCoordinatorTests.cs`
  - Testes: Idempotência de encerramento múltiplo (chamada duplicada não dispara exceção nem race condition), invocação síncrona com `CancellationToken.None` de `TeardownVirtualDisplayAsync` e invocação de `ReleaseAllPressedInputs`.

- [ ] **Step 2: Executar testes para confirmar falha**
  - Comando: `$env:DOTNET_ROOT="C:\Users\lucas\.dotnet"; $env:PATH="C:\Users\lucas\.dotnet;$env:PATH"; dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --filter "FullyQualifiedName~GracefulShutdownCoordinatorTests"`
  - Esperado: FAIL.

- [ ] **Step 3: Implementar `GracefulShutdownCoordinator.cs`**
  - Integrar P/Invoke Win32 `SetConsoleCtrlHandler` para capturar `CTRL_C_EVENT`, `CTRL_CLOSE_EVENT`, `CTRL_LOGOFF_EVENT` e `CTRL_SHUTDOWN_EVENT`.
  - Registrar callback em `IHostApplicationLifetime.ApplicationStopping`.
  - Ordem de execução: 1. Bloquear novas sessões -> 2. `ReleaseAllPressedInputs()` -> 3. `TeardownVirtualDisplayAsync(CancellationToken.None)` com timeout de 2000ms -> 4. Fechar sockets de sinalização.

- [ ] **Step 4: Executar testes para confirmar aprovação**
  - Comando: `$env:DOTNET_ROOT="C:\Users\lucas\.dotnet"; $env:PATH="C:\Users\lucas\.dotnet;$env:PATH"; dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --filter "FullyQualifiedName~GracefulShutdownCoordinatorTests"`
  - Esperado: PASS.

- [ ] **Step 5: Integrar `GracefulShutdownCoordinator` no DI e inicialização de `Program.cs`**
  - Adicionar ao `Program.cs` e registrar antes do `app.Run()`.

- [ ] **Step 6: Executar todos os testes .NET e commitar**
  - Comando: `$env:DOTNET_ROOT="C:\Users\lucas\.dotnet"; $env:PATH="C:\Users\lucas\.dotnet;$env:PATH"; dotnet test SecondMonitor.sln`
  - Commit: `git commit -m "feat(lifecycle): implement GracefulShutdownCoordinator with Win32 SetConsoleCtrlHandler and guaranteed VDD teardown"`

---

### Task 4: Diagnóstico Pré-Voo (`AgentSetupDiagnostics`) e CLI `--check-setup`

**Files:**
- Create: `windows-agent/SecondMonitor.Agent/Diagnostics/AgentSetupDiagnostics.cs`
- Create: `tests/SecondMonitor.Agent.Tests/AgentSetupDiagnosticsTests.cs`
- Modify: `windows-agent/SecondMonitor.Agent/Program.cs`

**Interfaces:**
- Consumes: `AgentOptions`, `IVirtualDisplayDriverAdapter`, `CompositeScreenCaptureFactory`.
- Produces: `AgentSetupDiagnostics.RunDiagnosticsAsync()` retornando `DiagnosticsReport` com detalhes de portas, firewall, driver IDD e captura primária.

- [ ] **Step 1: Escrever testes unitários com falha para `AgentSetupDiagnostics`**
  - Arquivo: `tests/SecondMonitor.Agent.Tests/AgentSetupDiagnosticsTests.cs`
  - Testes: Relatório de diagnóstico com porta disponível vs ocupada, identificação de driver IDD presente/ausente e captura gráfica.

- [ ] **Step 2: Executar testes para confirmar falha**
  - Comando: `$env:DOTNET_ROOT="C:\Users\lucas\.dotnet"; $env:PATH="C:\Users\lucas\.dotnet;$env:PATH"; dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --filter "FullyQualifiedName~AgentSetupDiagnosticsTests"`
  - Esperado: FAIL.

- [ ] **Step 3: Implementar `AgentSetupDiagnostics.cs`**
  - Teste de porta via `TcpListener` temporário na porta configurada.
  - Consulta de regra de firewall via comando rápido netsh / PowerShell (`Get-NetFirewallRule`).
  - Verificação de driver IDD via `IVirtualDisplayDriverAdapter.QueryDriverAvailability()`.
  - Verificação de captura primária via `CompositeScreenCaptureFactory.CreateCaptureSource()`.

- [ ] **Step 4: Executar testes para verificar aprovação**
  - Comando: `$env:DOTNET_ROOT="C:\Users\lucas\.dotnet"; $env:PATH="C:\Users\lucas\.dotnet;$env:PATH"; dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --filter "FullyQualifiedName~AgentSetupDiagnosticsTests"`
  - Esperado: PASS.

- [ ] **Step 5: Integrar CLI `--check-setup` e endpoint `/api/setup-status` em `Program.cs`**
  - CLI imprime relatório legível em formato texto e encerra com código 0 (ou 1 se houver erros críticos).
  - Endpoint HTTP retorna JSON com status estruturado para uso remoto.

- [ ] **Step 6: Executar todos os testes .NET e commitar**
  - Comando: `$env:DOTNET_ROOT="C:\Users\lucas\.dotnet"; $env:PATH="C:\Users\lucas\.dotnet;$env:PATH"; dotnet test SecondMonitor.sln`
  - Commit: `git commit -m "feat(diagnostics): implement AgentSetupDiagnostics with --check-setup CLI and /api/setup-status endpoint"`

---

### Task 5: Experiência do Cliente Web (Lembrar Dispositivo, Auto-Reconexão e Atalhos Chromebook)

**Files:**
- Modify: `web-client/public/index.html`
- Modify: `web-client/src/session-builder.js`
- Modify: `web-client/src/app.js`
- Modify: `web-client/tests/client-unit.test.mjs`

**Interfaces:**
- Consumes: `localStorage`, `session-builder.js` helpers.
- Produces: `buildAuthPayload(pin, pairedToken, rememberDevice, clientName)`, helpers de persistência de token `savePairedToken`, `loadPairedToken`, `clearPairedToken`.

- [ ] **Step 1: Escrever testes unitários em Node.js para os helpers de autenticação persistente em `session-builder.js`**
  - Arquivo: `web-client/tests/client-unit.test.mjs`
  - Testes: `buildAuthPayload` com PIN, com `pairedToken`, com flag `rememberDevice` e sanitização de campos.

- [ ] **Step 2: Executar testes Node.js para confirmar falha**
  - Comando: `node --test web-client/tests/client-unit.test.mjs`
  - Esperado: FAIL (funções ausentes).

- [ ] **Step 3: Implementar helpers em `web-client/src/session-builder.js`**
  - Adicionar `buildAuthPayload({ pin, pairedToken, rememberDevice, clientName })`.
  - Adicionar funções utilitárias para armazenamento de token no storage do navegador.

- [ ] **Step 4: Executar testes Node.js para confirmar aprovação**
  - Comando: `node --test web-client/tests/client-unit.test.mjs`
  - Esperado: PASS.

- [ ] **Step 5: Atualizar `web-client/public/index.html` e `web-client/src/app.js`**
  - Inserir checkbox *"Lembrar este Chromebook"* no card de autenticação.
  - Ao carregar a página: se houver token salvo, tenta autenticação imediata em segundo plano.
  - Se o agente responder `auth_ack` com `pairedToken`, salva no storage.
  - Se o agente responder `UNAUTHORIZED`, limpa o token salvo e reexibe o formulário de PIN.
  - Inserir botão de ajuda/modal com atalhos do Chromebook (tecla F4 para tela cheia nativa, captura de mouse).

- [ ] **Step 6: Executar testes Node.js e testes .NET e commitar**
  - Comandos:
    - `node --test web-client/tests/client-unit.test.mjs`
    - `$env:DOTNET_ROOT="C:\Users\lucas\.dotnet"; $env:PATH="C:\Users\lucas\.dotnet;$env:PATH"; dotnet test SecondMonitor.sln`
  - Commit: `git commit -m "feat(web-client): add persistent device pairing, auto-reconnect, and Chromebook shortcuts modal"`

---

### Task 6: Scripts de Publicação, Configuração e Manual do Usuário

**Files:**
- Create: `scripts/publish-agent.ps1`
- Create: `scripts/setup.ps1`
- Create: `docs/MANUAL_USUARIO.md`
- Modify: `README.md`

**Interfaces:**
- Produces: Pacote executável em `dist/SecondMonitor-Windows-x64/`, script de instalação `setup.ps1` e guia em português `docs/MANUAL_USUARIO.md`.

- [ ] **Step 1: Criar script de publicação `scripts/publish-agent.ps1`**
  - Executa compilação do `SecondMonitor.Agent` para `win-x64`.
  - Copia pastas estáticas do `web-client` (`public` e `src`) para a pasta de distribuição.
  - Copia os drivers e scripts do diretório `virtual-display/`.

- [ ] **Step 2: Criar script de configuração rápida `scripts/setup.ps1`**
  - Script interativo em PowerShell com elevação sob demanda para adicionar regra de Firewall do Windows na porta 5000.
  - Oferta configuração de inicialização automática (`--autostart enable`).
  - Cria atalho amigável na Área de Trabalho para o executável.

- [ ] **Step 3: Criar manual do usuário em `docs/MANUAL_USUARIO.md`**
  - Passo a passo completo de instalação no Windows 11.
  - Como acessar a partir do Chromebook via Chrome.
  - Como posicionar e arrastar janelas para o segundo monitor virtual.
  - Resolução de problemas comuns (Firewall, PIN expirado, tela cheia no Chromebook).

- [ ] **Step 4: Atualizar `README.md` com as instruções finais do projeto**
  - Instruções de compilação, execução, diagnóstico (`--check-setup`) e uso do pacote de distribuição.

- [ ] **Step 5: Executar scripts de validação e commitar**
  - Testar script de publicação e verificar integridade da pasta gerada.
  - Commit: `git commit -m "docs(dist): add publish and setup scripts and complete user manual"`

---

### Task 7: Revisão Whole-Branch e Verificação Completa do Marco 6

- [ ] **Step 1: Despachar subagente `pro` para revisão rigorosa de código de todo o Marco 6**
  - Analisar todas as alterações contra o spec de M6 e checar vazamentos de recursos, P/Invoke seguro e persistência.
- [ ] **Step 2: Resolver eventuais apontamentos da revisão**
- [ ] **Step 3: Executar a suíte completa de testes (.NET e Node.js)**
  - Confirmar 100% de aprovação.
- [ ] **Step 4: Commitar correções de revisão se houver**

---

## Plan Self-Review Checklist

1. **Spec Coverage:** Todas as 6 seções do spec de M6 possuem tarefas dedicadas (Task 1: AutoStart + Minimized; Task 2: PairedDeviceStore; Task 3: GracefulShutdown; Task 4: Diagnostics; Task 5: Web Client UX; Task 6: Packaging & Docs; Task 7: Review).
2. **Step Scan:** Cada passo possui ações atômicas de TDD (escrever teste que falha -> verificar falha -> implementar -> verificar aprovação -> commitar).
3. **Type Consistency:** Métodos e interfaces (`IAutoStartManager`, `IPairedDeviceStore`, `GracefulShutdownCoordinator`, `AgentSetupDiagnostics`) possuem assinaturas consistentes entre tarefas.
4. **Review Focus:** Todos os 5 itens de Review Focus mapeados para testes dedicados nas Tasks 1, 2, 3 e 4.
5. **Proportion:** Plano conciso e diretamente acionável sem duplicação excessiva de código.
