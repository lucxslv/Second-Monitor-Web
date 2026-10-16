# Registro de Decisões Arquiteturais (ADRs)

## ADR-001: Stack do Agente Windows em C# / .NET 8 com `SIPSorcery`
- **Contexto:** O Agente Windows precisa integrar-se com APIs nativas de captura do Windows 11, servir a aplicação web localmente, gerenciar WebSockets/TLS e operar uma pilha WebRTC completa com suporte a STUN/TURN e DataChannels.
- **Decisão:** Utilizar **C# / .NET 8 (`net8.0-windows`)** com `ASP.NET Core Kestrel` embutido e a biblioteca `SIPSorcery` + `SIPSorceryMedia.Encoders`.
- **Consequências:**
  - Build único e reprodutível via `dotnet build` / `dotnet test`.
  - Suporte nativo a ICE, STUN, TURN (`all` e `relay`), DTLS-SRTP e `RTCDataChannel` (preparando o M2).
  - Requer uso disciplinado de `ArrayPool<byte>` no pipeline de captura para evitar pressão no Garbage Collector em `1280×720 @ 30 FPS`.

## ADR-002: Agente Windows como Ofertante SDP (Offerer) e Fila de Candidatos ICE Pré-SDP
- **Contexto:** Na negociação WebRTC, candidatos Trickle ICE podem chegar pela rede antes que a oferta ou resposta SDP tenha sido aplicada no outro par, causando falhas intermitentes de conexão.
- **Decisão:**
  1. Fixar o **Agente Windows como Ofertante SDP (Offerer)** após o comando autenticado `start_session`, cabendo ao Chromebook responder com `webrtc_answer`.
  2. Implementar `PendingIceCandidateQueue` (capacidade de 64 candidatos) tanto no Agente quanto no Cliente Web, enfileirando candidatos recebidos antes de `RemoteDescription` estar definida e drenando-os em ordem FIFO imediatamente após `SetRemoteDescription`.

## ADR-003: Segurança em Camadas para o Pareamento por PIN
- **Contexto:** Um PIN de 6 dígitos possui apenas $10^6$ combinações e seria vulnerável se reutilizável indefinidamente ou exposto a tentativas automatizadas.
- **Decisão:**
  - PIN com expiração curta (`5 minutos`) e **uso único** (invalidado no instante em que um pareamento é concluído).
  - Rate-limiting duplo: **por IP** (backoff exponencial $2^{n-2}\text{s}$ a partir da 3ª falha e lockout de 5 minutos na 5ª falha) e **global** (10 falhas em 1 minuto invalidam preventivamente o PIN ativo).
  - Emissão de `sessionToken` CSPRNG de 256 bits validado em tempo constante (`FixedTimeEquals`) em **todos** os comandos pós-autenticação, combinado com verificação de `Origin` e limite de payload de `64 KB`.

## ADR-004: Medição de Latência Estagiada e Método Experimental Visual
- **Contexto:** $\frac{1}{2}\text{RTT}$ não representa a latência unidirecional real da mídia, e `getStats()` isoladamente não mede o tempo total desde a captura física até o fóton na tela do Chromebook.
- **Decisão:**
  - Registrar separadamente em `logs/metrics-<sessionId>.jsonl`: tempo de captura (`captureDurationMs`), tempo de codificação (`encodeDurationMs`), transporte (`rttMs`, `jitterMs`, `packetsLost`, `bitrateKbps`), decodificação (`avgDecodeTimeMs`) e renderização (`renderedFps`, `framesDropped`).
  - Incluir a ferramenta `/latency-stamp.html` com relógio monotônico em milissegundos, contador de quadros e barra de fase cíclica para aferição experimental da latência ponta a ponta via gravação em câmera de alta velocidade.

## ADR-005: Tratamento Diferenciado entre `disconnected` e `failed`
- **Contexto:** Oscilações breves de Wi-Fi levam o ICE ao estado `disconnected` temporariamente antes de recuperar a conexão.
- **Decisão:** Transicionar `disconnected` para o estado intermediário `Recovering` com janela de tolerância de `8 segundos`, retornando a `Connected` se o transporte se restabelecer, e acionar reconstrução/encerramento apenas em `failed` ou após expiração da janela, protegido por trava de exclusão mútua (`SemaphoreSlim` + `GenerationId`).
