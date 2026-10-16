# Especificação Técnica e Arquitetural — Marco 2 (M2): Interação Remota (Mouse e Teclado)

**Data:** 2026-10-16  
**Status:** Revisado (Pronto para Plano de Implementação)  
**Escopo de Referência:** Projeto Segundo Monitor Virtual via Navegador — Versão 1.0 (Seções 4.4, 5 — Módulo C, 6 — Etapa 2, 10)  
**Ambiente Alvo:** Microsoft Windows 11 Pro (Build 26300, x64) $\leftarrow$ Navegador Chromium / ChromeOS (Chromebook)

---

## 1. Propósito e Objetivos do M2

O **Marco 2 (M2 — Interação Remota)** implementa o **Módulo C** do sistema: o canal de controle bidirecional capaz de receber eventos de mouse e teclado originados no navegador do Chromebook, validá-los sob a sessão autenticada, converter coordenadas com precisão para o monitor selecionado no Windows e injetá-los no sistema operacional sem deixar botões ou teclas presas em caso de perda de foco ou desconexão.

### Entregáveis Obrigatórios do M2
1. **Transporte Híbrido de Baixa Latência:**
   - Canal primário via **`RTCDataChannel` (`"control"`)** criado pelo Agente Windows (Ofertante SDP) na `RTCPeerConnection`.
   - Fallback automático e transparente via **WebSocket autenticado (`/ws/signaling`)** quando o DataChannel ainda estiver em abertura ou indisponível.
2. **Mapeamento de Coordenadas Multi-Monitor e Virtual Desktop (`DisplayCoordinateMapper`):**
   - No Chromebook (`web-client`), cálculo da caixa delimitadora real do quadro de vídeo dentro do `<video>` (descontando faixas de *letterbox/pillarbox* do `object-fit: contain`), emitindo coordenadas normalizadas `(normX, normY)` $\in [0.0, 1.0]$.
   - No Agente Windows, confinamento estrito (*clamp*) ao retângulo do monitor selecionado (`DisplayInfo`: `BoundsX`, `BoundsY`, `Width`, `Height`) e projeção para o espaço `0..65535` do *Virtual Desktop* (`SM_XVIRTUALSCREEN..SM_CYVIRTUALSCREEN`) usando `MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK`.
3. **Injeção de Mouse e Teclado (`Win32InputInjector` & `KeyboardKeyMapper`):**
   - Suporte a movimento de cursor (`mouse_move`), botões esquerdo/direito/meio (`mouse_down`, `mouse_up`), rolagem vertical e horizontal (`mouse_wheel`) e eventos de teclado (`key_down`, `key_up`) via `user32.dll!SendInput`.
   - Mapeamento de códigos físicos `KeyboardEvent.code` (padrão W3C) para Virtual-Key Codes (`VK_*`) e flags de tecla estendida (`KEYEVENTF_EXTENDEDKEY`).
4. **Proteção Anti-Stuck Keys (`PressedInputStateTracker`):**
   - Rastreamento determinístico em memória de todos os botões de mouse e teclas atualmente pressionados (`Down`).
   - Liberação automática e atômica (`ReleaseAllPressedInputs()`) em:
     - Qualquer desconexão ou transição da sessão para `Recovering`, `Disconnected`, `Revoked`, `Expired` ou `Failed`;
     - Comando explícito `release_all` enviado pelo navegador em `window.blur` ou `document.visibilitychange`;
     - Desativação do controle remoto pelo operador (`[I]` no console ou botão na interface web);
     - *Watchdog* de segurança (timeout de `10 segundos` sem eventos com teclas/botões retidos).
5. **Segurança, Permissão de Controle e Filtragem de Atalhos (`InputCommandChannel`):**
   - Validação obrigatória de `sessionToken` em tempo constante e exigência de sessão no estado `Connected`.
   - Alternância em tempo real entre **Modo Controle Ativo** (padrão na sessão autenticada) e **Modo Somente Visualização** (via tecla `[I]` no console do Windows ou botão no Chromebook).
   - Rate-limiting do canal de entrada (`250 comandos/segundo` por sessão) para impedir *input flooding*.
   - Bloqueio de combinações críticas de bloqueio/sistema (`Win+L`, `Ctrl+Alt+Delete`).
6. **Medição de Latência do Canal de Controle:**
   - Eco de `clientTimestampMs` (`input_ack` / `input_pong`) permitindo medir o RTT do canal de controle e o tempo de processamento/injeção no Agente (`inputProcessDurationMs`).

---

## 2. Arquitetura dos Componentes do M2

