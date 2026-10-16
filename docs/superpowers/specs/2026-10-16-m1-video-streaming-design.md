# Especificação Técnica e Arquitetural — Marco 1 (M1): Transmissão Multiplataforma e Investigação de Monitor Virtual

**Data:** 2026-10-16  
**Status:** Revisado (Pronto para Plano de Implementação)  
**Escopo de Referência:** Projeto Segundo Monitor Virtual via Navegador — Versão 1.0  
**Ambiente Alvo Validado:** Microsoft Windows 11 Pro (Build 26300, x64) $\rightarrow$ Navegador Chromium / ChromeOS (Chromebook)

---

## 1. Contexto, Propósito e Critérios de Sucesso do M1

### 1.1. Visão Geral do Projeto e Papel do M1
O objetivo final do sistema é permitir que um Chromebook atue como um segundo monitor real de um computador Windows 11, acessado exclusivamente pelo navegador (sem aplicativos nativos ou extensões no Chromebook).

O **Marco 1 (M1 — Transmissão Multiplataforma)** tem como propósito reduzir o risco técnico validando a cadeia completa de **captura de tela no Windows, codificação de vídeo, sinalização autenticada, transporte WebRTC (em rede local e entre redes distintas via STUN/TURN), reprodução contínua no navegador, coleta de métricas por estágio e recuperação de falhas**, em paralelo à investigação estruturada da solução de driver de monitor virtual (IDD).

### 1.2. Entregáveis Obrigatórios do M1
1. Estrutura inicial do repositório (`docs/`, `windows-agent/`, `web-client/`, `virtual-display/`, `tests/`).
2. Agente Windows em C# / .NET capaz de enumerar monitores e capturar a tela selecionada sem executar captura/codificação ociosa quando não houver sessão ativa.
3. Cliente Web (HTML/CSS/JS) servido sem dependências nativas no Chromebook, capaz de autenticar, negociar WebRTC, exibir o vídeo e apresentar HUD de métricas e marcador visual experimental de latência.
4. Mecanismo de sinalização WebSocket com máquina de estados explícita,Agente Windows como ofertante SDP (Offerer) e fila de candidatos ICE pré-SDP (`PendingIceCandidatesQueue`).
5. Configuração completa de WebRTC (DTLS-SRTP obrigatório, STUN/TURN configuráveis, suporte a credenciais TURN efêmeras e política `all` ou `relay`).
6. Procedimento documentado e validado para conexão na mesma rede local (LAN).
7. Caminho técnico comprovado e configurável para conexão entre redes diferentes (STUN/TURN + suporte a túneis/redes overlay sem contornar a autenticação do Agente).
8. Registro estruturado de métricas de desempenho separadas por estágio (`logs/metrics-<sessionId>.jsonl`).
9. Documentação de escopo, arquitetura, decisões técnicas, investigação comparativa de Monitor Virtual (`virtual-display/README.md`) e guia de execução/testes.

---

## 2. Arquitetura do Sistema e Estrutura do Repositório

### 2.1. Layout do Repositório
```text
Second-Monitor-Web/
├── docs/
│   ├── scope.md
│   ├── architecture.md
│   ├── decisions.md
│   └── superpowers/
│       ├── specs/
│       │   └── 2026-10-16-m1-video-streaming-design.md
│       └── plans/
├── windows-agent/
│   └── SecondMonitor.Agent/
│       ├── Capture/
│       │   ├── DisplayInfo.cs
│       │   ├── RawFrame.cs
│       │   ├── IScreenCaptureSource.cs
│       │   ├── DxgiScreenCapture.cs
│       │   ├── GdiScreenCapture.cs
│       │   └── CompositeScreenCaptureFactory.cs
│       ├── Input/
│       │   └── IInputCommandChannel.cs
│       ├── Networking/
│       │   ├── SignalingMessages.cs
│       │   ├── PendingIceCandidateQueue.cs
│       │   ├── IceServerConfigurationService.cs
│       │   ├── IVideoStreamSession.cs
│       │   ├── SipsorceryVideoStreamSession.cs
│       │   └── SignalingWebSocketMiddleware.cs
│       ├── Session/
│       │   ├── SessionState.cs
│       │   ├── SessionContext.cs
│       │   ├── PairingPinManager.cs
│       │   ├── AuthRateLimiter.cs
│       │   ├── SessionManager.cs
│       │   └── PerformanceMetricsCollector.cs
│       ├── Configuration/
│       │   └── AgentOptions.cs
│       ├── Program.cs
│       └── appsettings.json
├── web-client/
│   ├── public/
│   │   ├── index.html
│   │   ├── styles.css
│   │   └── latency-stamp.html
│   └── src/
│       ├── state-machine.js
│       ├── ice-queue.js
│       ├── signaling-client.js
│       ├── webrtc-receiver.js
│       ├── metrics-collector.js
│       └── app.js
├── virtual-display/
│   └── README.md
├── tests/
│   └── SecondMonitor.Agent.Tests/
│       ├── SessionStateMachineTests.cs
│       ├── PairingAndRateLimiterTests.cs
│       ├── PendingIceCandidateQueueTests.cs
│       ├── SignalingProtocolValidationTests.cs
│       ├── IceServerConfigurationTests.cs
│       ├── ScreenCaptureTests.cs
│       └── MetricsCollectorTests.cs
├── SecondMonitor.sln
└── README.md
```

