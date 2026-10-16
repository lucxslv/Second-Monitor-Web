# Especificação Técnica — Marco 5 (M5: Conectividade Entre Redes, Otimização e Robustez)
## Documento de Design e Arquitetura Detalhada — Versão 1.0

### 1. Visão Geral e Contexto

O objetivo do Marco 5 (M5) é elevar a solução de Segundo Monitor Virtual para produção com alta resiliência e desempenho adaptativo sob condições adversas de rede, cumprindo os requisitos de **Conectividade**, **Qualidade e Latência** e **Robustez** definidos no Documento de Escopo v1.0.

Nas etapas anteriores (M1 a M4), estabelecemos:
- Transmissão WebRTC em tempo real com captura de tela Windows e cliente web no Chromebook (M1);
- Canal de interação remota de mouse e teclado de baixa latência com prevenção contra teclas presas (M2);
- Driver e adaptadores de monitor virtual estendido IDD efêmeros com fallback transparente e arrasto real de janelas do Windows (M3 e M4).

No Marco 5, o sistema recebe mecanismos de defesa ativa contra instabilidade de rede:
1. **Controle Adaptativo de Qualidade (AIMD):** Ajuste dinâmico de taxa de bits (1.0 a 10.0 Mbps) e framerate (20 a 60 FPS) em degraus discretos, baseado em métricas de RTT e perda de pacotes reportadas pelo cliente;
2. **Reconexão Resiliente e ICE Restart em Duas Fases:** Recuperação de interrupções de conexão em até 8 segundos (fase 1: direto/STUN; fase 2: escalada para TURN relay) sem perder a autenticação da sessão nem desalocar o monitor virtual estendido;
3. **Travessia de Redes Heterogêneas (STUN/TURN):** Suporte nativo e configurável a servidores STUN/TURN com credenciais protegidas e geração de credenciais efêmeras;
4. **Harness de Estresse e Estabilidade Prolongada (30+ minutos):** Suíte de testes automatizados com simulação de jitter, degradação de canal, perda transitória de pacotes e monitoramento contínuo de memória (leak prevention).

---

### 2. Arquitetura e Novos Componentes

```
+----------------------------------------------------------------------------------------------------+
|                                         WINDOWS AGENT (C# .NET 8)                                 |
|                                                                                                    |
|  +--------------------+     +--------------------------------+     +----------------------------+  |
|  | AgentOptions       |---->| TurnCredentialsProvider        |---->| SignalingWebSocketHandler  |  |
|  | - StunServers      |     | - Static & HMAC Ephemeral Auth |     | - webrtc_offer (iceRestart)|  |
|  | - TurnConfig       |     +--------------------------------+     | - ice_restart offer/answer |  |
|  +--------------------+                                            +--------------+-------------+  |
|                                                                                   |                |
|  +-------------------------------------+    telemetria     +----------------------+-------------+  |
|  | ClientMetricsReport                 |------------------>| AdaptiveQualityController          |  |
|  | - RttMs, JitterMs, PacketsLost      |                   | - Janela de avaliação (2s)         |  |
|  | - FramesDecoded, RenderedFps        |                   | - AIMD: 5 perfis discretos         |  |
|  +-------------------------------------+                   | - Step down: perda > 3% ou RTT>180 |  |
|                                                            | - Step up: 0% perda & RTT<60 (6s)  |  |
|                                                            +--------------+---------------------+  |
|                                                                           |                        |
|                                                            +--------------v---------------------+  |
|                                                            | IScreenStreamPublisher (WebRTC)    |  |
|                                                            | - SetTargetQuality(bitrate, fps)   |  |
|                                                            +------------------------------------+  |
|                                                                                                    |
|  +-------------------------------------+                   +------------------------------------+  |
|  | IceRestartCoordinator               |                   | SessionManager                     |  |
|  | - Phase 1 (0-4s): ICE restart direto|<------------------| - Recovering (8s Grace Period)     |  |
|  | - Phase 2 (4-8s): Force TURN relay  |                   | - Preserva Virtual Display Slot    |  |
|  | - 8s timeout: Expire & teardown     |                   | - Preserva RemoteInputChannel      |  |
|  +-------------------------------------+                   +------------------------------------+  |
+----------------------------------------------------------------------------------------------------+
```