```text
windows-agent/SecondMonitor.Agent/
├── Input/
│   ├── IInputCommandChannel.cs        # Contrato principal de processamento, toggle e release-all
│   ├── ILowLevelInputSender.cs        # Abstração testável sobre Win32 SendInput + VirtualScreen
│   ├── Win32LowLevelInputSender.cs    # Implementação P/Invoke user32.dll!SendInput
│   ├── InputCommandDto.cs             # Schema de mensagens de entrada (mouse, teclado, release_all)
│   ├── DisplayCoordinateMapper.cs     # Conversão normX/Y -> Monitor -> VirtualDesktop (0..65535)
│   ├── KeyboardKeyMapper.cs           # Mapeamento W3C KeyboardEvent.code -> Win32 VK + Extended
│   ├── PressedInputStateTracker.cs    # Rastreador anti-stuck keys/buttons + geração de eventos Up
│   └── InputCommandChannel.cs         # Orquestrador: validação, rate-limit, filtro Win+L e injeção
web-client/src/
├── input-coordinates.js               # Cálculo de coordenadas normalizadas descontando letterbox/pillarbox
├── input-controller.js                # Captura de eventos DOM, throttling rAF, blur release_all e envio híbrido
```

---

## 3. Protocolo do Canal de Controle

Todas as mensagens enviadas via `RTCDataChannel` (`"control"`) ou via WebSocket (`/ws/signaling`) seguem o formato JSON:

```json
{
  "type": "input_command",
  "sessionToken": "token_256_bits...",
  "seq": 1042,
  "clientTimestampMs": 1760607000123,
  "action": "mouse_move | mouse_down | mouse_up | mouse_wheel | key_down | key_up | release_all",
  "normX": 0.5124,
  "normY": 0.3891,
  "button": "left | right | middle",
  "deltaX": 0,
  "deltaY": -120,
  "code": "KeyA"
}
```

### Regras de Validação no `InputCommandChannel`
1. **Sessão e Token:** Se `SessionManager.CurrentState != SessionState.Connected` ou `!SessionManager.ValidateToken(cmd.SessionToken, nowUtc)`, o comando é rejeitado com `UNAUTHORIZED`.
2. **Modo Somente Visualização (`IsEnabled == false`):** Se o controle estiver desabilitado pelo operador/usuário, qualquer comando exceto `release_all` é ignorado e retorna `INPUT_DISABLED`.
3. **Rate-Limiting:** Uma janela deslizante de 1 segundo permite até `250 comandos/s` (`AgentOptions.MaxInputCommandsPerSecond = 250`). Comandos `mouse_up`, `key_up` e `release_all` **nunca** são descartados pelo rate-limiter para garantir que liberações de tecla/botão jamais sejam perdidas.
4. **Confinamento de Coordenadas (`DisplayCoordinateMapper`):**
   - `normX` e `normY` com `NaN` ou `Infinity` são rejeitados.
   - Valores fora de `[0.0, 1.0]` sofrem *clamp* para `[0.0, 1.0]`.
   - O pixel global é calculado estritamente dentro do `DisplayInfo` transmitido:
     $$X_{\text{pixel}} = \text{BoundsX} + \text{ round}(\text{clamp}(\text{normX}, 0, 1) \times (\text{Width} - 1))$$
     $$Y_{\text{pixel}} = \text{BoundsY} + \text{ round}(\text{clamp}(\text{normY}, 0, 1) \times (\text{Height} - 1))$$
   - A coordenada absoluta para `SendInput` (`MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK`) é:
     $$X_{\text{abs}} = \text{clamp}\left(\left\lfloor \frac{(X_{\text{pixel}} - V_X) \times 65536}{V_W} \right\rfloor + 1, 0, 65535\right)$$
     $$Y_{\text{abs}} = \text{clamp}\left(\left\lfloor \frac{(Y_{\text{pixel}} - V_Y) \times 65536}{V_H} \right\rfloor + 1, 0, 65535\right)$$
     onde $(V_X, V_Y, V_W, V_H)$ são os limites do *Virtual Desktop* do Windows.

---

## 4. Proteção Anti-Stuck Keys (`PressedInputStateTracker`)

- O `PressedInputStateTracker` mantém:
  - `HashSet<MouseButton> _pressedMouseButtons`
  - `HashSet<ushort> _pressedVirtualKeys`
  - `DateTimeOffset _lastInputActivityUtc`
- Quando `ReleaseAllPressedInputs()` é invocado:
  - Para cada botão em `_pressedMouseButtons`, envia imediatamente o `MouseUp` correspondente via `ILowLevelInputSender`.
  - Para cada tecla em `_pressedVirtualKeys`, envia imediatamente o `KeyUp` correspondente via `ILowLevelInputSender`.
  - Limpa ambos os conjuntos.
- **Gatilhos Automáticos:**
  1. `SessionManager.OnStateChanged`: sempre que o estado sair de `Connected` (ex.: `Recovering`, `Disconnected`, `Revoked`, `Expired`, `Failed`), `ReleaseAllPressedInputs()` é executado sincronicamente.
  2. `InputCommandChannel.SetEnabled(false)`: ao alternar para modo Somente Visualização, libera imediatamente todas as entradas retidas.
  3. Timer de Watchdog (`1s`): se houver qualquer tecla/botão pressionado e `nowUtc - _lastInputActivityUtc > TimeSpan.FromSeconds(10)`, executa `ReleaseAllPressedInputs()`.
  4. No navegador (`input-controller.js`): listeners em `window.addEventListener('blur')` e `document.addEventListener('visibilitychange')` enviam imediatamente `{ action: 'release_all' }`.
