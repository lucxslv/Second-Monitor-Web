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
- **Revisão (2026-12-24):** em `disconnected` o agente só espera; não envia mais oferta de ICE Restart. Medido com cortes de 9 s na rede: com o reinício, a imagem voltava 7 s depois da rede; sem ele, em cerca de 0,6 s. O relay TURN, quando configurado, continua sendo tentado aos 4 s. Pelo mesmo motivo, pedidos repetidos de keyframe não reiniciam mais o ICE.

## ADR-006: Sessão Retomável e Recuperação Automática no Cliente
- **Contexto:** Qualquer queda (congelamento do agente, Wi-Fi, reinício do servidor) destruía a autorização. O comando seguinte recebia `UNAUTHORIZED`, o cliente entendia "acesso revogado", apagava a chave de pareamento ainda válida e pedia um PIN novo. Além disso, o token de 8 horas encerrava sessões em uso.
- **Decisão:**
  - Uma falha de transporte **suspende** a sessão. O cliente a retoma com `resume_session` e o mesmo token, sem PIN, e repete o último `start_session`.
  - Os erros dizem o que houve: `SESSION_SUSPENDED` (retomar), `SESSION_REPLACED` (outro cliente assumiu; não insistir) e `UNAUTHORIZED` (token desconhecido; entrar com a chave salva). A chave só é apagada quando o `auth_response` a recusa.
  - O prazo do token conta só fora da transmissão; em `Connected` ele se renova.
  - O cliente tenta de novo com espera crescente (0,5 s a 5 s) até o PC voltar.
  - Quem perdeu o lugar não o toma de volta sozinho. O agente lembra os últimos 32 tokens substituídos, por 8 h cada (o prazo do token), e responde `SESSION_REPLACED` a todos eles, não só ao último. Com outro aparelho transmitindo, `resume_session` com um token desconhecido (agente reiniciado, prazo vencido) recebe a mesma resposta; sem ninguém transmitindo continua `UNAUTHORIZED`, e o aparelho volta sozinho com a chave salva.
- **Consequências:** Encerrar, revogar ou expirar continua definitivo. As mudanças de estado ficam em `sessoes.log`, na pasta das métricas, com o motivo e a memória do agente.
- **Limites conhecidos:** Uma página que acabou de abrir não tem token e entra direto com a chave salva. Por isso, se o navegador descartar a aba de um aparelho que dormia e a recarregar, ele ainda assume a transmissão. Depois de um reinício do agente, o mesmo vale enquanto o outro aparelho conectou mas ainda não começou a transmitir.

## ADR-007: Memória Nativa do Codificador VP8
- **Contexto:** O `CppSharp` guarda em um mapa estático cada `VpxFixedBuf` lido do codificador (dois por quadro) e nunca os remove. Em dias de uso o agente chegou a 5 GB; a coleta de lixo trazia tudo do disco e congelava o processo por 8 a 11 s, o que derrubava a sessão.
- **Decisão:** `VpxBufferCollector` retira esses descritores do mapa e os libera uma coleta depois (quarentena de 1 s, para não tocar em um que outra sessão ainda use). O codificador é liberado ao fim de cada transmissão.
- **Consequências:** Depende de um campo interno do `SIPSorceryMedia.Encoders` 8.0.7, acessado por reflexão. `EncoderMemoryTests` falha se uma atualização do pacote mudar isso.

## ADR-008: Nome DualWeb
- **Contexto:** O app nasceu com o nome provisório SecondMonitor, usado até a 1.0.11 em pastas, registro, executáveis e no armazenamento do navegador. Para o Windows, um nome novo é outro programa.
- **Decisão:** O nome muda em tudo. O instalador `.exe` remove o SecondMonitor (do `.exe` ou do `.msi`) e mantém o início com o Windows; o `.msi` conserva o `UpgradeCode` antigo. Na primeira execução, o agente copia os aparelhos pareados e o painel lê a configuração antiga; a página aceita a chave salva com o nome antigo.
- **Consequências:** Quem já pareou não digita PIN de novo. Os nomes antigos continuam só nesses pontos de migração. O firewall libera por caminho: o Windows pode pedir permissão de novo na primeira abertura. O repositório no GitHub segue como `Second-Monitor-Web`.