---

### 3. Especificação Detalhada dos Componentes

#### 3.1. Controle Adaptativo de Qualidade (`AdaptiveQualityController`)

##### 3.1.1. Perfis Discretos de Qualidade
Para evitar oscilações abruptas e artefatos de compressão, o controlador opera em 5 perfis discretos pré-estabelecidos:

| Perfil | Nível | Resolução Transmitida | Framerate Alvo | Bitrate Máximo | Cenário Típico |
|---|---|---|---|---|---|
| **P4** | Ultra / LAN | Resolução Nativa (ex: 1080p) | 60 FPS | 10.000 kbps (10 Mbps) | Ethernet / Wi-Fi 6 local impecável |
| **P3** | Alto | Resolução Nativa (ex: 1080p) | 30 FPS | 6.000 kbps (6 Mbps) | Wi-Fi 5 GHz estável |
| **P2** (Padrão) | Equilibrado | 1280 × 720 | 30 FPS | 3.500 kbps (3.5 Mbps) | Wi-Fi 2.4 GHz / Internet banda larga |
| **P1** | Instável | 1280 × 720 | 25 FPS | 2.000 kbps (2 Mbps) | Rede com oscilação moderada ou RTT elevado |
| **P0** | Restrito | 1280 × 720 ou 960 × 540 | 20 FPS | 1.000 kbps (1 Mbps) | 4G/5G oscilante ou conexão celular |

##### 3.1.2. Algoritmo de Decisão (AIMD Discreto)
- **Janela de Avaliação:** 2.000 ms.
- **Métricas avaliadas:**
  - $\Delta \text{PacketsLost} = \text{PacketsLost}_{t} - \text{PacketsLost}_{t-1}$;
  - $\text{LossRatio} = \frac{\Delta \text{PacketsLost}}{\Delta \text{PacketsReceived} + \Delta \text{PacketsLost}}$;
  - $\text{RttMs}$ médio no intervalo;
  - $\text{JitterMs}$ médio no intervalo.
- **Gatilho de Degradação (Multiplicative Decrease):**
  - Se $\text{LossRatio} > 0.03$ (3% de perda) **OU** $\text{RttMs} > 180 \text{ ms}$ **OU** $\text{JitterMs} > 50 \text{ ms}$:
    - Decrementa imediatamente 1 nível de perfil ($\text{Perfil} = \max(0, \text{Perfil} - 1)$);
    - Zera o contador de estabilidade contínua;
    - Notifica `IScreenStreamPublisher` para ajustar bitrate e framerate em tempo real.
- **Gatilho de Promoção (Additive Increase):**
  - Se $\text{LossRatio} == 0.0$ **E** $\text{RttMs} < 60 \text{ ms}$ **E** $\text{JitterMs} < 20 \text{ ms}$ por 3 janelas consecutivas (6 segundos):
    - Incrementa 1 nível de perfil ($\text{Perfil} = \min(\text{MaxConfiguredProfile}, \text{Perfil} + 1)$);
    - Zera o contador de estabilidade para aguardar novo ciclo de confirmação.

---

#### 3.2. Reconexão Resiliente e ICE Restart em Duas Fases (`IceRestartCoordinator`)

##### 3.2.1. O Ciclo de Recuperação (`Recovering`)
Quando o estado da conexão WebRTC transiciona para `disconnected` ou a conexão de sinalização WebSocket sobrevive mas os pacotes de mídia cessam:
1. `SessionManager` transiciona para `SessionState.Recovering`, iniciando o temporizador de grace period de 8 segundos;
2. O slot do monitor virtual IDD (`VirtualDisplayLifecycleManager`) e o despachante de entrada remota (`RemoteInputChannel`) permanecem totalmente alocados e ativos;
3. O `IceRestartCoordinator` assume o controle da renegociação.

