# Especificação de Design — Milestone 7 (M7)
# Pipeline de Alta Performance: 60 FPS e 1080p Nativo de Baixa Latência

- **Data:** 16 de Outubro de 2026
- **Status:** Proposta para Aprovação (Brainstorming Concluído)
- **Branch:** `feat/m7-performance-fps-1080p`
- **Autor:** Antigravity & Lucas

---

## 1. Visão Geral e Objetivos

Com a ativação bem-sucedida do monitor virtual IDD estendido (M3+M4), o objetivo desta Milestone 7 é transformar a experiência de transmissão de tela, elevando o desempenho atual (8–9 FPS com perda de nitidez em 1080p) para **60 FPS fluidos e estáveis com resolução 1080p nítida e baixa latência interativa** em rede local (LAN).

### Metas Quantitativas
| Métrica | Situação Atual | Meta M7 (60 FPS @ 1080p) |
|---|---|---|
| **Taxa de Quadros (FPS)** | 8 a 9 FPS | **60 FPS contínuos** ($\ge 55$ FPS sustentados) |
| **Tempo de Captura** | 50.63 ms (GDI BitBlt) | **$\le 3$ ms (DXGI)** / $\le 10$ ms (GDI otimizado) |
| **Tempo de Codificação** | 22.34 ms | **$\le 8$ ms** (VP8 realtime / H.264) |
| **Orçamento por Quadro** | $\approx 106$ ms (não cabia em 30 FPS) | **$\le 16.6$ ms** (tempo exato de 1 quadro a 60 Hz) |
| **Bitrate em Rede Local** | 3.500 kbps fixos (Balanced) | **10.000 a 16.000 kbps** (Ultra 1080p nítido) |
| **Latência Fim a Fim (Glass-to-Glass)** | > 140 ms | **$\le 45$ ms** em Wi-Fi / cabo LAN |

---

## 2. Análise dos Gargalos Identificados

1. **Captura Síncrona via GDI `BitBlt` (50.6 ms)**:
   - `Graphics.CopyFromScreen()` força uma leitura síncrona pela CPU de 6,2 MB da memória de vídeo (VRAM) para a RAM do sistema.
   - O método `IsDisplayFrameEmpty` faz varredura de pixels por software com `GetPixel`, somando ciclos de CPU.
2. **Loop Sequencial com Atraso Acumulado**:
   - O loop de transmissão executava: `Delay(33ms) + Captura(50ms) + Encode(22ms) = 105ms`. Como o delay era estático e sequencial, a taxa de quadros caía para menos de 10 FPS.
3. **Restrição de Qualidade e Bitrate no Início da Sessão**:
   - O `AdaptiveQualityController` resetava incondicionalmente para o perfil `Balanced` (1280x720, 3500 kbps, 30 FPS), descartando os parâmetros de 1080p60 solicitados pelo usuário no cliente web.

---

## 3. Arquitetura da Solução

```
+---------------------------------------------------------------------------------+
|                               WINDOWS AGENT (C#)                                |
|                                                                                 |
|  [Display Virtual IDD] (1920x1080 @ 60Hz)                                       |
|          │                                                                      |
|          ▼                                                                      |
|  ┌───────────────────────────────────────────────────────────────────────────┐  |
|  │ Módulo de Captura Híbrido:                                                │  |
|  │  1. DXGI Desktop Duplication (Direct3D 11) -> 1 a 3 ms                    │  |
|  │  2. Fallback: Fast GDI DIBSection (leitura de buffer direto) -> 8 a 12 ms │  |
|  └───────────────────────────────────────────────────────────────────────────┘  |
|          │ RawFrame (ArrayPool<byte> BGRA/BGR24)                                │
|          ▼                                                                      |
|  ┌───────────────────────────────────────────────────────────────────────────┐  |
|  │ Paced Video Pipeline (60 FPS = 16.6ms loop):                              │  |
|  │  - Mede tempo gasto (Captura + Encode)                                     │  |
|  │  - Delta-Time: RemainingDelay = Math.Max(1, 16.6ms - TempoDecorrido)      │  |
|  │  - Drop preventivo se o quadro demorar mais que o orçamento               │  |
|  └───────────────────────────────────────────────────────────────────────────┘  |
|          │                                                                      |
|          ▼                                                                      |
|  ┌───────────────────────────────────────────────────────────────────────────┐  |
|  │ Video Encoder EndPoint (SIPSorcery):                                      │  |
|  │  - VP8 Realtime Mode (deadline = Realtime, cpu_used = 8, 4 threads)       │  |
|  │  - Suporte H.264 (Baseline low-latency)                                   │  |
|  │  - Bitrate adaptativo LAN: 10 Mbps a 16 Mbps para 1080p                   │  |
|  └───────────────────────────────────────────────────────────────────────────┘  |
+---------------------------------------------------------------------------------+
                                     │ WebRTC (RTP / H.264 / VP8)
                                     ▼
+---------------------------------------------------------------------------------+
|                             CHROMEBOOK / WEB CLIENT                             |
|                                                                                 |
|  - <video> com playoutDelayHint = 0 (Zero Buffer interativo)                    |
|  - Decodificação acelerada por hardware no navegador                            |
|  - Renderização 1080p cristalina a 60 FPS com HUD de métricas                   |
+---------------------------------------------------------------------------------+
```

