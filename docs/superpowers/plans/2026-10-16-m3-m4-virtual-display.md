# Marcos 3 e 4 (M3 + M4): Monitor Virtual IDD e Integração da Tela Virtual — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Implementar o Módulo A (Monitor Virtual IDD com suporte multi-backend `ParsecVddDriverAdapter` + `CustomIddPipeDriverAdapter`, configuração de resolução/taxa de atualização/posição estendida via `Win32DisplayTopologyConfigurator`, ciclo de vida efêmero anti-órfão `VirtualDisplayLifecycleManager`, fallback seguro quando o driver não estiver instalado) e integrá-lo automaticamente ao pipeline de captura e interação remota (M4), além de fornecer o driver IDD C++ de referência e script de provisionamento em `virtual-display/`.

**Architecture:** `VirtualDisplayLifecycleManager` implementa `IVirtualDisplayController` sobre `IVirtualDisplayDriverAdapter` (selecionado por `CompositeVirtualDisplayAdapter`) e `IDisplayTopologyConfigurator`. Quando uma sessão solicita tela virtual estendida (`useVirtualDisplay: true`), o controlador conecta o monitor virtual, posiciona-o à direita ou à esquerda do monitor primário na resolução/FPS solicitados, descobre o `DisplayIndex` atribuído pelo Windows e o repassa para `SessionManager.BeginNegotiationAsync`. Qualquer saída dos estados ativos (`Disconnected`, `Revoked`, `Expired`, `Failed`) ou encerramento do Agente remove imediatamente o monitor virtual.

**Tech Stack:** C# / .NET 8 (`net8.0-windows`), Win32 SetupAPI / `DeviceIoControl` / `ChangeDisplaySettingsExW` P/Invoke, Named Pipes (`System.IO.Pipes`), C++17 UMDF2 `IddCx` reference driver, PowerShell, `xUnit`, Vanilla JS ES Modules + `node:test`.

**Spec:** `docs/superpowers/specs/2026-10-16-m3-m4-virtual-display-design.md`

## Global Constraints

- **Prevenção de Monitores Órfãos:** Nenhum monitor virtual criado pelo Agente pode permanecer conectado após a sessão entrar em `Disconnected`, `Revoked`, `Expired` ou `Failed`, ou após o `DisposeAsync` do `VirtualDisplayLifecycleManager`.
- **Fallback Seguro sem Travamento:** Se nenhum driver IDD estiver disponível na máquina (`Probe().IsAvailable == false`) ou se `PlugMonitorAsync` falhar, `AcquireForSessionAsync` deve retornar `IsVirtualDisplayActive = false` e usar o `FallbackDisplayIndex` físico sem lançar exceção fatal.
- **Direcionamento Automático de Captura e Input (M4):** Quando `IsVirtualDisplayActive == true`, o `SessionContext.DisplayIndex` deve ser atualizado para o `TargetDisplayIndex` do monitor virtual recém-criado, garantindo que tanto `IScreenCaptureSource` quanto `InputCommandChannel` operem sobre a tela estendida.
- **Reconfiguração ou Reconexão sem Duplicar Monitores:** Se uma nova negociação (`start_session`) ocorrer enquanto um monitor virtual já estiver ativo, o controlador deve reutilizar ou liberar o monitor virtual anterior antes de aplicar a nova resolução/posição, jamais acumulando múltiplos monitores virtuais órfãos.

## Review Focus

