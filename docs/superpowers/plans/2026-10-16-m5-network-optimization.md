# M5: Conectividade Entre Redes, Otimização e Robustez — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Implementar controle adaptativo de qualidade (AIMD discreto), reconexão resiliente com ICE Restart em duas fases (direto $\rightarrow$ relay), suporte e segurança para servidores STUN/TURN, e suíte de estabilidade prolongada (30+ minutos com prevenção de vazamento de memória).

**Architecture:** O Windows Agent recebe telemetria contínua do cliente web via `client_metrics` e opera um controlador reativo (`AdaptiveQualityController`) com 5 perfis discretos de taxa de bits e framerate. Em quedas de conectividade, o `IceRestartCoordinator` orquestra duas fases de recuperação no grace period de 8 segundos (Fase 1: direto/STUN; Fase 2: TURN relay forçado) sem desalocar o monitor virtual estendido. Credenciais STUN/TURN são geradas dinamicamente via `TurnCredentialsProvider` (RFC 5766 HMAC-SHA1). Uma suíte de estresse (`LongevityStressTests`) valida a estabilidade contínua por 30+ minutos.

**Tech Stack:** C# .NET 8, WebRTC (SIPSorcery), xUnit, Moq, JavaScript ES Modules, HTML5/CSS3, Node.js Test Runner.

**Spec:** `docs/superpowers/specs/2026-10-16-m5-network-optimization-design.md`

## Global Constraints

- Plataforma alvo: Windows 10/11 x64 (Windows Agent) e Navegador Web no Chromebook (Cliente Web);
- Framework: .NET 8 (SDK 8.0.426 em `C:\Users\lucas\.dotnet`);
- Preservação estrita de comentários, docstrings e contratos públicos estabelecidos nos marcos M1 a M4;
- O monitor virtual alocado efemeramente no M3/M4 **NUNCA** deve ser desmontado durante o período de reconexão transitória (`Recovering`), apenas em encerramento definitivo (`Disconnected`, `Revoked`, `Expired`, `Failed` ou `DisposeAsync`);
- Zero vazamento de memória ($\Delta \text{RAM} < 50 \text{ MB}$ ao longo de 30 minutos contínuos com `GC.GetTotalMemory(true)`);
- Todas as mensagens de sinalização WebSocket devem ser validadas contra esquemas JSON estritos com limite de tamanho de payload $\le 64 \text{ KB}$.

## Review Focus

1. **Oscilação Rápida de Qualidade (Ping-Pong Effect):** Flutuações pontuais de RTT ou pacotes perdidos não devem causar alternância contínua entre perfis — exigência de 3 janelas limpas consecutivas (6s) para subida e histerese;
2. **Perda de Candidatos ICE Durante ICE Restart:** O cliente web e o agente devem enfileirar e drenar candidatos ICE coletados durante a renegociação sem descartar candidatos tardios;
3. **Escalada para TURN Relay Sem Servidor Configurado:** Quando a Fase 2 (4s a 8s) for disparada e não houver servidor TURN configurado em `AgentOptions`, o sistema não deve falhar com exceção nula, devendo manter a tentativa direta até o esgotamento dos 8s;
4. **Acúmulo de Eventos de Entrada Durante Desconexão Transitória:** Fila de eventos de mouse/teclado não deve crescer indefinidamente durante o estado `Recovering`, descartando eventos obsoletos e emitindo `release_all` preventivo se a reconexão falhar;
5. **Geração de Credenciais HMAC-SHA1 com Caracteres Especiais:** Provedor de credenciais TURN deve codificar corretamente timestamps e tokens contendo caracteres alfanuméricos e separadores sem corromper a assinatura Base64.

---

### Task 1: Provedor de Credenciais STUN/TURN (`TurnCredentialsProvider`) e Configuração

**Files:**
- Modify: `windows-agent/SecondMonitor.Agent/Configuration/AgentOptions.cs`
- Create: `windows-agent/SecondMonitor.Agent/Networking/ITurnCredentialsProvider.cs`
- Create: `windows-agent/SecondMonitor.Agent/Networking/TurnCredentialsProvider.cs`
- Create: `tests/SecondMonitor.Agent.Tests/TurnCredentialsProviderTests.cs`

