# Segundo Monitor Virtual via Navegador (Windows 11 $\rightarrow$ Chromebook)

Solução modular para transformar um Chromebook (ou qualquer dispositivo com navegador compatível com WebRTC) em um segundo monitor de um computador com Windows 11, sem exigir a instalação de aplicativos nativos ou extensões no Chromebook.

---

## Status Atual: Marcos 1, 2, 3, 4 e 5 (M1 + M2 + M3 + M4 + M5) Concluídos

### Entregáveis Implementados no M1 (Transmissão Multiplataforma e Investigação IDD)
1. **Estrutura Modular do Repositório:**
   - [docs/scope.md](docs/scope.md), [docs/architecture.md](docs/architecture.md), [docs/decisions.md](docs/decisions.md)
   - Especificações técnicas:
     - [2026-10-16-m1-video-streaming-design.md](docs/superpowers/specs/2026-10-16-m1-video-streaming-design.md)
     - [2026-10-16-m2-remote-interaction-design.md](docs/superpowers/specs/2026-10-16-m2-remote-interaction-design.md)
     - [2026-10-16-m3-m4-virtual-display-design.md](docs/superpowers/specs/2026-10-16-m3-m4-virtual-display-design.md)
     - [2026-10-16-m5-network-optimization-design.md](docs/superpowers/specs/2026-10-16-m5-network-optimization-design.md)
   - Planos de implementação:
     - [2026-10-16-m1-video-streaming.md](docs/superpowers/plans/2026-10-16-m1-video-streaming.md)
     - [2026-10-16-m2-remote-interaction.md](docs/superpowers/plans/2026-10-16-m2-remote-interaction.md)
     - [2026-10-16-m3-m4-virtual-display.md](docs/superpowers/plans/2026-10-16-m3-m4-virtual-display.md)
     - [2026-10-16-m5-network-optimization.md](docs/superpowers/plans/2026-10-16-m5-network-optimization.md)
2. **Agente Windows (`windows-agent/SecondMonitor.Agent`):**
   - Captura de tela modular (`IScreenCaptureSource`, `DxgiScreenCapture` / `GdiScreenCapture`) com `ArrayPool<byte>`, enumeração real de monitores e renderização do cursor.
   - Disciplina estrita de ociosidade: nenhuma rotina de captura ou codificação é executada fora dos estados `Negotiating`, `Connected` ou `Recovering`.
   - Codificação de vídeo **VP8** e pilha WebRTC via `SIPSorcery` atuando sempre como **Ofertante SDP (Offerer)**.
   - Fila de candidatos ICE pré-SDP (`PendingIceCandidateQueue`) com capacidade limitada (64 candidatos) e drenagem FIFO após `SetRemoteDescription`.
3. **Segurança e Controle de Sessão (`Session/`):**
   - Pareamento explícito por **PIN de 6 dígitos de uso único (One-Time PIN)** com expiração de 5 minutos.
   - Rate-limiting em duas camadas: **por IP** (backoff exponencial $2^{n-2}\text{s}$ a partir da 3ª falha, lockout de 5 min na 5ª falha) e **global** (10 falhas em 1 minuto invalidam preventivamente o PIN ativo).
   - Emissão de `sessionToken` CSPRNG de 256 bits validado em tempo constante (`FixedTimeEquals`) em todos os comandos pós-autenticação, combinado com verificação de `Origin` e limite de payload WebSocket de 64 KB.
4. **Investigação Técnica do Monitor Virtual (`virtual-display/README.md`):**
   - Matriz comparativa completa avaliando Driver UMDF2 IDD próprio, `IddSampleDriver` (Microsoft) e soluções open-source (`Virtual-Display-Driver` / `Parsec VDD`) nos 7 critérios técnicos obrigatórios.

### Entregáveis Implementados no M2 (Interação Remota — Mouse e Teclado)
1. **Canal de Controle Híbrido (`RTCDataChannel` `"control"` + Fallback WebSocket):**
   - Criação automática do `RTCDataChannel` (`"control"`) pelo Ofertante SDP (`SipsorceryVideoStreamSession`) com fallback transparente para o WebSocket autenticado (`/ws/signaling`).
