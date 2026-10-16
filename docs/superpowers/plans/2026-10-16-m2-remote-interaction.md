# Marco 2 (M2): Interação Remota (Mouse e Teclado) — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Implementar o Módulo C (Interação Remota — Mouse e Teclado) com transporte híbrido (`RTCDataChannel` `"control"` + fallback WebSocket `/ws/signaling`), mapeamento preciso de coordenadas multi-monitor para o Virtual Desktop do Windows 11, injeção via Win32 `SendInput`, proteção anti-stuck keys (`PressedInputStateTracker`), bloqueio de atalhos críticos (`Win+L`, `Ctrl+Alt+Delete`), alternância entre Controle Ativo e Somente Visualização e medição de tempo de processamento/RTT de entrada.

**Architecture:** O subsistema `Input/` do Agente Windows é desacoplado do hardware por `ILowLevelInputSender` (implementado em produção por `Win32LowLevelInputSender` via `user32.dll!SendInput`). `InputCommandChannel` valida `sessionToken` e `SessionState.Connected`, aplica rate-limiting (sem nunca descartar `mouse_up`, `key_up` ou `release_all`), filtra combinações proibidas, converte coordenadas via `DisplayCoordinateMapper` para o `DisplayInfo` ativo e mantém o estado de todas as entradas pressionadas em `PressedInputStateTracker`, liberando-as automaticamente em desconexões, perda de foco (`blur`), desativação do controle ou timeout de 10s.

**Tech Stack:** C# / .NET 8 (`net8.0-windows`), Win32 `user32.dll!SendInput` P/Invoke, `SIPSorcery` (`RTCDataChannel`), `xUnit`, Vanilla JavaScript ES Modules + `node:test`.

**Spec:** `docs/superpowers/specs/2026-10-16-m2-remote-interaction-design.md`

## Global Constraints

- **Segurança e Sessão:** Nenhum comando de entrada pode ser injetado a menos que `SessionManager.CurrentState == SessionState.Connected`, `SessionManager.ValidateToken(sessionToken)` seja verdadeiro e `InputCommandChannel.IsEnabled == true`.
- **Confinamento ao Monitor Transmitido:** As coordenadas `(normX, normY)` devem sofrer *clamp* para `[0.0, 1.0]` e ser projetadas exclusivamente dentro dos limites `(BoundsX, BoundsY, Width, Height)` do monitor selecionado na sessão, jamais invadindo outro monitor adjacente.
- **Garantia Anti-Stuck Keys:** Qualquer saída do estado `Connected` (`Recovering`, `Disconnected`, `Revoked`, `Expired`, `Failed`), chamada a `SetEnabled(false)`, comando `release_all` ou inatividade de entrada superior a `10 segundos` deve sintetizar imediatamente eventos `MouseUp` e `KeyUp` para todas as entradas pressionadas.
- **Rate-Limiting Seguro para Liberação:** O limite de `250 comandos/segundo` deve bloquear excessos de `mouse_move`/`mouse_down`/`mouse_wheel`/`key_down`, mas **jamais** descartar `mouse_up`, `key_up` ou `release_all`.

## Review Focus

1. **Coordenadas com `NaN`, `Infinity` ou Fora de `[0.0, 1.0]` em Topologia Multi-Monitor Negativa:** Entradas com `NaN`/`Infinity` devem ser rejeitadas sem chamar `SendInput`, enquanto valores como `-0.5` ou `1.8` devem sofrer *clamp* para as bordas exatas do monitor selecionado (inclusive quando o monitor virtual estiver posicionado à esquerda do primário com `BoundsX = -1280`) (`Task 1`).
2. **Desconexão Abrupta ou `SetEnabled(false)` com Múltiplas Teclas/Botões Pressionados:** Se `ShiftLeft`, `KeyW` e o botão esquerdo do mouse estiverem pressionados quando a sessão entrar em `Recovering` ou `Revoked` (ou quando o operador pressionar `[I]`), o `PressedInputStateTracker` deve emitir exatamente os 3 eventos de liberação correspondentes e limpar o estado (`Task 2` e `Task 3`).
3. **Rate-Limiter Sob Flood Preserva Eventos `Up` e `release_all`:** Mesmo que o cliente envie 300 eventos `mouse_move` em 1 segundo estourando o limite de 250 cmds/s, um `mouse_up` ou `key_up` enviado logo em seguida deve passar e liberar a tecla/botão no Windows (`Task 3`).
4. **Bloqueio de `Win+L` sem Deixar a Tecla `Win` Presa:** Se o usuário pressionar `MetaLeft` (`Win`) seguido de `KeyL`, o `KeyL` deve ser bloqueado pelo filtro de atalhos críticos sem travar o estado do `PressedInputStateTracker` (`Task 1` e `Task 3`).
5. **Cálculo de Coordenadas no Cliente Web com Barras Pretas (`letterbox` / `pillarbox`):** Um clique nas faixas pretas externas ao conteúdo real do vídeo (`object-fit: contain`) ou redimensionado deve ser ajustado para `[0.0, 1.0]` da imagem real do monitor (`Task 5`).