### 2.2. Isolamento de Responsabilidades
- **`Capture/`**: Exclusivamente captura de quadros de vídeo do monitor selecionado no Windows e redimensionamento para a geometria alvo (`1280×720` padrão). Não conhece rede, WebRTC nem autenticação.
- **`Session/`**: Gerencia o ciclo de vida da sessão, máquina de estados (`SessionState`), geração e expiração de PIN de uso único, rate-limiting por IP e global com backoff exponencial, validação de tokens CSPRNG e agregação/persistência de métricas em disco.
- **`Networking/`**: Gerencia o transporte HTTP/HTTPS (Kestrel), validação de `Origin` e schema das mensagens WebSocket (`/ws/signaling`), fila de candidatos ICE pré-SDP, geração de credenciais TURN temporárias e empacotamento RTP/VP8 sobre `SIPSorcery`.
- **`Input/`**: Define contratos vazios/preparatórios no M1 para recepção de comandos autenticados que serão implementados no M2.
- **`web-client/`**: Aplicação front-end executada no navegador do Chromebook sem dependências externas em tempo de execução, servida estaticamente pelo Agente Windows.

---

## 3. Fluxo de Sinalização, Fila de Candidatos ICE e Máquina de Estados

### 3.1. Máquina de Estados Explícita
Tanto o Agente Windows (`SessionState`) quanto o Cliente Web (`ClientSessionState`) operam sobre a seguinte máquina de estados determinística:

```mermaid
stateDiagram-v2
    [*] --> Disconnected
    Disconnected --> Authenticating : WebSocket aberto + envio de auth_request
    Authenticating --> Authorized : PIN válido (PIN invalidado + emissão de sessionToken)
    Authenticating --> Disconnected : PIN inválido / Rate-limited / Timeout
    Authorized --> Negotiating : start_session válido (Agente cria PeerConnection + envia SDP Offer)
    Negotiating --> Connected : SDP Answer aplicado + ICE/DTLS estabelecido (media pronta)
    Connected --> Recovering : ICE state = disconnected (inicia janela de tolerância)
    Recovering --> Connected : ICE restabelecido dentro da janela de tolerância
    Recovering --> Negotiating : ICE restart / recriação controlada da PeerConnection
    Negotiating --> Failed : Erro de negociação SDP/ICE ou timeout
    Recovering --> Failed : ICE state = failed ou fim da janela de tolerância
    Authorized --> Expired : TTL do sessionToken atingido
    Connected --> Expired : TTL do sessionToken atingido sem renovação
    Authorized --> Revoked : Revogação explícita pelo usuário/agente
    Negotiating --> Revoked : Revogação explícita pelo usuário/agente
    Connected --> Revoked : Revogação explícita pelo usuário/agente
    Recovering --> Revoked : Revogação explícita pelo usuário/agente
    Failed --> Disconnected : Limpeza determinística de recursos
    Expired --> Disconnected : Invalidação de token + fechamento de conexões
    Revoked --> Disconnected : Invalidação imediata de token + teardown DTLS/WS
    Connected --> Disconnected : session_end voluntário + limpeza
```