1. **Prevenção de Monitor Órfão em Revogação, Falha WebRTC ou Expiração de Sessão:** Quando a sessão sai de `Connected` para `Revoked`, `Failed`, `Expired` ou `Disconnected` (mas **não** durante a janela transitória de 8s em `Recovering`), o monitor virtual deve ser imediatamente removido (`UnplugMonitorAsync`) (`Task 2`).
2. **Preservação do Monitor Virtual Durante `Recovering` (Grace Period de 8s):** Uma oscilação rápida de rede que leve a sessão para `Recovering` e de volta para `Connected` **não** deve desplugar o monitor virtual no meio da sessão, evitando que o Windows mova todas as janelas abertas de volta para o monitor principal durante um *blip* de 1 segundo (`Task 2`).
3. **Fallback Transparente Quando Nenhum Driver IDD Está Instalado:** Em máquinas sem driver IDD instalado, solicitar `useVirtualDisplay: true` deve retornar `IsVirtualDisplayActive: false`, `TargetDisplayIndex: fallbackDisplayIndex` e manter a sessão WebRTC funcionando normalmente no monitor físico (`Task 2` e `Task 3`).
4. **Cálculo de Posição Estendida (`Right` vs `Left`) e Resolução em `IDisplayTopologyConfigurator`:** Posicionar à direita deve colocar a tela virtual exatamente em `BoundsX = primary.BoundsX + primary.Width`, enquanto posicionar à esquerda deve colocar em `BoundsX = primary.BoundsX - requestedWidth` (`Task 1`).
5. **Re-negociação (`start_session` repetido com nova resolução/posição) Sem Vazamento de Slots de Monitor Virtual:** Chamar `AcquireForSessionAsync` duas vezes seguidas (ex.: trocando de `1280×720` para `1920×1080`) deve manter exatamente 1 monitor virtual ativo, liberando ou reconfigurando o anterior (`Task 2`).

---

### Task 1: Modelos, Adaptadores de Driver IDD (`ParsecVdd`, `CustomIddPipe`, `Composite`) e Configurador de Topologia (`Win32DisplayTopologyConfigurator`)

**Files:**
- Create: `windows-agent/SecondMonitor.Agent/VirtualDisplay/VirtualDisplayModels.cs`
- Create: `windows-agent/SecondMonitor.Agent/VirtualDisplay/IVirtualDisplayDriverAdapter.cs`
- Create: `windows-agent/SecondMonitor.Agent/VirtualDisplay/IDisplayTopologyConfigurator.cs`
- Create: `windows-agent/SecondMonitor.Agent/VirtualDisplay/ParsecVddDriverAdapter.cs`
- Create: `windows-agent/SecondMonitor.Agent/VirtualDisplay/CustomIddPipeDriverAdapter.cs`
- Create: `windows-agent/SecondMonitor.Agent/VirtualDisplay/CompositeVirtualDisplayAdapter.cs`
- Create: `windows-agent/SecondMonitor.Agent/VirtualDisplay/Win32DisplayTopologyConfigurator.cs`
- Create: `tests/SecondMonitor.Agent.Tests/VirtualDisplayAdapterAndTopologyTests.cs`

**Interfaces:**
- Consumes: `SecondMonitor.Agent.Capture.DisplayInfo`, `SecondMonitor.Agent.Capture.IScreenCaptureSource`
- Produces:
  - `SecondMonitor.Agent.VirtualDisplay.VirtualDisplayPlacement` (`Right`, `Left`)
  - `SecondMonitor.Agent.VirtualDisplay.VirtualDisplayDriverStatus(bool IsAvailable, string DriverName, string Details)`
  - `SecondMonitor.Agent.VirtualDisplay.VirtualDisplaySessionRequest(bool UseVirtualDisplay, int FallbackDisplayIndex, int Width, int Height, int RefreshRateHz, VirtualDisplayPlacement Placement)`
  - `SecondMonitor.Agent.VirtualDisplay.VirtualDisplayActivationResult(bool IsVirtualDisplayActive, int TargetDisplayIndex, string DriverName, string StatusMessage, DisplayInfo? VirtualDisplayInfo)`
  - `SecondMonitor.Agent.VirtualDisplay.IVirtualDisplayDriverAdapter` (`DriverName`, `Probe()`, `PlugMonitorAsync(ct)`, `UnplugMonitorAsync(slotIndex, ct)`, `PingWatchdogAsync(slotIndex, ct)`)
  - `SecondMonitor.Agent.VirtualDisplay.IDisplayTopologyConfigurator` (`ConfigureAndLocateVirtualDisplayAsync(previousDisplays, width, height, refreshRateHz, placement, ct)`)

