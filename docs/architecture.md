# Arquitetura do Sistema — Segundo Monitor Virtual via Navegador

## 1. Visão em Camadas e Componentes

```mermaid
flowchart LR
    subgraph Windows["Computador Windows 11 (Agente .NET)"]
        VDD["Módulo A: Monitor Virtual (IDD - M3/M4)"]
        CAP["Módulo B1: Captura de Tela (DXGI / GDI Fallback)"]
        ENC["Módulo B2: Codificador VP8 + Empacotador RTP (SIPSorcery)"]
        SIG["Módulo E1: Sinalização WebSocket + Kestrel Host"]
        SES["Módulo E2: SessionManager + PIN One-Time + RateLimiter"]
        MET["Módulo B3: Coletor de Métricas por Estágio (JSONL)"]
        INP["Módulo C: Canal de Controle Mouse/Teclado (M2)"]
    end

    subgraph Rede["Infraestrutura de Conexão (LAN / WAN)"]
        STUN["STUN / TURN (coturn / Relay)"]
        TUN["LAN Direta ou Túnel/Overlay (HTTPS/WSS)"]
    end

    subgraph Chromebook["Chromebook (Navegador Chromium)"]
        UI["Módulo D1: Interface Web + Pareamento PIN"]
        RTC["Módulo D2: Receptor WebRTC + PendingIceQueue"]
        HUD["Módulo D3: MetricsCollector (getStats) + Marcador Visual"]
    end

    VDD --> CAP
    CAP --> ENC
    SES --> SIG
    SES --> CAP
    SIG <-->|JSON / WS / WSS| TUN
    TUN <--> UI
    ENC <-->|DTLS-SRTP / ICE| STUN
    STUN <--> RTC
    ENC --> MET
    HUD -->|client_metrics| SIG
    UI -.->|Eventos HID - M2| INP
```

## 2. Responsabilidades dos Módulos no Agente Windows (`SecondMonitor.Agent`)

| Diretório / Módulo | Responsabilidade Principal | Fronteiras e Dependências |
| :--- | :--- | :--- |
| `Capture/` | Enumerar monitores físicos/virtuais e capturar quadros redimensionados (`1280×720`) usando `ArrayPool<byte>`. | Independente de WebRTC e WebSocket; só executa captura quando autorizado por `SessionManager.IsCaptureAllowed`. |
| `Session/` | Máquina de estados determinística (`SessionState`), geração de PIN de uso único com TTL, rate-limiter por IP e global, validação de `sessionToken` e persistência de métricas em `.jsonl`. | Não depende de implementação de rede ou captura. |
| `Networking/` | Host Kestrel HTTP/HTTPS, endpoint `/ws/signaling`, fila de candidatos ICE pré-SDP (`PendingIceCandidateQueue`), credenciais TURN efêmeras e sessão WebRTC (`SIPSorcery`) como Ofertante SDP. | Orquestra `SessionManager`, `IScreenCaptureSource` e `PerformanceMetricsCollector`. |
| `Input/` | Contratos para recepção autenticada de eventos de mouse e teclado e reset de teclas em desconexão (implementação completa no M2). | Isolado da captura de vídeo. |

## 3. Máquina de Estados da Sessão
1. **`Disconnected`**: Estado inicial/ocioso; nenhuma captura ou codificação ativa.
2. **`Authenticating`**: Handshake de PIN em processamento sob proteção do `AuthRateLimiter`.
3. **`Authorized`**: PIN validado e consumido; `sessionToken` emitido; aguardando `start_session`.
4. **`Negotiating`**: Agente criou `RTCPeerConnection`, adicionou trilha de vídeo e enviou `webrtc_offer`; candidatos ICE recebidos antes do `webrtc_answer` são retidos na `PendingIceCandidateQueue`.
5. **`Connected`**: `RemoteDescription` aplicada, fila ICE drenada e transporte DTLS-SRTP estabelecido (`RTCPeerConnectionState.connected`).
6. **`Recovering`**: Transporte entrou em `disconnected` transitório; janela de tolerância (`8s`) ativa aguardando recuperação antes de declarar falha.
7. **`Revoked` / `Expired` / `Failed`**: Estados terminais de transição imediata que invalidam credenciais, encerram conexões/captura e retornam a `Disconnected`.