### 3.2. Sequência de Sinalização (Agente Windows como Ofertante SDP)
O Agente Windows atua sempre como **Ofertante (Offerer)** e o navegador do Chromebook como **Respondente (Answerer)**:

1. **Autenticação do PIN (`Authenticating`):**
   - O Chromebook abre o WebSocket (`/ws/signaling`) e envia:
     ```json
     { "type": "auth_request", "pin": "482910", "clientName": "Chromebook-Web" }
     ```
2. **Autorização da Sessão (`Authorized`):**
   - O Agente verifica o rate-limiter (IP + global) e valida o PIN.
   - Sendo válido, o Agente **invalida imediatamente o PIN usado**, cria a sessão no estado `Authorized`, gera um `sessionToken` criptográfico de 256 bits (codificado em Base64Url) com timestamp de expiração e responde:
     ```json
     {
       "type": "auth_response",
       "success": true,
       "sessionId": "b9f2...",
       "sessionToken": "token_256_bits...",
       "expiresAtUtc": "2026-10-16T11:30:00Z",
       "displays": [
         { "index": 0, "name": "DISPLAY1", "width": 1920, "height": 1080, "isPrimary": true }
       ],
       "iceServers": [
         { "urls": ["stun:stun.l.google.com:19302"] }
       ],
       "iceTransportPolicy": "all"
     }
     ```
3. **Solicitação de Início (`start_session`):**
   - O Chromebook envia a configuração desejada acompanhada do `sessionToken`:
     ```json
     {
       "type": "start_session",
       "sessionToken": "token_256_bits...",
       "displayIndex": 0,
       "width": 1280,
       "height": 720,
       "fps": 30
     }
     ```
4. **Criação do WebRTC e Envio da Oferta SDP (`Negotiating`):**
   - O Agente valida o `sessionToken`, adquire o lock exclusivo de sessão (`SemaphoreSlim`), transiciona para `Negotiating`, inicializa a captura e o `RTCPeerConnection` com a trilha de vídeo (`sendonly`), gera a oferta SDP e envia:
     ```json
     {
       "type": "webrtc_offer",
       "sessionId": "b9f2...",
       "sdp": "v=0\r\no=..."
     }
     ```
5. **Devolução da Resposta SDP (`webrtc_answer`):**
   - O navegador aplica `setRemoteDescription(offer)`, drena eventuais candidatos ICE recebidos precocemente da sua fila local, cria a resposta via `createAnswer()`, aplica `setLocalDescription(answer)` e envia:
     ```json
     {
       "type": "webrtc_answer",
       "sessionToken": "token_256_bits...",
       "sdp": "v=0\r\no=..."
     }
     ```
   - O Agente valida o `sessionToken`, aplica a descrição remota (`SetRemoteDescription`) e drena imediatamente sua `PendingIceCandidateQueue`.
6. **Troca Bidirecional de Candidatos ICE (`ice_candidate`):**
   - Tanto o Agente quanto o navegador enviam candidatos Trickle ICE à medida que são descobertos:
     ```json
     {
       "type": "ice_candidate",
       "sessionToken": "token_256_bits...",
       "candidate": "candidate:...",
       "sdpMid": "0",
       "sdpMLineIndex": 0
     }
     ```
7. **Estabelecimento Efetivo da Sessão (`Connected`):**
   - A sessão só transiciona para `Connected` quando o estado da conexão WebRTC (`RTCPeerConnectionState`) atinge `connected`. O Agente notifica o cliente com `{ "type": "session_state", "state": "Connected" }` e inicia o envio contínuo de quadros codificados.