- [ ] **Step 1: Escrever os testes falhos em `VirtualDisplayAdapterAndTopologyTests.cs` (incluindo item 4 do Review Focus)**

- [ ] **Step 2: Executar `dotnet test` para verificar a falha (RED)**

Run: `dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --no-restore --filter VirtualDisplayAdapterAndTopologyTests`
Expected: FAIL.

- [ ] **Step 3: Implementar `VirtualDisplayModels.cs`, `IVirtualDisplayDriverAdapter.cs`, `IDisplayTopologyConfigurator.cs`, `ParsecVddDriverAdapter.cs`, `CustomIddPipeDriverAdapter.cs`, `CompositeVirtualDisplayAdapter.cs` e `Win32DisplayTopologyConfigurator.cs`**

- [ ] **Step 4: Executar `dotnet test` para verificar aprovação (GREEN)**

Run: `dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --no-restore --filter VirtualDisplayAdapterAndTopologyTests`
Expected: PASS.

- [ ] **Step 5: Commitar**

```powershell
git add windows-agent/SecondMonitor.Agent/VirtualDisplay/ tests/SecondMonitor.Agent.Tests/VirtualDisplayAdapterAndTopologyTests.cs
git commit -m "feat(virtual-display): add IDD driver adapters and Win32 extended display topology configurator"
```

---

### Task 2: Orquestrador de Ciclo de Vida Efêmero (`VirtualDisplayLifecycleManager`) + Comando de Console `[V]`

**Files:**
- Modify: `windows-agent/SecondMonitor.Agent/Configuration/AgentOptions.cs`
- Create: `windows-agent/SecondMonitor.Agent/VirtualDisplay/IVirtualDisplayController.cs`
- Create: `windows-agent/SecondMonitor.Agent/VirtualDisplay/VirtualDisplayLifecycleManager.cs`
- Modify: `windows-agent/SecondMonitor.Agent/Session/AgentConsoleCommandProcessor.cs`
- Create: `tests/SecondMonitor.Agent.Tests/VirtualDisplayLifecycleTests.cs`

**Interfaces:**
- Consumes: `SessionManager`, `IScreenCaptureSource`, `IVirtualDisplayDriverAdapter`, `IDisplayTopologyConfigurator`, `AgentOptions`
- Produces:
  - `SecondMonitor.Agent.VirtualDisplay.IVirtualDisplayController`:
    - `bool IsVirtualDisplayActive { get; }`
    - `int? ActiveVirtualDisplayIndex { get; }`
    - `VirtualDisplayDriverStatus GetDriverStatus()`
    - `Task<VirtualDisplayActivationResult> AcquireForSessionAsync(VirtualDisplaySessionRequest request, CancellationToken ct)`
    - `Task ReleaseActiveVirtualDisplayAsync(CancellationToken ct = default)`
    - `Task TickWatchdogAsync(CancellationToken ct = default)`

- [ ] **Step 1: Escrever os testes falhos em `VirtualDisplayLifecycleTests.cs` (incluindo itens 1, 2, 3 e 5 do Review Focus)**

- [ ] **Step 2: Executar `dotnet test` para verificar a falha (RED)**

Run: `dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --no-restore --filter VirtualDisplayLifecycleTests`
Expected: FAIL.

- [ ] **Step 3: Implementar `IVirtualDisplayController.cs`, `VirtualDisplayLifecycleManager.cs`, atualizar `AgentOptions.cs` e `AgentConsoleCommandProcessor.cs` (`[V]` diagnóstico/liberação de monitor virtual)**

- [ ] **Step 4: Executar `dotnet test` para verificar aprovação (GREEN)**

Run: `dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --no-restore --filter VirtualDisplayLifecycleTests`
Expected: PASS.

- [ ] **Step 5: Commitar**

```powershell
git add windows-agent/SecondMonitor.Agent/ tests/SecondMonitor.Agent.Tests/VirtualDisplayLifecycleTests.cs
git commit -m "feat(virtual-display): implement ephemeral VirtualDisplayLifecycleManager with anti-orphan hooks and safe fallback"
```

---