- [ ] **Step 1: Escrever teste com falha (RED) para `TurnCredentialsProvider`**
  - Criar `TurnCredentialsProviderTests.cs` cobrindo:
    - Retorno de servidores STUN padrão quando nenhuma opção customizada for definida;
    - Retorno de credenciais estáticas quando `TurnUsername` e `TurnCredential` forem informados;
    - Geração de credenciais efêmeras RFC 5766 com HMAC-SHA1 quando `TurnSharedSecret` estiver presente;
    - Sanitização correta e proteção do segredo compartilhado (nunca expor `TurnSharedSecret` na lista pública para o cliente web);
    - Manipulação segura de tokens com caracteres especiais (Review Focus #5).
- [ ] **Step 2: Executar teste para confirmar falha de compilação/execução**
  - `$env:DOTNET_ROOT="C:\Users\lucas\.dotnet"; $env:PATH="C:\Users\lucas\.dotnet;$env:PATH"; dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --filter "FullyQualifiedName~TurnCredentialsProviderTests"`
- [ ] **Step 3: Implementar `AgentOptions` atualizado e `TurnCredentialsProvider`**
  - Atualizar `AgentOptions.cs` com campos `StunServers`, `TurnServerUrl`, `TurnUsername`, `TurnCredential`, `TurnSharedSecret`, `TurnCredentialTtlSeconds`;
  - Implementar interface `ITurnCredentialsProvider` e classe selada `TurnCredentialsProvider` com criptografia `HMACSHA1` padrão do .NET;
  - Garantir tratamento nulo/seguro.
- [ ] **Step 4: Executar testes e verificar GREEN**
  - `$env:DOTNET_ROOT="C:\Users\lucas\.dotnet"; $env:PATH="C:\Users\lucas\.dotnet;$env:PATH"; dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --filter "FullyQualifiedName~TurnCredentialsProviderTests"`
- [ ] **Step 5: Commit da Task 1**
  - `git commit -m "feat(networking): implement TurnCredentialsProvider with RFC 5766 HMAC-SHA1 ephemeral credentials"`

---

### Task 2: Controle Adaptativo de Qualidade (`AdaptiveQualityController`)

**Files:**
- Create: `windows-agent/SecondMonitor.Agent/Streaming/QualityModels.cs`
- Create: `windows-agent/SecondMonitor.Agent/Streaming/IAdaptiveQualityController.cs`
- Create: `windows-agent/SecondMonitor.Agent/Streaming/AdaptiveQualityController.cs`
- Modify: `windows-agent/SecondMonitor.Agent/Streaming/IScreenStreamPublisher.cs`
- Create: `tests/SecondMonitor.Agent.Tests/AdaptiveQualityControllerTests.cs`

- [ ] **Step 1: Escrever teste com falha (RED) para `AdaptiveQualityController`**
  - Criar `AdaptiveQualityControllerTests.cs` cobrindo:
    - Inicialização no Perfil P2 (Equilibrado: 1280x720, 30 FPS, 3500 kbps);
    - Decaimento imediato para nível inferior em caso de perda de pacotes > 3% em uma janela de 2s;
    - Decaimento imediato em caso de RTT > 180 ms ou Jitter > 50 ms;
    - Bloqueio de piso mínimo no Perfil P0 (1000 kbps / 20 FPS);
    - Promoção progressiva para nível superior apenas após 3 janelas consecutivas (6s) com 0% de perda e RTT < 60 ms (Review Focus #1 - Ping-Pong suppression);
    - Bloqueio de teto máximo no Perfil P4 (10000 kbps / 60 FPS) ou teto configurado pelo operador;
    - Notificação via evento `OnQualityProfileChanged` quando o perfil mudar.
- [ ] **Step 2: Executar teste para confirmar falha (RED)**
  - `$env:DOTNET_ROOT="C:\Users\lucas\.dotnet"; $env:PATH="C:\Users\lucas\.dotnet;$env:PATH"; dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --filter "FullyQualifiedName~AdaptiveQualityControllerTests"`
- [ ] **Step 3: Implementar `QualityModels.cs`, `AdaptiveQualityController.cs` e atualizar `IScreenStreamPublisher`**
  - Definir enum `QualityProfileLevel` (0 a 4) e record `QualityProfile`;
  - Implementar lógica AIMD com contadores de estabilidade e janelas deslizantes;
  - Adicionar método `SetTargetQuality(int bitrateKbps, int fps)` em `IScreenStreamPublisher`.
- [ ] **Step 4: Executar testes e verificar GREEN**
  - `$env:DOTNET_ROOT="C:\Users\lucas\.dotnet"; $env:PATH="C:\Users\lucas\.dotnet;$env:PATH"; dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --filter "FullyQualifiedName~AdaptiveQualityControllerTests"`
- [ ] **Step 5: Commit da Task 2**
  - `git commit -m "feat(streaming): implement AdaptiveQualityController with discrete AIMD quality scaling"`

---

### Task 3: Coordenador de Reconexão e ICE Restart em Duas Fases (`IceRestartCoordinator`)

**Files:**
- Create: `windows-agent/SecondMonitor.Agent/Networking/IIceRestartCoordinator.cs`
- Create: `windows-agent/SecondMonitor.Agent/Networking/IceRestartCoordinator.cs`
- Modify: `windows-agent/SecondMonitor.Agent/Networking/SignalingWebSocketHandler.cs`
- Modify: `windows-agent/SecondMonitor.Agent/Program.cs`
- Create: `tests/SecondMonitor.Agent.Tests/IceRestartCoordinatorTests.cs`
- Modify: `tests/SecondMonitor.Agent.Tests/SignalingProtocolValidationTests.cs`

- [ ] **Step 1: Escrever teste com falha (RED) para `IceRestartCoordinator` e Sinalização M5**
  - Criar `IceRestartCoordinatorTests.cs` cobrindo:
    - Transição de estado de `Connected` para `Recovering` ao detectar queda de transporte;
    - Disparo de Fase 1 (0 a 4s): emissão de oferta SDP com `iceRestart: true` e `forceRelay: false`;
    - Disparo de Fase 2 (4 a 8s): escalada para `forceRelay: true` caso o canal permaneça inativo e TURN exista;
    - Tratamento gracioso quando nenhum TURN estiver configurado (permanecer em direto sem lançar exceção - Review Focus #3);
    - Retorno imediato a `Connected` com cancelamento de timers ao receber resposta e restabelecimento;
    - Preservação do slot do monitor virtual e descarte controlado de fila de entrada durante a recuperação (Review Focus #4);
    - Expiração aos 8s acionando encerramento de sessão e liberação do monitor virtual.
- [ ] **Step 2: Executar testes para confirmar falha (RED)**
  - `$env:DOTNET_ROOT="C:\Users\lucas\.dotnet"; $env:PATH="C:\Users\lucas\.dotnet;$env:PATH"; dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --filter "FullyQualifiedName~IceRestartCoordinatorTests"`
- [ ] **Step 3: Implementar `IceRestartCoordinator.cs` e integrar com `SignalingWebSocketHandler` e `Program.cs`**
  - Implementar lógica de duas fases com timers de precisão;
  - Integrar handler para mensagens `client_metrics` no `SignalingWebSocketHandler`, repassando para `AdaptiveQualityController`;
  - Integrar disparo de `quality_changed` e respostas a `ice_restart`;
  - Registrar serviços em `Program.cs`.
- [ ] **Step 4: Executar testes unitários e verificar GREEN**
  - `$env:DOTNET_ROOT="C:\Users\lucas\.dotnet"; $env:PATH="C:\Users\lucas\.dotnet;$env:PATH"; dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --filter "FullyQualifiedName~IceRestartCoordinatorTests"`
- [ ] **Step 5: Commit da Task 3**
  - `git commit -m "feat(networking): implement two-phase IceRestartCoordinator and signaling extensions"`

---

### Task 4: Atualização do Cliente Web e Suíte de Estresse Prolongado de 30 Minutos (`LongevityStressTests`)

**Files:**
- Modify: `web-client/src/app.js`
- Modify: `web-client/src/session-builder.js`
- Modify: `web-client/tests/client-unit.test.mjs`
- Create: `tests/SecondMonitor.Agent.Tests/LongevityStressTests.cs`
- Modify: `README.md`

- [ ] **Step 1: Escrever teste com falha (RED) para cliente web (M5)**
  - Adicionar testes em `web-client/tests/client-unit.test.mjs`:
    - Tratamento de `webrtc_offer` com `iceRestart: true` sem recriar objeto `RTCPeerConnection`;
    - Aplicação de `iceTransportPolicy: "relay"` quando `forceRelay: true` for recebido;
    - Enfileiramento seguro de candidatos ICE recebidos durante ICE restart (Review Focus #2);
    - Construção correta de payload `client_metrics` agregando dados de decodificação e transporte.
- [ ] **Step 2: Executar testes de cliente web para confirmar falha**
  - `node --test web-client/tests/client-unit.test.mjs`
- [ ] **Step 3: Implementar suporte a M5 em `web-client/src/app.js` e `session-builder.js`**
  - Configurar envio periódico de `client_metrics` (1s);
  - Adicionar manipulação de `iceRestart` e `forceRelay` no `app.js`;
  - Exibir badge com perfil de qualidade ativo na barra de status.
- [ ] **Step 4: Criar suíte de estabilidade contínua `LongevityStressTests.cs`**
  - Implementar teste automatizado simulando 30 minutos contínuos (com modo acelerado `TimeDilation` para execução em CI em < 3 segundos e modo em tempo real);
  - Injetar 6 falhas de rede transitórias (a cada 5 min virtuais) e validar 100% de recuperação via ICE restart;
  - Validar baseline de memória garantindo $\Delta \text{RAM} < 50 \text{ MB}$;
  - Validar zero teclas presas.
- [ ] **Step 5: Executar todas as suítes e verificar GREEN**
  - `node --test web-client/tests/client-unit.test.mjs`
  - `$env:DOTNET_ROOT="C:\Users\lucas\.dotnet"; $env:PATH="C:\Users\lucas\.dotnet;$env:PATH"; dotnet test SecondMonitor.sln --no-restore`
- [ ] **Step 6: Atualizar documentação em `README.md` com arquitetura M5**
- [ ] **Step 7: Commit da Task 4**
  - `git commit -m "feat(m5): add web client adaptive metrics, ICE restart handling, and longevity stress tests"`

---

### Task 5: Revisão Integral da Branch (Subagente `pro`), Correções e Merge na `master`

- [ ] **Step 1: Submeter branch `feat/m5-network-optimization` para revisão de código pelo subagente `pro`**
  - Verificar conformidade com a especificação, ausência de deadlocks assíncronos e integridade do monitor virtual.
- [ ] **Step 2: Corrigir eventuais apontamentos (Critical, Important, Minor)**
- [ ] **Step 3: Executar suítes de validação completas (.NET + Node)**
- [ ] **Step 4: Mesclar `feat/m5-network-optimization` na branch `master` e atualizar `task.md`**
