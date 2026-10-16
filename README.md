# Segundo Monitor Virtual via Navegador (Windows 11 $\rightarrow$ Chromebook)

Solução modular para transformar um Chromebook (ou qualquer dispositivo com navegador compatível com WebRTC) em um segundo monitor de um computador com Windows 11, sem exigir a instalação de aplicativos nativos ou extensões no Chromebook.

---

## Status Atual: Marco 1 (M1 — Transmissão Multiplataforma e Investigação IDD) Concluído

### Entregáveis Implementados no M1
1. **Estrutura Modular do Repositório:**
   - [docs/scope.md](docs/scope.md), [docs/architecture.md](docs/architecture.md), [docs/decisions.md](docs/decisions.md)
   - Especificação técnica: [2026-10-16-m1-video-streaming-design.md](docs/superpowers/specs/2026-10-16-m1-video-streaming-design.md)
   - Plano de implementação: [2026-10-16-m1-video-streaming.md](docs/superpowers/plans/2026-10-16-m1-video-streaming.md)
2. **Agente Windows (`windows-agent/SecondMonitor.Agent`):**
   - Captura de tela modular (`IScreenCaptureSource`, `DxgiScreenCapture` / `GdiScreenCapture`) com `ArrayPool<byte>`, enumeração real de monitores e renderização do cursor.
   - Disciplina estrita de ociosidade: nenhuma rotina de captura ou codificação é executada fora dos estados `Negotiating`, `Connected` ou `Recovering`.
   - Codificação de vídeo **VP8** e pilha WebRTC via `SIPSorcery` atuando sempre como **Ofertante SDP (Offerer)**.
   - Fila de candidatos ICE pré-SDP (`PendingIceCandidateQueue`) com capacidade limitada (64 candidatos) e drenagem FIFO após `SetRemoteDescription`.
3. **Segurança e Controle de Sessão (`Session/`):**
   - Pareamento explícito por **PIN de 6 dígitos de uso único (One-Time PIN)** com expiração de 5 minutos.
   - Rate-limiting em duas camadas: **por IP** (backoff exponencial $2^{n-2}\text{s}$ a partir da 3ª falha, lockout de 5 min na 5ª falha) e **global** (10 falhas em 1 minuto invalidam preventivamente o PIN ativo).
   - Emissão de `sessionToken` CSPRNG de 256 bits validado em tempo constante (`FixedTimeEquals`) em todos os comandos pós-autenticação, combinado com verificação de `Origin` e limite de payload WebSocket de 64 KB.
4. **Cliente Web para Chromebook (`web-client/`):**
   - Interface responsiva sem dependências de instalação, com máquina de estados determinística, fila ICE pré-SDP, HUD de métricas estagiadas em tempo real e modo tela cheia.
   - Ferramenta experimental [latency-stamp.html](web-client/public/latency-stamp.html) com relógio monotônico em milissegundos, contador de quadros e barra de fase cíclica para medição empírica de latência ponta a ponta via câmera de alta velocidade.
5. **Investigação Técnica do Monitor Virtual (`virtual-display/README.md`):**
   - Matriz comparativa completa avaliando Driver UMDF2 IDD próprio, `IddSampleDriver` (Microsoft) e soluções open-source (`Virtual-Display-Driver` / `Parsec VDD`) nos 7 critérios técnicos obrigatórios.

---

## Como Executar o Agente Windows e Conectar pelo Chromebook

### 1. Pré-requisitos no Windows 11
- **.NET 8.0 SDK** (instalado em `C:\Users\lucas\.dotnet` ou globalmente no PATH).

### 2. Iniciar o Agente Windows
Na raiz do repositório, execute:

```powershell
$env:DOTNET_ROOT="$env:USERPROFILE\.dotnet"
$env:PATH="$env:USERPROFILE\.dotnet;$env:PATH"
dotnet run --project windows-agent/SecondMonitor.Agent/SecondMonitor.Agent.csproj
```

Ao iniciar, o Agente exibirá no terminal:
- As URLs locais da rede (ex.: `http://192.168.1.X:5000`);
- O **PIN One-Time de 6 dígitos** (válido por 5 minutos e para um único pareamento).

### 3. Conectar na Mesma Rede Local (LAN — Teste 3)
1. No navegador do Chromebook, acesse o endereço LAN exibido pelo Agente (`http://<IP-DO-WINDOWS>:5000`).
2. Digite o **PIN de 6 dígitos** e clique em **Parear Dispositivo**.
3. Escolha o monitor do Windows, a resolução (`1280 × 720` padrão) e a taxa de quadros (`30 FPS` padrão) e clique em **Iniciar Transmissão**.
4. Para encerrar com segurança, clique em **Encerrar Sessão**.

### 4. Conectar Entre Redes Diferentes (WAN / STUN / TURN — Teste 4)
Configure `windows-agent/SecondMonitor.Agent/appsettings.json` (ou variáveis de ambiente `Agent__...`):
- **`IceServers`**: Adicione seu servidor TURN (`turn:seu-servidor:3478?transport=udp` / `turns:...`).
- **`TurnSharedSecret`**: Segredo compartilhado `coturn` (`use-auth-secret`) para geração automática de credenciais TURN temporárias HMAC-SHA1 com TTL de 1 hora.
- **`IceTransportPolicy`**: Use `"all"` para operação normal (STUN/direto com fallback TURN) ou `"relay"` para forçar 100% do tráfego de mídia via servidor TURN durante testes de validação entre redes restritas.
- **`TlsCertificatePath` / `AllowedOrigins`**: Configure o certificado TLS (`.pfx`) para servir sobre `https://` e `wss://`, ou exponha a porta via túnel seguro (Tailscale, Cloudflare Tunnel) mantendo a exigência obrigatória de PIN + `sessionToken`.

---

## Como Executar os Testes Automatizados (M1)

```powershell
# Suíte .NET (xUnit — Unidade + Integração Ponta a Ponta dos Testes T1 a T7)
$env:DOTNET_ROOT="$env:USERPROFILE\.dotnet"
$env:PATH="$env:USERPROFILE\.dotnet;$env:PATH"
dotnet test SecondMonitor.sln

# Suíte Cliente Web (Node.js Test Runner)
node --test web-client/tests/client-unit.test.mjs
```

---

## Métricas Estagiadas e Medição Experimental de Latência (Teste 2 e Teste 6)

Durante qualquer sessão ativa, o Agente grava amostras a cada segundo em `logs/metrics-<sessionId>.jsonl` separando rigorosamente cada estágio:
- `captureDurationMs`: Tempo gasto na captura e redimensionamento do quadro no Windows.
- `encodeDurationMs`: Tempo gasto pelo codificador VP8 (`SIPSorceryMedia.Encoders`).
- `rttMs`, `jitterMs`, `packetsLost`, `bitrateKbps`: Estatísticas de transporte WebRTC.
- `framesDecoded`, `avgDecodeTimeMs`: Estatísticas de decodificação no navegador do Chromebook.
- `renderedFps`, `framesDropped`: Taxa efetiva de quadros apresentados.
- `agentCpuPercent`, `agentMemoryMb`: Consumo de recursos do Agente Windows.

Para aferir experimentalmente a **latência ponta a ponta** sem depender de estimativas de rede ($\frac{1}{2}\text{RTT}$):
1. Abra `http://localhost:5000/latency-stamp.html` no monitor capturado do Windows.
2. Posicione o Chromebook ao lado do monitor do Windows exibindo a transmissão.
3. Grave ambos os monitores simultaneamente em câmera de alta velocidade (120/240 FPS) e subtraia o timestamp visível no Chromebook do timestamp visível no monitor de origem.