##### 3.2.2. Execução em Duas Fases
- **Fase 1 (0.0s a 4.0s — Tentativa Direta / STUN com ICE Restart):**
  - O agente envia uma mensagem de sinalização `webrtc_offer` contendo:
    ```json
    {
      "type": "webrtc_offer",
      "sessionToken": "<token>",
      "sdp": "<SDP com a=ice-options:trickle ice-restart>",
      "iceRestart": true,
      "forceRelay": false
    }
    ```
  - O cliente web detecta `iceRestart: true`, atualiza sua descrição remota no `RTCPeerConnection` existente e gera uma resposta `webrtc_answer` com novas credenciais ufrag/pwd.
  - Novos candidatos ICE (host/srflx) são coletados e trocados. Se o par restabelecer conectividade antes de 4s, a sessão retorna para `Connected` e o processo se encerra com sucesso.

- **Fase 2 (4.0s a 8.0s — Escalada para TURN Relay):**
  - Se aos 4.0s a conexão ainda não foi reestabelecida e há configuração de servidor TURN disponível:
  - O agente emite nova oferta SDP com `iceRestart: true` e `forceRelay: true`:
    ```json
    {
      "type": "webrtc_offer",
      "sessionToken": "<token>",
      "sdp": "<SDP de reinício>",
      "iceRestart": true,
      "forceRelay": true
    }
    ```
  - O cliente web força `iceTransportPolicy: "relay"`, garantindo que todo tráfego atravesse o servidor TURN via portas padrão (3478 UDP / 5349 TLS / 443 TCP), contornando firewalls e NATs simétricos.

- **Finalização / Expiração (8.0s):**
  - Se decorridos os 8 segundos o estado continuar em `Recovering`:
  - `SessionManager` transiciona para `SessionState.Failed` ou `SessionState.Disconnected`;
  - `VirtualDisplayLifecycleManager` é acionado imediatamente, efetuando o unplug seguro do monitor virtual sem deixar recursos órfãos no Windows;
  - `RemoteInputChannel` dispara `release_all` preventivo no Win32.

---

#### 3.3. Configuração e Segurança de STUN / TURN (`TurnCredentialsProvider`)

##### 3.3.1. Modelo de Configuração (`AgentOptions.cs`)
```csharp
public sealed class AgentOptions
{
    // ... opções existentes ...

    public string[] StunServers { get; set; } = new[]
    {
        "stun:stun.l.google.com:19302",
        "stun:stun.cloudflare.com:3478"
    };

    public string? TurnServerUrl { get; set; } = null; // ex: "turn:turn.segundomonitor.local:3478?transport=udp"
    public string? TurnUsername { get; set; } = null;
    public string? TurnCredential { get; set; } = null;
    public string? TurnSharedSecret { get; set; } = null; // Para HMAC-SHA1 RFC 5766 REST API
    public int TurnCredentialTtlSeconds { get; set; } = 86400; // 24h
}
```

##### 3.3.2. Geração Segura de Credenciais Efêmeras
Quando `TurnSharedSecret` está presente, o `TurnCredentialsProvider` calcula credenciais efêmeras baseadas no tempo Unix (RFC 5766 REST API):
- $\text{Username} = (\text{UnixTimestamp} + \text{TTL}) + ":" + \text{SessionTokenPrefix}$;
- $\text{Password} = \text{Base64}(\text{HMAC-SHA1}(\text{TurnSharedSecret}, \text{Username}))$;
Isso garante que credenciais estáticas de longa duração nunca sejam expostas ao cliente web, prevenindo abuso de relay TURN não autorizado.

---

#### 3.4. Suíte de Estresse e Estabilidade Contínua (`LongevityStressTests`)

##### 3.4.1. Requisitos do Teste de 30 Minutos (Escopo v1.0)
- **Duração:** 30 minutos contínuos (com modo de execução acelerada/simulada para validação em CI e modo de tempo real para testes de estresse em hardware);
- **Carga de Trabalho:**
  - Streaming de vídeo a 30 FPS constantes;
  - Tráfego de entrada remota (simulação de mouse circular e digitação periódica a cada 500 ms);
  - Injeção periódica de falha: a cada 5 minutos, induz-se uma desconexão transitória de 3 segundos simulando oscilação Wi-Fi;
- **Critérios de Aprovação:**
  - 100% de recuperação nas falhas induzidas via ICE Restart (0 falhas permanentes de sessão);
  - Zero teclas/botões de mouse presos após reconexão;
  - $\Delta \text{RAM} < 50 \text{ MB}$ entre o minuto 1 e o minuto 30 (verificado com `GC.GetTotalMemory(true)` e `Process.WorkingSet64`);
  - Zero exceções não tratadas nos canais de sinalização e entrada remota.

