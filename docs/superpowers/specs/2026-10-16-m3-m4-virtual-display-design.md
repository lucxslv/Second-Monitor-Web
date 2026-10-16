# Especificação Técnica e Arquitetural — Marcos 3 e 4 (M3 + M4): Monitor Virtual IDD e Integração da Tela Virtual

**Data:** 2026-10-16  
**Status:** Revisado (Pronto para Plano de Implementação)  
**Escopo de Referência:** Projeto Segundo Monitor Virtual via Navegador — Versão 1.0 (Seções 4.6, 5 — Módulo A, 6 — Etapas 3 e 4, 10)  
**Ambiente Alvo:** Microsoft Windows 11 Pro (Build 26300, x64) $\leftarrow$ Navegador Chromium / ChromeOS (Chromebook)

---

## 1. Propósito e Objetivos de M3 + M4

Os **Marcos 3 e 4 (M3 + M4)** implementam o **Módulo A (Monitor Virtual)** e sua integração completa com os módulos de **Captura/Transmissão (M1)** e **Interação Remota (M2)**:
1. **Abstração e Multi-Backend de Driver IDD (`IVirtualDisplayController`):**
   - Suporte a drivers baseados em **Windows Indirect Display Driver (IDD / UMDF2)** através de adaptadores desacoplados:
     - `ParsecVddDriverAdapter`: comunicação nativa Win32 (`SetupDiGetClassDevsW` + `CreateFileW` + `DeviceIoControl`) com o driver IDD assinado `Parsec Virtual Display Adapter` (`0x0022e004` add monitor, `0x0022e008` remove monitor, `0x0022e00c` watchdog ping).
     - `CustomIddPipeDriverAdapter`: comunicação via Named Pipe (`\\.\pipe\SecondMonitorIddControl`) com o driver IDD de referência incluso em `virtual-display/driver/`.
   - **Fallback Seguro e Determinístico:** Se nenhum driver IDD estiver instalado na máquina host quando o usuário solicitar uma sessão, o Agente não falha nem trava; ele informa `virtualDisplayAvailable: false` / `virtualDisplayActive: false` na sinalização, registra um aviso claro no log (com instruções para `virtual-display/scripts/install-virtual-display.ps1`) e opera de forma transparente sobre o monitor físico selecionado.
2. **Configuração Dinâmica de Resolução, Taxa de Atualização e Posição (`Win32DisplayTopologyConfigurator`):**
   - Assim que o monitor virtual é conectado pelo driver IDD, o configurador localiza o novo `\\.\DISPLAY<N>` e aplica via `EnumDisplaySettingsExW` + `ChangeDisplaySettingsExW(..., CDS_UPDATEREGISTRY | CDS_NORESET)` + `ChangeDisplaySettingsExW(null, null, ...)` a resolução solicitada (`1280×720`, `1366×768`, `1920×1080`), a frequência (`30 Hz` ou `60 Hz`) e a posição da área de trabalho estendida (`Right` por padrão em `BoundsX = PrimaryWidth, BoundsY = 0`, ou `Left` em `BoundsX = -VirtualWidth, BoundsY = 0`).
3. **Ciclo de Vida Efêmero Anti-Órfão (`VirtualDisplayLifecycleManager`):**
   - O monitor virtual **só existe enquanto houver uma sessão ativa** (`Negotiating`, `Connected` ou `Recovering`).
   - Quando a sessão transita para `Disconnected`, `Revoked`, `Expired` ou `Failed` — ou quando o Agente é encerrado (`DisposeAsync`) — o monitor virtual é **imediatamente removido**, devolvendo todas as janelas abertas ao monitor principal do Windows e evitando que programas fiquem presos em uma tela invisível.
   - Durante a sessão ativa, um timer de *heartbeat* (`TickWatchdogAsync` a cada 1 segundo) renova o lease junto ao driver IDD; se o processo do Agente sofrer terminação abrupta, o próprio driver IDD desconecta o monitor virtual após expirar o timeout de watchdog.
4. **Integração Automática com Captura e Interação (Etapa 4 / M4):**
   - Quando o Chromebook envia `start_session` com `"useVirtualDisplay": true` (ou seleciona a opção `"Criar Segundo Monitor Virtual (Estendido)"` no seletor de telas da UI web):
     1. O `VirtualDisplayLifecycleManager` adquire e posiciona o monitor virtual na resolução/FPS solicitados;
     2. Descobre o `DisplayIndex` real atribuído pelo Windows ao monitor virtual recém-conectado;
     3. Redireciona automaticamente a captura (`IScreenCaptureSource`) e o mapeamento de coordenadas de mouse (`InputCommandChannel` $\rightarrow$ `SessionContext.DisplayIndex`) para esse `DisplayIndex`, permitindo arrastar janelas entre o monitor físico principal e o Chromebook com cursor e cliques confinados exatamente à tela estendida.