---

### Task 1: Mapeador de Coordenadas Multi-Monitor (`DisplayCoordinateMapper`) e Mapeador de Teclado / Filtro de Atalhos (`KeyboardKeyMapper`)

**Files:**
- Create: `windows-agent/SecondMonitor.Agent/Input/DisplayCoordinateMapper.cs`
- Create: `windows-agent/SecondMonitor.Agent/Input/KeyboardKeyMapper.cs`
- Create: `tests/SecondMonitor.Agent.Tests/InputCoordinateAndKeyboardTests.cs`

**Interfaces:**
- Consumes: `SecondMonitor.Agent.Capture.DisplayInfo`
- Produces:
  - `SecondMonitor.Agent.Input.VirtualDesktopBounds(int Left, int Top, int Width, int Height)`
  - `SecondMonitor.Agent.Input.MappedMousePosition(int PixelX, int PixelY, int AbsoluteVirtualX, int AbsoluteVirtualY)`
  - `SecondMonitor.Agent.Input.DisplayCoordinateMapper`:
    - `static bool TryMapToVirtualDesktop(double normX, double normY, DisplayInfo targetDisplay, VirtualDesktopBounds virtualDesktop, out MappedMousePosition position)`
  - `SecondMonitor.Agent.Input.MappedKeyInfo(ushort VirtualKey, bool IsExtended)`
  - `SecondMonitor.Agent.Input.KeyboardKeyMapper`:
    - `static bool TryMapCode(string? domCode, out MappedKeyInfo keyInfo)`
    - `static bool IsBlockedShortcut(ushort virtualKey, IReadOnlySet<ushort> currentlyPressedKeys)`

- [ ] **Step 1: Escrever os testes falhos em `InputCoordinateAndKeyboardTests.cs` (incluindo itens 1 e 4 do Review Focus)**

- [ ] **Step 2: Executar `dotnet test` para verificar a falha (RED)**

Run: `dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --no-restore --filter InputCoordinateAndKeyboardTests`
Expected: FAIL.

- [ ] **Step 3: Implementar `DisplayCoordinateMapper.cs` e `KeyboardKeyMapper.cs`**

- [ ] **Step 4: Executar `dotnet test` para verificar aprovação (GREEN)**

Run: `dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --no-restore --filter InputCoordinateAndKeyboardTests`
Expected: PASS.

- [ ] **Step 5: Commitar**

```powershell
git add windows-agent/SecondMonitor.Agent/Input/ tests/SecondMonitor.Agent.Tests/InputCoordinateAndKeyboardTests.cs
git commit -m "feat(input): add multi-monitor coordinate mapper and keyboard mapper with shortcut filter"
```

---

### Task 2: Rastreador Anti-Stuck Keys (`PressedInputStateTracker`) e Abstração Win32 (`ILowLevelInputSender`, `Win32LowLevelInputSender`)

**Files:**
- Create: `windows-agent/SecondMonitor.Agent/Input/ILowLevelInputSender.cs`
- Create: `windows-agent/SecondMonitor.Agent/Input/Win32LowLevelInputSender.cs`
- Create: `windows-agent/SecondMonitor.Agent/Input/PressedInputStateTracker.cs`
- Create: `tests/SecondMonitor.Agent.Tests/PressedInputStateTrackerTests.cs`