2. **Mapeamento Multi-Monitor e Virtual Desktop (`DisplayCoordinateMapper` & `input-coordinates.js`):**
   - Cálculo de coordenadas normalizadas no navegador descontando faixas de *letterbox/pillarbox* (`object-fit: contain`).
   - Confinamento estrito (*clamp*) ao retângulo do monitor selecionado (`DisplayInfo`) no Windows e conversão para o espaço `0..65535` do *Virtual Desktop* (`MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK`), incluindo topologias com coordenadas negativas.
3. **Injeção Nativa e Proteção Anti-Stuck Keys (`Win32LowLevelInputSender` & `PressedInputStateTracker`):**
   - Injeção de movimento, cliques (`left`, `right`, `middle`), rolagem (`wheel`) e teclado (`KeyboardKeyMapper` W3C `KeyboardEvent.code` $\rightarrow$ Win32 `VK_*`) via `user32.dll!SendInput`.
   - Liberação automática e atômica de todas as teclas/botões retidos em qualquer desconexão (`Recovering`, `Disconnected`, `Revoked`, `Expired`, `Failed`), perda de foco da janela no Chromebook (`blur`/`visibilitychange`), alternância para modo Somente Visualização ou inatividade superior a 10 segundos (*watchdog*).
4. **Permissões, Rate-Limiting e Filtro de Atalhos (`InputCommandChannel`):**
   - Alternância em tempo real entre **Controle Ativo** e **Somente Visualização** via tecla `[I]` no console do Agente Windows ou botão na barra superior do Chromebook.
   - Rate-limiting de `250 comandos/segundo` que bloqueia excessos de `mouse_move`/`key_down`, mas **jamais** descarta eventos de liberação (`mouse_up`, `key_up`, `release_all`).
   - Bloqueio de combinações críticas (`Win+L`, `Ctrl+Alt+Delete`).

### Entregáveis Implementados nos M3 e M4 (Monitor Virtual IDD e Integração da Tela Virtual)
1. **Multi-Backend IDD Driver Adapters (`IVirtualDisplayDriverAdapter`):**
   - `ParsecVddDriverAdapter`: Integração via IOCTL nativo (`DeviceIoControl`) com driver assinado UMDF2 IDD (`SetupDiGetClassDevsW` em GUID `{00b41627-04c4-429e-a26e-0265cf50c8fa}`).
   - `CustomIddPipeDriverAdapter`: Controle IPC via Named Pipe (`\\.\pipe\SecondMonitorIddControl`) para o driver de referência próprio.
   - `CompositeVirtualDisplayAdapter`: Sondagem automática e seleção dinâmica do primeiro driver disponível com fallback seguro.
2. **Configuração de Topologia Estendida Win32 (`Win32DisplayTopologyConfigurator`):**
   - Posicionamento da tela virtual estendida à Direita (`BoundsX = Primary.X + Primary.Width`) ou à Esquerda (`BoundsX = Primary.X - Width`) do monitor primário.
   - Ajuste de resolução (`1280×720`, `1366×768`, `1600×900`, `1920×1080`) e taxa de atualização (`30` ou `60` Hz) via Win32 `ChangeDisplaySettingsExW`.
3. **Ciclo de Vida Efêmero Anti-Órfão (`VirtualDisplayLifecycleManager`):**
   - Monitor virtual existe **exclusivamente** durante sessões ativas (`Negotiating`, `Connected` e na janela de recuperação de 8s de `Recovering`).
   - Remoção imediata e atômica (`UnplugMonitorAsync`) em qualquer saída de sessão (`Disconnected`, `Revoked`, `Expired`, `Failed`) ou encerramento do Agente (`DisposeAsync`).
   - Prevenção de vazamento de slots em re-negociações consecutivas (`start_session` repetido).
   - Fallback transparente para o monitor físico primário caso nenhum driver IDD esteja instalado, sem interromper a transmissão.