### 3.3. Enfileiramento de Candidatos ICE Pré-SDP (`PendingIceCandidateQueue`)
Como candidatos ICE podem chegar pela rede antes que a oferta SDP (no cliente) ou a resposta SDP (no agente) tenha sido processada e aplicada:
- Cada sessão mantém uma instância de `PendingIceCandidateQueue` (no C# e no JS) com estado booleano `IsRemoteDescriptionSet`.
- Se `IsRemoteDescriptionSet == false` quando um `ice_candidate` é recebido, o candidato é enfileirado (limite máximo de 64 candidatos por negociação para evitar exaustão de memória).
- No instante em que a descrição remota (`Offer` ou `Answer`) é aplicada com sucesso, `MarkRemoteDescriptionSetAndDrain()` marca a flag como `true` e entrega todos os candidatos enfileirados em ordem FIFO para a `RTCPeerConnection`.
- Ao reiniciar a negociação (ex.: recuperação de falha) ou encerrar a sessão, a fila é limpa e `IsRemoteDescriptionSet` volta para `false`.

---

## 4. Segurança, Autenticação e Controle de Acesso

### 4.1. PIN de Pareamento com Expiração e Uso Único
- O `PairingPinManager` gera um PIN numérico de 6 dígitos usando `RandomNumberGenerator.GetInt32(0, 1_000_000)` formatado com zeros à esquerda (`D6`).
- **Expiração (TTL):** Cada PIN expira após **5 minutos** (configurável em `AgentOptions.PinExpirationMinutes`).
- **Uso Único (One-Time Use):** Assim que um cliente autentica com sucesso usando o PIN atual, esse PIN é **imediatamente consumido/invalidado**. Um segundo dispositivo (ou tentativa subsequente) não consegue reutilizar o mesmo PIN; um novo pareamento exige a geração explícita de um novo PIN no Agente (via comando no console/CLI ou rotação programada).

### 4.2. Limitação de Tentativas (Por IP e Global) com Backoff Progressivo
O `AuthRateLimiter` protege o endpoint de autenticação em duas camadas simultâneas:
1. **Por Endereço IP:**
   - Rastreia falhas consecutivas por IP de origem.
   - A partir da 3ª falha, impõe atraso progressivo obrigatório: $\text{delay} = 2^{(n - 2)}$ segundos (ex.: 3ª falha = $2\text{s}$, 4ª = $4\text{s}$, 5ª = $8\text{s}$).
   - Ao atingir **5 falhas consecutivas**, o IP entra em **lockout por 5 minutos**.
2. **Global no Agente:**
   - Para impedir ataques distribuídos (múltiplos IPs ou rotação via proxy/túnel) contra o espaço de $10^6$ combinações do PIN:
   - Se o total global de falhas em qualquer janela deslizante de 1 minuto atingir **10 tentativas**, o Agente aplica backoff global e **invalida preventivamente o PIN ativo**, exigindo rotação manual no console do Windows.

### 4.3. Token de Sessão, Validação por Comando e Proteção de Origem
- **Token de Sessão:** String de 32 bytes aleatórios (`RandomNumberGenerator.GetBytes(32)`) codificada em Base64Url, vinculada ao `SessionId` e com TTL configurável (padrão: **8 horas** de duração máxima e expiração por inatividade se desconectado).
- **Autorização em Todos os Comandos Sensíveis:** Toda mensagem recebida no WebSocket após `auth_request` (`start_session`, `webrtc_answer`, `ice_candidate`, `client_metrics`, `session_end`, `request_recovery`) **deve** conter o campo `sessionToken`. O Agente valida o token em tempo constante (`CryptographicOperations.FixedTimeEquals`) antes de executar a ação. Mensagens sem token ou com token inválido/expirado/revogado são rejeitadas com `{ "type": "error", "code": "UNAUTHORIZED" }` e fechamento imediato do WebSocket.
- **Validação de Schema e Tamanho:** O servidor rejeita mensagens WebSocket maiores que **64 KB** ou com JSON malformado / tipos desconhecidos.
- **Validação de `Origin`:** No upgrade do WebSocket, o Agente valida o cabeçalho `Origin`. Por padrão, aceita apenas a mesma origem do servidor HTTP/HTTPS do Agente ou origens explicitamente listadas em `AgentOptions.AllowedOrigins`.

### 4.4. HTTPS/WSS e Segurança em Túneis / Redes Diferentes
- O Kestrel suporta execução em **HTTP (`http://` / `ws://`)** para testes rápidos em LAN e **HTTPS (`https://` / `wss://`)** com certificado PFX/PEM configurável (`AgentOptions.TlsCertificatePath`) quando o navegador ou a rede exigir contexto seguro.
- Quando exposto por túnel (Cloudflare Tunnel, Tailscale Funnel, ngrok) ou redirecionamento de porta, o Agente **nunca** confia cegamente na rede de transporte: o pareamento por PIN + validação de `sessionToken` em cada comando permanece obrigatório.
- **Credenciais TURN Temporárias:** O `IceServerConfigurationService` suporta tanto credenciais TURN estáticas quanto geração dinâmica de credenciais temporárias padrão REST TURN (`coturn` `use-auth-secret` via HMAC-SHA1 sobre `<timestamp_expiracao>:<sessionId>`), garantindo que credenciais enviadas ao navegador tenham vida curta (ex.: 1 hora).

---

## 5. Pipeline de Captura, Codificação e Ociosidade de CPU

### 5.1. Estratégia de Captura (`Capture/`)
- **Interface `IScreenCaptureSource`:**
  - `IReadOnlyList<DisplayInfo> GetAvailableDisplays()`
  - `Task StartAsync(int displayIndex, int targetWidth, int targetHeight, CancellationToken ct)`
  - `ValueTask<RawFrame?> CaptureFrameAsync(CancellationToken ct)`
  - `ValueTask StopAsync()`
- **Implementação Primária (`DxgiScreenCapture`) e Fallback (`GdiScreenCapture`):**
  - Tenta inicializar captura rápida do monitor selecionado e redimensionar para `1280×720` (ou resolução solicitada). Caso o adaptador de vídeo retorne falha de duplicação (ex.: sessão sem acesso DXGI ou transição de tela segura), o `CompositeScreenCaptureFactory` faz fallback transparente para `GdiScreenCapture` com reutilização de buffers via `ArrayPool<byte>`.
- **Disciplina de Ociosidade de CPU:**
  - O loop de captura e codificação **só existe enquanto a sessão estiver nos estados `Negotiating`, `Connected` ou `Recovering`**.
  - Nos estados `Disconnected`, `Authenticating`, `Authorized`, `Revoked`, `Expired` ou `Failed`, nenhum timer de captura ou codificador de vídeo é executado. O consumo de CPU do Agente em repouso limita-se à manutenção passiva do Kestrel e dos timers de limpeza de sessão.

---

## 6. Métricas de Desempenho e Aferição Experimental de Latência

### 6.1. Separação Estrita de Métricas por Estágio
O sistema **não** utiliza $\frac{1}{2}\text{RTT}$ como medida real de latência unidirecional nem soma estimativas heterogêneas de rede como se representassem a latência ponta a ponta exata. Cada estágio é medido e registrado em campo próprio:

| Estágio | Campo no Registro (`metrics.jsonl`) | Método de Medição |
| :--- | :--- | :--- |
| **1. Captura** | `captureDurationMs` | Tempo cronometrado no Agente (`Stopwatch.GetElapsedTime`) entre o início da requisição do quadro ao sistema operacional e a entrega do buffer `1280×720` pronto para o encoder. |
| **2. Codificação** | `encodeDurationMs` | Tempo cronometrado no Agente para converter e codificar o quadro em pacotes de vídeo WebRTC (VP8). |
| **3. Transporte** | `rttMs`, `jitterMs`, `packetsLost`, `bitrateKbps` | Extraído de `RTCPeerConnection.getStats()` (`candidate-pair.currentRoundTripTime`, `inbound-rtp.jitter`, `inbound-rtp.packetsLost`, delta de `bytesReceived`). |
| **4. Decodificação** | `framesDecoded`, `avgDecodeTimeMs` | Extraído de `inbound-rtp` no navegador (`totalDecodeTime / framesDecoded` na janela de 1 segundo). |
| **5. Renderização** | `renderedFps`, `framesDropped` | Quadros efetivamente apresentados por segundo no elemento `<video>`, utilizando `inbound-rtp.framesPerSecond` e `video.requestVideoFrameCallback` quando disponível no Chromium. |
| **6. Recursos do Agente** | `agentCpuPercent`, `agentMemoryMb`, `encodedFps` | Uso percentual de CPU do processo do Agente (`Process.TotalProcessorTime` delta dividido pelo tempo decorrido e `Environment.ProcessorCount`) e memória física (`WorkingSet64`). |
| **7. Ponta a Ponta (Experimental)** | `visualStampReference` | Aferido externamente por método experimental com marcador visual de alta precisão (Seção 6.2). |

> **Nota de escopo:** Nenhuma métrica do M1 é rotulada como "latência de entrada/interação". A latência de entrada (evento de mouse/teclado no Chromebook até resposta visual na tela) será medida separadamente no **M2**.

### 6.2. Ferramenta de Marcador Visual para Medição Experimental Ponta a Ponta
Para permitir validação empírica da latência ponta a ponta com câmera de alta velocidade (ex.: 120/240 FPS no smartphone filmando simultaneamente o monitor do Windows e a tela do Chromebook):
- O cliente web fornece uma janela/página dedicada (`/latency-stamp.html` ou painel embutido na UI) que renderiza na tela do Windows:
  1. Um **relógio monotônico em milissegundos** atualizado a cada `requestAnimationFrame` (`HH:mm:ss.fff`).
  2. Um **contador sequencial de quadros** e uma **barra visual de posição cíclica** (código de cores/blocos de 16,6 ms) para facilitar a leitura quadro a quadro na gravação de vídeo.
- A diferença entre o timestamp exibido no monitor físico do Windows e o timestamp visível simultaneamente no Chromebook na mesma fotografia/frame da câmera fornece a **latência real ponta a ponta** (`captura + codificação + rede + decodificação + apresentação`).

---

## 7. Recuperação de Falhas, Tolerância a Interrupções e Ciclo de Vida

### 7.1. Tratamento Diferenciado de Estados de Falha
- **`disconnected` (Interrupção Transitória $\rightarrow$ `Recovering`):**
  - Quando o WebRTC reporta `connectionState == disconnected` (comum em breves oscilações de Wi-Fi), o Agente **não** destrói a sessão imediatamente.
  - A sessão entra no estado `Recovering` e inicia um timer de tolerância configurável (`AgentOptions.DisconnectGracePeriodSeconds`, padrão: **8 segundos**).
  - Se a conexão ICE voltar para `connected` dentro da janela, a sessão retorna a `Connected` sem recriar o pipeline.
- **`failed` ou Expiração da Janela de Tolerância:**
  - Se o estado passar para `failed` ou a janela de tolerância de `disconnected` expirar enquanto o WebSocket da sessão continuar autenticado, o Agente permite uma **recuperação controlada** (recriação da `RTCPeerConnection` com nova oferta SDP dentro da mesma sessão `Authorized`/`Negotiating`).
  - Se o WebSocket também tiver caído e o cliente não reconectar dentro do timeout de sessão órfã (`AgentOptions.OrphanSessionTimeoutSeconds`, padrão: **15 segundos**), a sessão transiciona para `Failed` $\rightarrow$ `Disconnected` e libera todos os recursos.
- **Expiração ou Revogação da Sessão:**
  - Fecha imediatamente a `RTCPeerConnection` e o WebSocket, invalida o `sessionToken` na memória e interrompe a captura no mesmo instante.
- **Timeout do WebSocket (Heartbeat):**
  - O servidor executa ping/pong WebSocket a cada **5 segundos** (timeout de **15 segundos**), detectando clientes que desapareceram sem enviar frame TCP `FIN`/`Close`.
- **Prevenção de Sessões Concorrentes (Exclusão Mútua):**
  - O `SessionManager` utiliza um `SemaphoreSlim(1, 1)` e um contador monotônico `SessionGenerationId` para garantir que duas rotinas de reconexão ou mensagens simultâneas jamais criem duas instâncias concorrentes de captura ou `RTCPeerConnection`.
- **Encerramento Limpo do Processo:**
  - O host do Agente registra handlers para `SIGINT`/`SIGTERM` (`IHostApplicationLifetime.ApplicationStopping`) e implementa `IAsyncDisposable` em `SessionManager`, `SipsorceryVideoStreamSession` e `IScreenCaptureSource` para liberar descritores DXGI/GDI, encoders e buffers antes do término do processo.

---

## 8. Matriz de Investigação do Monitor Virtual (`virtual-display/README.md`)

Como entregável paralelo do M1 preparando a Etapa 3, `virtual-display/README.md` documentará uma análise comparativa aprofundada entre:
1. **Desenvolvimento de Driver Próprio baseado em UMDF2 Indirect Display Driver (`IDD`)**;
2. **Adaptação do `IddSampleDriver` oficial da Microsoft (`Windows-driver-samples`)**;
3. **Integração com soluções IDD existentes de código aberto (ex.: `Virtual-Display-Driver` / `Parsec VDD` / `amyuni usbmmidd`)**.

Cada alternativa será avaliada obrigatoriamente sob os **7 critérios**:
1. Compatibilidade com a versão do Windows 11 utilizada (`Windows 11 Pro 24H2/25H2 Build 26300`).
2. Necessidade de assinatura (WHQL / Attestation Signing / EV Certificate vs. Test Signing) e instalação privilegiada (Admin / `pnputil` / Device Console `nefcon`).
3. Capacidade de criar e remover um monitor virtual dinamicamente (plug/unplug sob demanda via IOCTL ou named pipe sem reiniciar o Windows).
4. Suporte a diferentes resoluções (ex.: `1280×720`, `1366×768`, `1920×1080`) e frequências (`30 Hz`, `60 Hz`).
5. Compatibilidade com a API de captura escolhida (`DXGI Desktop Duplication` e `Windows Graphics Capture`).
6. Manutenção, licença (MIT / GPL / MS-PL / proprietária) e possibilidade de redistribuição.
7. Recuperação após suspensão (Sleep/Hibernate), troca de usuário (Fast User Switching / tela de bloqueio / prompt UAC) e reinicialização do sistema.

---

## 9. Estratégia de Testes e Critérios de Aceitação do M1

### 9.1. Testes Automatizados (`tests/SecondMonitor.Agent.Tests/`)
- **Unidade e Integração em `xUnit`:**
  1. `SessionStateMachineTests`: valida todas as transições permitidas e rejeita transições inválidas (`Disconnected` $\rightarrow$ `Authenticating` $\rightarrow$ `Authorized` $\rightarrow$ `Negotiating` $\rightarrow$ `Connected` $\rightarrow$ `Recovering` $\rightarrow$ `Revoked`/`Expired`/`Failed`).
  2. `PairingAndRateLimiterTests`: valida expiração do PIN, invalidação imediata após uso único (one-time PIN), backoff progressivo por IP, lockout após 5 tentativas e invalidação global após 10 falhas/minuto.
  3. `PendingIceCandidateQueueTests`: valida que candidatos recebidos antes da `RemoteDescription` ficam retidos na fila e são drenados na ordem exata assim que a descrição remota é aplicada.
  4. `SignalingProtocolValidationTests`: garante que comandos sensíveis (`start_session`, `webrtc_answer`, `ice_candidate`, `session_end`) sem `sessionToken` válido são rejeitados, bem como origens não autorizadas e payloads acima de 64 KB.
  5. `IceServerConfigurationTests`: valida configuração de servidores STUN/TURN e geração de credenciais TURN temporárias HMAC-SHA1.
  6. `ScreenCaptureTests`: valida enumeração de monitores, captura real de quadro `1280×720` no Windows 11 e garantia de que nenhuma captura roda quando a sessão está em `Disconnected`/`Authorized`.
  7. `MetricsCollectorTests`: valida coleta separada dos estágios (captura, codificação, transporte, decodificação, renderização, CPU/RAM) e gravação do arquivo `.jsonl`.

### 9.2. Mapeamento Direto para os 7 Testes de Aceitação do M1 (Seção 8 do Escopo)
- **Teste 1 (Captura e reprodução):** Execução real do Agente Windows + abertura do cliente web reproduzindo alterações contínuas na tela via WebRTC.
- **Teste 2 (Desempenho):** Transmissão em `1280×720 @ 30 FPS` com gravação de métricas separadas em `logs/metrics-<sessionId>.jsonl` e suporte ao marcador visual experimental de latência.
- **Teste 3 (Rede local):** Fluxo completo de conexão LAN, transmissão, encerramento de sessão e início de nova sessão sem reiniciar o Agente.
- **Teste 4 (Redes diferentes):** Suporte completo a STUN/TURN (incluindo modo `iceTransportPolicy: "relay"` para comprovar caminho via TURN) e guia de exposição segura via túnel/overlay.
- **Teste 5 (Segurança):** Rejeição comprovada de conexões sem PIN/token válido, uso único do PIN, rate-limiting e interrupção imediata ao revogar a sessão.
- **Teste 6 (Estabilidade):** Suporte e script de monitoramento para sessão contínua de 30+ minutos registrando FPS, quedas, reconexões e uso de recursos em JSONL.
- **Teste 7 (Recuperação):** Simulação de queda de rede/WebRTC demonstrando transição por `Recovering` e reconexão limpa sem reiniciar o processo do Agente Windows.