**Interfaces:**
- Consumes: `VirtualDesktopBounds`, `MappedKeyInfo`
- Produces:
  - `SecondMonitor.Agent.Input.MouseButton` (`Left`, `Right`, `Middle`)
  - `SecondMonitor.Agent.Input.ILowLevelInputSender`:
    - `VirtualDesktopBounds GetVirtualDesktopBounds()`
    - `void SendMouseMove(int absoluteVirtualX, int absoluteVirtualY)`
    - `void SendMouseButton(MouseButton button, bool isDown)`
    - `void SendMouseWheel(int deltaX, int deltaY)`
    - `void SendKey(ushort virtualKey, bool isExtended, bool isDown)`
  - `SecondMonitor.Agent.Input.PressedInputStateTracker`:
    - `IReadOnlySet<ushort> PressedKeys { get; }`
    - `IReadOnlySet<MouseButton> PressedMouseButtons { get; }`
    - `void RecordMouseButton(MouseButton button, bool isDown, DateTimeOffset nowUtc)`
    - `void RecordKey(ushort virtualKey, bool isExtended, bool isDown, DateTimeOffset nowUtc)`
    - `int ReleaseAll(ILowLevelInputSender sender)`
    - `int ReleaseIfIdleExceeded(ILowLevelInputSender sender, DateTimeOffset nowUtc, TimeSpan maxIdle)`

- [ ] **Step 1: Escrever os testes falhos em `PressedInputStateTrackerTests.cs` (incluindo item 2 do Review Focus)**

- [ ] **Step 2: Executar `dotnet test` para verificar a falha (RED)**

Run: `dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --no-restore --filter PressedInputStateTrackerTests`
Expected: FAIL.

- [ ] **Step 3: Implementar `ILowLevelInputSender.cs`, `Win32LowLevelInputSender.cs` e `PressedInputStateTracker.cs`**

- [ ] **Step 4: Executar `dotnet test` para verificar aprovação (GREEN)**

Run: `dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --no-restore --filter PressedInputStateTrackerTests`
Expected: PASS.

- [ ] **Step 5: Commitar**

```powershell
git add windows-agent/SecondMonitor.Agent/Input/ tests/SecondMonitor.Agent.Tests/PressedInputStateTrackerTests.cs
git commit -m "feat(input): add Win32 SendInput adapter and anti-stuck keys state tracker"
```

---

### Task 3: Orquestrador do Canal de Controle (`InputCommandChannel`), Rate-Limiter e Comando de Console `[I]`

**Files:**
- Modify: `windows-agent/SecondMonitor.Agent/Configuration/AgentOptions.cs`
- Modify: `windows-agent/SecondMonitor.Agent/Input/IInputCommandChannel.cs`
- Create: `windows-agent/SecondMonitor.Agent/Input/InputCommandDto.cs`
- Create: `windows-agent/SecondMonitor.Agent/Input/InputCommandChannel.cs`
- Modify: `windows-agent/SecondMonitor.Agent/Session/AgentConsoleCommandProcessor.cs`
- Create: `tests/SecondMonitor.Agent.Tests/InputCommandChannelTests.cs`

**Interfaces:**
- Consumes: `SessionManager`, `IScreenCaptureSource`, `ILowLevelInputSender`, `DisplayCoordinateMapper`, `KeyboardKeyMapper`, `PressedInputStateTracker`, `AgentOptions`
- Produces:
  - `SecondMonitor.Agent.Input.InputCommandDto` & `InputCommandResult(bool Accepted, string StatusCode, double ProcessDurationMs, long? EchoClientTimestampMs)`
  - `SecondMonitor.Agent.Input.IInputCommandChannel`:
    - `bool IsEnabled { get; }`
    - `void SetEnabled(bool enabled)`
    - `InputCommandResult ProcessCommand(InputCommandDto command, DateTimeOffset nowUtc)`
    - `int ReleaseAllPressedInputs()`
    - `int EvaluateIdleWatchdog(DateTimeOffset nowUtc)`

- [ ] **Step 1: Escrever os testes falhos em `InputCommandChannelTests.cs` (incluindo itens 2, 3 e 4 do Review Focus)**

- [ ] **Step 2: Executar `dotnet test` para verificar a falha (RED)**

Run: `dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --no-restore --filter InputCommandChannelTests`
Expected: FAIL.

- [ ] **Step 3: Implementar `InputCommandDto.cs`, `InputCommandChannel.cs` e atualizar `IInputCommandChannel.cs`, `AgentOptions.cs` e `AgentConsoleCommandProcessor.cs` (`[I]` alterna controle de entrada)**

- [ ] **Step 4: Executar `dotnet test` para verificar aprovação (GREEN)**

Run: `dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --no-restore --filter InputCommandChannelTests`
Expected: PASS.

- [ ] **Step 5: Commitar**