4. **Integração Ponta a Ponta de Captura e Entrada (M4):**
   - Redirecionamento automático da captura de vídeo (`IScreenCaptureSource`) e do canal de controle remoto (`InputCommandChannel`) para o índice do monitor virtual estendido recém-criado.
   - Seletor de Monitor Virtual Estendido e de Posição (`À Direita` / `À Esquerda`) na interface web do Chromebook.
   - Comando de console interativo `[V]` para diagnóstico e liberação manual do monitor virtual.
   - Driver C++ de referência UMDF2 `IddCx` em `virtual-display/driver/` e script de diagnóstico/instalação em `virtual-display/scripts/install-virtual-display.ps1`.

### Entregáveis Implementados no M5 (Conectividade Entre Redes, Otimização e Robustez)
1. **Controle Adaptativo de Qualidade (`AdaptiveQualityController` — AIMD Discreto):**
   - 5 perfis discretos de qualidade (Ultra 10 Mbps/60 FPS, Alto 6 Mbps/30 FPS, Equilibrado 3.5 Mbps/30 FPS, Instável 2 Mbps/25 FPS, Restrito 1 Mbps/20 FPS).
   - Degradação imediata (*Multiplicative Step Down*) em perdas de pacotes > 3%, RTT > 180 ms ou Jitter > 50 ms.
   - Promoção progressiva (*Additive Step Up*) com histerese (mínimo de 3 janelas limpas consecutivas / 6 segundos) prevenindo oscilação rápida (*ping-pong*).
2. **Reconexão Resiliente e ICE Restart em Duas Fases (`IceRestartCoordinator`):**
   - Recuperação automática em quedas transitórias no *grace period* de 8s de `Recovering`.
   - **Fase 1 (0 a 4s):** Renegociação *in-place* com `iceRestart: true` mantendo o canal direto/STUN.
   - **Fase 2 (4 a 8s):** Escalada automática para TURN relay (`forceRelay: true`) para contornar bloqueios de NAT/firewalls simétricos.
   - Preservação estrita do slot do monitor virtual IDD e do canal de controle durante todo o processo.
3. **Provedor de Credenciais STUN/TURN (`TurnCredentialsProvider`):**
   - Suporte a servidores STUN públicos e credenciais TURN estáticas ou efêmeras geradas via HMAC-SHA1 (RFC 5766 REST API), sanitizadas e protegidas contra vazamento de segredos mestres.
4. **Suíte de Estresse Prolongado de 30 Minutos (`LongevityStressTests`):**
   - Validação de estabilidade contínua de 30 minutos virtuais com 100% de taxa de recuperação em quedas transitórias injetadas a cada 5 minutos, zero teclas presas e garantia de ausência de vazamento de memória ($\Delta \text{RAM} < 50 \text{ MB}$).

---

## Como Executar o Agente Windows e Conectar pelo Chromebook

### 1. Pré-requisitos no Windows 11
- **.NET 8.0 SDK** (instalado em `C:\Users\lucas\.dotnet` ou globalmente no PATH).
- *(Opcional)* Driver Parsec VDD instalado caso deseje tela estendida real adicional. Se não estiver instalado, o Agente transmitirá o monitor principal selecionado via fallback seguro.

### 2. Iniciar o Agente Windows
Na raiz do repositório, execute:

```powershell
$env:DOTNET_ROOT="$env:USERPROFILE\.dotnet"
$env:PATH="$env:USERPROFILE\.dotnet;$env:PATH"
dotnet run --project windows-agent/SecondMonitor.Agent/SecondMonitor.Agent.csproj
```

Comandos interativos no console do Agente:
- `[P]` — Gerar novo PIN One-Time de 6 dígitos
- `[R]` — Revogar imediatamente a sessão ativa
- `[I]` — Alternar entre **Controle Ativo** e **Somente Visualização**
- `[V]` — Exibir status ou desconectar monitor virtual IDD ativo
- `[S]` — Exibir status completo da sessão, captura, canal de controle e monitor virtual

---

## Como Executar os Testes Automatizados (M1 + M2 + M3 + M4 + M5)

```powershell
# Suíte .NET (xUnit — Unidade + Integração + Longevidade — 91 testes)
$env:DOTNET_ROOT="$env:USERPROFILE\.dotnet"
$env:PATH="$env:USERPROFILE\.dotnet;$env:PATH"
dotnet test SecondMonitor.sln

# Suíte Cliente Web (Node.js Test Runner — 7 testes)
node --test web-client/tests/client-unit.test.mjs
```