5. **Código-Fonte de Referência e Scripts de Provisionamento (`virtual-display/`):**
   - `virtual-display/driver/`: código-fonte C++17 de referência do driver UMDF2 IDD (`Driver.h`, `Driver.cpp`) documentando a extensão de controle dinâmico (`plug`/`unplug`/`heartbeat`) sobre `IddCx`.
   - `virtual-display/scripts/install-virtual-display.ps1`: script PowerShell de verificação e assistência de instalação do driver IDD no Windows 11.

---

## 2. Arquitetura dos Componentes de M3 + M4

```text
windows-agent/SecondMonitor.Agent/
├── VirtualDisplay/
│   ├── VirtualDisplayModels.cs              # VirtualDisplayPlacement, VirtualDisplayRequest, VirtualDisplayLease, DriverStatus
│   ├── IVirtualDisplayDriverAdapter.cs      # Contrato baixo nível do adaptador IDD (Probe, Plug, Unplug, Ping)
│   ├── IDisplayTopologyConfigurator.cs      # Contrato para posicionamento estendido e resolução/Hz e descoberta de DisplayInfo
│   ├── ParsecVddDriverAdapter.cs            # Adaptador Win32 SetupAPI + DeviceIoControl para Parsec VDD (0x0022e004..0x0022e00c)
│   ├── CustomIddPipeDriverAdapter.cs        # Adaptador Named Pipe (\\.\pipe\SecondMonitorIddControl) para driver IDD próprio
│   ├── CompositeVirtualDisplayAdapter.cs    # Seleciona automaticamente o primeiro driver IDD disponível na máquina
│   ├── Win32DisplayTopologyConfigurator.cs  # P/Invoke ChangeDisplaySettingsExW para resolução, Hz e posição (Direita/Esquerda)
│   ├── IVirtualDisplayController.cs         # Contrato de alto nível consumido por Session/Signaling/Console
│   └── VirtualDisplayLifecycleManager.cs    # Orquestrador efêmero acoplado ao SessionManager + Watchdog + Fallback
virtual-display/
├── driver/
│   ├── Driver.h                             # Definições IOCTL/Named Pipe e estruturas de modo do driver IDD UMDF2
│   └── Driver.cpp                           # Implementação de referência IddCx com chegada/remoção dinâmica de monitor
└── scripts/
    └── install-virtual-display.ps1          # Script PowerShell para diagnóstico e instalação assistida do driver IDD
```

---

## 3. Fluxo de Criação, Captura e Destruição da Tela Virtual (M3 + M4)

1. **Descoberta na Autenticação (`auth_response`):**
   - `SignalingWebSocketHandler` consulta `IVirtualDisplayController.GetDriverStatus()` e inclui em `auth_response`:
     - `"virtualDisplaySupported": true | false`
     - `"virtualDisplayDriverName": "Parsec Virtual Display Adapter" | "SecondMonitor Custom IDD" | "Nenhum driver IDD instalado (modo fallback)"`
2. **Início da Sessão (`start_session`):**
   - O cliente web envia `"useVirtualDisplay": true` (padrão quando suportado ou selecionado no dropdown `"➕ Segundo Monitor Virtual Estendido"`).
   - `SignalingWebSocketHandler` chama `await _virtualDisplayController.AcquireForSessionAsync(request, ct)`:
     - Se o driver IDD estiver disponível:
       - Conecta o monitor virtual (`PlugMonitorAsync`);
       - Configura a resolução (`width × height @ fps Hz`) e a posição estendida (`Right` ou `Left` do monitor principal) via `IDisplayTopologyConfigurator.ApplyExtendedTopologyAsync`;
       - Retorna `VirtualDisplayActivationResult(IsVirtualDisplayActive: true, TargetDisplayIndex: <índice do monitor virtual>, StatusMessage: ...)`.
     - Se o driver IDD não estiver instalado ou falhar:
       - Não interrompe a sessão; retorna `VirtualDisplayActivationResult(IsVirtualDisplayActive: false, TargetDisplayIndex: requestedFallbackDisplayIndex, StatusMessage: "Driver IDD ausente; usando monitor físico em fallback seguro")`.
   - `SessionManager.BeginNegotiationAsync` recebe `TargetDisplayIndex`, garantindo que **tanto a captura de vídeo (`IScreenCaptureSource`) quanto a injeção de mouse (`InputCommandChannel`)** operem automaticamente sobre o monitor virtual recém-criado!
3. **Manutenção (Watchdog Heartbeat):**
   - A cada 1 segundo, o loop de manutenção chama `await _virtualDisplayController.TickWatchdogAsync(ct)`, enviando o pulso de vida ao driver IDD ativo.
4. **Destruição Automática Anti-Órfão:**
   - Quando `SessionManager.OnStateChanged` transita para `Disconnected`, `Revoked`, `Expired` ou `Failed` (ou no comando `[V]` do console / `DisposeAsync`), `VirtualDisplayLifecycleManager` chama imediatamente `ReleaseActiveVirtualDisplayAsync()`, desplugando o monitor virtual no driver IDD para que o Windows recolha todas as janelas de volta ao monitor principal.