```powershell
git add windows-agent/SecondMonitor.Agent/ tests/SecondMonitor.Agent.Tests/InputCommandChannelTests.cs
git commit -m "feat(input): implement InputCommandChannel with rate limiter, session hooks and [I] toggle"
```

---

### Task 4: Transporte Híbrido `RTCDataChannel` (`"control"`) + Fallback WebSocket (`/ws/signaling`)

**Files:**
- Modify: `windows-agent/SecondMonitor.Agent/Networking/SipsorceryVideoStreamSession.cs`
- Modify: `windows-agent/SecondMonitor.Agent/Networking/SignalingWebSocketHandler.cs`
- Modify: `windows-agent/SecondMonitor.Agent/Program.cs`
- Modify: `tests/SecondMonitor.Agent.Tests/SignalingProtocolValidationTests.cs`

**Interfaces:**
- Consumes: `IInputCommandChannel`
- Produces:
  - Suporte em `SignalingWebSocketHandler` para mensagens `input_command` e `input_toggle` autenticadas por `sessionToken`.
  - Criação automática do `RTCDataChannel` `"control"` em `SipsorceryVideoStreamSession.InitializeAndCreateOfferAsync` encaminhando mensagens JSON recebidas no DataChannel para `IInputCommandChannel.ProcessCommand` e respondendo com `input_ack`.

- [ ] **Step 1: Adicionar testes falhos de `input_command` e `input_toggle` via WebSocket em `SignalingProtocolValidationTests.cs`**

- [ ] **Step 2: Executar `dotnet test` para verificar a falha (RED)**

Run: `dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --no-restore --filter SignalingProtocolValidationTests`
Expected: FAIL.

- [ ] **Step 3: Atualizar `SipsorceryVideoStreamSession.cs`, `SignalingWebSocketHandler.cs` e `Program.cs`**

- [ ] **Step 4: Executar `dotnet test` para verificar aprovação (GREEN)**

Run: `dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --no-restore`
Expected: PASS.

- [ ] **Step 5: Commitar**

```powershell
git add windows-agent/SecondMonitor.Agent/ tests/SecondMonitor.Agent.Tests/SignalingProtocolValidationTests.cs
git commit -m "feat(networking): wire hybrid RTCDataChannel and WebSocket input control channel"
```

---

### Task 5: Controlador de Entrada no Cliente Web (`web-client/`) e Testes de Integração do M2

**Files:**
- Create: `web-client/src/input-coordinates.js`
- Create: `web-client/src/input-controller.js`
- Modify: `web-client/src/webrtc-receiver.js`
- Modify: `web-client/src/app.js`
- Modify: `web-client/public/index.html`
- Modify: `web-client/tests/client-unit.test.mjs`
- Modify: `tests/SecondMonitor.Agent.Tests/M1AcceptanceIntegrationTests.cs`
- Modify: `README.md`

**Interfaces:**
- Consumes: `RTCDataChannel` `"control"` e WebSocket `/ws/signaling`.
- Produces:
  - `computeNormalizedVideoCoordinates(clientX, clientY, rect, videoWidth, videoHeight)` em `input-coordinates.js`.
  - `RemoteInputController` em `input-controller.js` com transporte híbrido (DataChannel primário + fallback WS), listeners `blur`/`visibilitychange` enviando `release_all`, e medição de `inputRttMs`.

- [ ] **Step 1: Adicionar testes falhos em `web-client/tests/client-unit.test.mjs` (incluindo item 5 do Review Focus: cálculo de letterbox/pillarbox e envio híbrido DataChannel/WS)**

- [ ] **Step 2: Executar `node --test` para verificar a falha (RED)**

Run: `node --test web-client/tests/client-unit.test.mjs`
Expected: FAIL.

- [ ] **Step 3: Implementar `input-coordinates.js`, `input-controller.js`, atualizar `webrtc-receiver.js`, `app.js`, `index.html`, testes de integração e `README.md`**

- [ ] **Step 4: Executar suíte completa (.NET + Node.js) para verificar aprovação (GREEN)**

Run:
```powershell
dotnet test SecondMonitor.sln --no-restore
node --test web-client/tests/client-unit.test.mjs
```
Expected: PASS em 100% dos testes.

- [ ] **Step 5: Commitar**

```powershell
git add web-client/ tests/ README.md
git commit -m "feat(m2): add Chromebook remote mouse/keyboard controller and end-to-end M2 integration tests"
```