---

### 4. Protocolo de Sinalização — Extensões do M5

#### 4.1. Mensagens de Telemetria do Cliente (`client_metrics`)
O cliente web envia periodicamente (a cada 1000 ms) via WebSocket ou DataChannel:
```json
{
  "type": "client_metrics",
  "sessionToken": "d748f2a1...",
  "metrics": {
    "rttMs": 42.5,
    "jitterMs": 6.2,
    "packetsLost": 0,
    "packetsReceived": 1820,
    "framesDecoded": 1795,
    "framesDropped": 2,
    "renderedFps": 29.8,
    "avgDecodeTimeMs": 3.1
  }
}
```

#### 4.2. Notificação de Troca de Perfil de Qualidade (`quality_changed`)
O agente Windows notifica o cliente web e emite log quando altera o perfil de qualidade:
```json
{
  "type": "quality_changed",
  "profile": 3,
  "profileName": "High",
  "targetBitrateKbps": 6000,
  "targetFps": 30,
  "reason": "Stable network metrics (0% loss, RTT 42ms for 6s)"
}
```

#### 4.3. Oferta de ICE Restart (`webrtc_offer` com flag `iceRestart`)
```json
{
  "type": "webrtc_offer",
  "sessionToken": "d748f2a1...",
  "sdp": "v=0\r\no=- 123456789 2 IN IP4 127.0.0.1...",
  "iceRestart": true,
  "forceRelay": false,
  "activeDisplayIndex": 1,
  "virtualDisplayActive": true,
  "inputEnabled": true
}
```

---

### 5. Plano de Testes e Validação TDD

1. **Testes Unitários:**
   - `AdaptiveQualityControllerTests.cs`:
     - Testar decaimento imediato para Perfil 0 sob tempestade de perda de pacotes (>3%);
     - Testar promoção progressiva de P2 $\rightarrow$ P3 $\rightarrow$ P4 após confirmações de estabilidade (3 janelas);
     - Testar histerese e prevenção contra oscilação rápida (ping-pong);
     - Testar limites mínimos (P0) e máximos configurados.
   - `TurnCredentialsProviderTests.cs`:
     - Testar geração de HMAC-SHA1 efêmero com TTL e validação contra vetor conhecido;
     - Testar sanitização de URLs e opções quando TURN não está configurado.
   - `IceRestartCoordinatorTests.cs`:
     - Testar transição para Fase 1 nos primeiros 4 segundos;
     - Testar escalada para Fase 2 (forceRelay) se não restaurado após 4 segundos;
     - Testar expiração e limpeza segura se não restaurado após 8 segundos;
     - Testar cancelamento de timers e retorno a `Connected` quando restabelecido.
2. **Testes de Integração e Longevidade:**
   - `LongevityStressTests.cs`:
     - Teste de longevidade com 30+ minutos de ciclo sintético com monitoramento de memória e injeção periódica de falha;
     - Verificação de estabilidade do monitor virtual durante reconexões repetidas.
3. **Testes do Cliente Web:**
   - `web-client/tests/client-unit.test.mjs`:
     - Testar tratamento de `iceRestart: true` no cliente web;
     - Testar aplicação de `iceTransportPolicy: "relay"` quando `forceRelay: true` for recebido;
     - Testar emissão periódica de `client_metrics` agregadas da WebRTC Stats API.

---

### 6. Considerações de Compatibilidade e Segurança

1. **Firewalls Corporativos e NAT Simétrico:** Com a adição de suporte a servidores TURN e escalada automática no segundo estágio de recuperação, o sistema ganha a capacidade de operar em redes restritivas onde portas UDP aleatórias são bloqueadas, usando portas padrão 3478 ou 5349/443;
2. **Segurança de Credenciais:** O segredo compartilhado (`TurnSharedSecret`) permanece exclusivamente na máquina do Windows Agent e nunca trafega na rede;
3. **Prevenção contra Vazamento de Memória:** O pipeline de vídeo e os buffers de captura de tela utilizam pools de memória reutilizáveis e descarte determinístico de `IDisposable`.