---

## 4. Detalhamento dos Componentes

### 4.1. `DxgiScreenCapture.cs` (Captura Ultrarrápida Direct3D 11 / DXGI)
- Cria um `ID3D11Device` em modo de aceleração de hardware.
- Obtém o `IDXGIOutput1` correspondente ao display virtual (ou físico selecionado).
- Utiliza `DuplicateOutput` (`IDXGIOutputDuplication`) com `AcquireNextFrame`.
- Copia a textura do desktop para uma textura de staging com `D3D11_CPU_ACCESS_READ`.
- Mapeia os dados do ponteiro de memória diretamente no `ArrayPool<byte>`, alcançando tempos de captura de **1 a 3 ms**.
- Caso a duplicação retorne erro (ex.: transição de sessão ou restrição de driver), comuta de forma transparente e imediata para o `GdiScreenCapture` sem perder quadros.

### 4.2. Otimização do `GdiScreenCapture.cs` (Fallback de Alta Velocidade)
- Substitui `System.Drawing.Bitmap.LockBits` e `GetPixel` por um ponteiro DIBSection nativo reutilizável (`CreateDIBSection`).
- Otimiza a detecção de tela vazia (`IsDisplayFrameEmpty`) para rodar apenas nos primeiros 3 quadros de inicialização, cessando assim que uma janela é renderizada no monitor virtual.

### 4.3. Pipeline Paced com Compensação de Delta-Time (`SipsorceryVideoStreamSession.cs`)
- Alvo: Intervalo nominal de **16.66 ms** para 60 FPS.
- O loop utiliza `Stopwatch.GetTimestamp()` para cronometrar a captura e a codificação.
- O delay até o próximo quadro é dinamicamente compensado:
  $$\text{Delay}(\text{ms}) = \max\left(1, \frac{1000}{\text{FPS}} - (\text{TempoCaptura} + \text{TempoEncode})\right)$$
- Prevenção de fila: se um quadro exceder 16.6 ms (ex.: transição pesada de tela), o loop não dorme, disparando imediatamente o próximo quadro para evitar engasgos e acúmulo de atraso.

### 4.4. Perfis de Qualidade e Bitrate Adaptativo (`AdaptiveQualityController.cs`)
- Adiciona o perfil `Ultra60`: **1920x1080 @ 60 FPS com 12.000 kbps (pico 16.000 kbps)**.
- O método `Reset()` passa a aceitar o nível desejado com base nos parâmetros solicitados na mensagem `start_session`:
  - Se o cliente requisitou `1920x1080` a `60 FPS`, a sessão inicia imediatamente no perfil `Ultra60`, sem forçar rebaixamento para 720p30.
- Mantém o algoritmo de redução rápida sob perda de pacotes (histerese de 3 janelas) para segurança caso a rede Wi-Fi sofra interferência.

### 4.5. Cliente Web (`webrtc-receiver.js` & `app.js`)
- Configuração de `playoutDelayHint = 0` no `RTCRtpReceiver` de vídeo, forçando o Chromium a renderizar cada quadro assim que decodificado, minimizando o buffer interno.
- Estilização CSS e ajustes para garantir escala 1:1 nítida no display do Chromebook sem interpolação borrada.

---

## 5. Estratégia de Testes e Validação

1. **Testes Unitários (.NET)**:
   - Teste de cálculo de delta-time e compensação de taxa de quadros (30 FPS e 60 FPS).
   - Teste de perfil inicial no `AdaptiveQualityController` respeitando a resolução e FPS de `start_session`.
   - Teste de fallback DXGI -> GDI em falha simulada de duplicação.
2. **Testes de Integração e Performance**:
   - Execução do agente por 60 segundos com monitor virtual ativo em 1080p @ 60 FPS.
   - Verificação via telemetria HUD:
     - `Captura`: $\le 3$ ms (DXGI)
     - `Codificação`: $\le 8$ ms
     - `Renderização`: $58\text{--}60$ FPS sustentados
     - `Perda de Pacotes`: 0 em LAN