### Task 3: Integração com Sinalização (`SignalingWebSocketHandler`), `Program.cs` e Artefatos do Driver IDD (`virtual-display/`)

**Files:**
- Modify: `windows-agent/SecondMonitor.Agent/Networking/SignalingWebSocketHandler.cs`
- Modify: `windows-agent/SecondMonitor.Agent/Program.cs`
- Create: `virtual-display/driver/Driver.h`
- Create: `virtual-display/driver/Driver.cpp`
- Create: `virtual-display/scripts/install-virtual-display.ps1`
- Modify: `tests/SecondMonitor.Agent.Tests/SignalingProtocolValidationTests.cs`

**Interfaces:**
- Consumes: `IVirtualDisplayController`
- Produces:
  - `SignalingResponseEnvelope` enriquecido com `VirtualDisplaySupported`, `VirtualDisplayDriverName`, `VirtualDisplayActive`, `ActiveDisplayIndex`, `VirtualDisplayStatusMessage`.
  - Redirecionamento automático de `start_session` para o `TargetDisplayIndex` retornado por `IVirtualDisplayController.AcquireForSessionAsync`.

- [ ] **Step 1: Adicionar testes falhos de `start_session` com `useVirtualDisplay: true` e `virtualDisplayPlacement: "Left"` em `SignalingProtocolValidationTests.cs`**

- [ ] **Step 2: Executar `dotnet test` para verificar a falha (RED)**

Run: `dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --no-restore --filter SignalingProtocolValidationTests`
Expected: FAIL.

- [ ] **Step 3: Atualizar `SignalingWebSocketHandler.cs`, `Program.cs` e criar `virtual-display/driver/Driver.h`, `virtual-display/driver/Driver.cpp` e `virtual-display/scripts/install-virtual-display.ps1`**

- [ ] **Step 4: Executar `dotnet test` para verificar aprovação (GREEN)**

Run: `dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --no-restore`
Expected: PASS.

- [ ] **Step 5: Commitar**

```powershell
git add windows-agent/SecondMonitor.Agent/ virtual-display/ tests/SecondMonitor.Agent.Tests/SignalingProtocolValidationTests.cs
git commit -m "feat(m3-m4): integrate virtual display into signaling, capture, input and add reference IDD driver"
```

---

### Task 4: Controles de Monitor Virtual Estendido no Cliente Web (`web-client/`) e Testes Ponta a Ponta de M3+M4

**Files:**
- Modify: `web-client/public/index.html`
- Modify: `web-client/src/app.js`
- Modify: `web-client/tests/client-unit.test.mjs`
- Modify: `tests/SecondMonitor.Agent.Tests/M1AcceptanceIntegrationTests.cs`
- Modify: `README.md`

**Interfaces:**
- Consumes: Campos `virtualDisplaySupported`, `virtualDisplayDriverName`, `virtualDisplayActive`, `activeDisplayIndex`, `virtualDisplayStatusMessage` em `auth_response` e `webrtc_offer`.
- Produces:
  - Opção `"➕ Criar Monitor Virtual Estendido"` e seletor de posição (`Direita` / `Esquerda`) na UI do Chromebook (`index.html` / `app.js`).
  - Teste de integração ponta a ponta validando a criação do monitor virtual estendido à direita (`BoundsX = 1920`), captura e clique do mouse mapeados para a tela virtual (`DisplayIndex = 1`) e remoção automática ao encerrar a sessão.

- [ ] **Step 1: Adicionar testes falhos em `web-client/tests/client-unit.test.mjs` e `tests/SecondMonitor.Agent.Tests/M1AcceptanceIntegrationTests.cs`**

- [ ] **Step 2: Executar testes para verificar a falha (RED)**

Run: `dotnet test SecondMonitor.sln --no-restore`
Expected: FAIL.

- [ ] **Step 3: Atualizar `web-client/public/index.html`, `web-client/src/app.js`, `tests/SecondMonitor.Agent.Tests/M1AcceptanceIntegrationTests.cs` e `README.md`**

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
git commit -m "feat(m4): add virtual display UI controls and end-to-end extended desktop integration tests"
```
