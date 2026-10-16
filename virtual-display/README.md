# Investigação Técnica: Soluções de Monitor Virtual no Windows 11 (Indirect Display Driver — IDD)

Este documento consolida a pesquisa técnica prevista para o **M1 / Etapa 3**, comparando as alternativas para fazer o Windows 11 reconhecer um segundo monitor virtual real antes da implementação da Etapa 3/4.

---

## 1. Visão Geral do Modelo Windows Indirect Display Driver (IDD)

A partir do Windows 10 (1607+) e no **Windows 11 (incluindo Build 26300)**, a arquitetura recomendada pela Microsoft para monitores virtuais é o **Indirect Display Driver Model (IDD)**, executado em modo de usuário via **UMDF v2 (User-Mode Driver Framework 2.0)** sobre a extensão de classe `IddCx` (*Indirect Display Driver Class Extension*).

Diferentemente dos antigos drivers de espelho XPDM ou drivers WDDM kernel-mode completos:
- Um driver **IDD (UMDF2)** roda em *user-mode* (no processo `WUDFHost.exe`), reduzindo drasticamente o risco de telas azuis (BSOD).
- O driver simula a conexão física de um monitor (fornecendo um bloco EDID válido ao sistema operacional), cria *swapchains* Direct3D11 gerenciadas pelo Desktop Window Manager (`DWM.exe`) e expõe o monitor virtual exatamente como um monitor físico nas Configurações de Exibição do Windows (`Win + P` / Estender estas telas).

---

## 2. Alternativas Avaliadas

1. **Alternativa A — Driver Próprio Baseado em UMDF2 IDD (`IddCx` Custom Driver):**
   - Desenvolvimento do zero em C++17/20 utilizando Windows Driver Kit (WDK) + Visual Studio C++ + API `IddCx` (`IddCxAdapterInitAsync`, `IddCxMonitorCreate`, `IddCxMonitorArrival`, gerenciamento de swapchain D3D11) e canal IPC próprio (Named Pipe ou DeviceIoControl) para o Agente .NET.
2. **Alternativa B — Adaptação do `IddSampleDriver` Oficial da Microsoft (`Windows-driver-samples`):**
   - Fork customizado do driver de referência oficial da Microsoft (`video/IndirectDisplay`), adicionando suporte a controle dinâmico via `DeviceIoControl` (adicionar/remover monitor sob demanda e alterar lista de modos/resoluções).
3. **Alternativa C — Integração com Soluções IDD Open-Source Maduras (`Virtual-Display-Driver` / `MttT VDD` ou `Parsec VDD`):**
   - Integração com um driver IDD existente e já utilizado em produção pela comunidade:
     - **Virtual-Display-Driver (MttT / VirtualDisplayDriver - MIT/GPL):** Baseado em `IddSampleDriver`, suporta configuração via XML/Named Pipe, múltiplas resoluções e taxas de atualização, com builds assinados ou script de certificado local.
     - **Parsec Virtual Display Driver (`parsec-vdd`):** Driver IDD assinado pela Parsec (WHQL) que expõe uma interface documentada via `DeviceIoControl` (projeto open-source `parsec-vdd` em C/C#) permitindo criar/remover monitores virtuais sob demanda sem exigir modo de teste do Windows.

---

## 3. Matriz Comparativa nos 7 Critérios Obrigatórios

| Critério | Alternativa A: Driver UMDF2 IDD Próprio | Alternativa B: `IddSampleDriver` Adaptado | Alternativa C1: `Virtual-Display-Driver` (MttT) | Alternativa C2: `Parsec VDD` (Driver Assinado + API IOCTL) |
| :--- | :--- | :--- | :--- | :--- |
| **1. Compatibilidade com Windows 11 (`Build 26300`)** | **Alta** (`IddCx` 1.4+ é nativo do Windows 11 24H2/25H2). | **Alta** (compilado com WDK 11 atual). | **Alta** (testado ativamente no Windows 11 23H2/24H2+). | **Alta** (binário WDDM/IDD estável no Windows 10/11 x64). |
| **2. Assinatura e Instalação Privilegiada** | **Crítica:** Exige instalar certificado raiz local (ou habilitar `bcdedit /set testsigning on` no desenvolvimento) ou comprar certificado EV + submissão WHQL da Microsoft para produção. Requer privilégio de Administrador (`pnputil` / `devcon` / `nefcon`). | **Crítica:** Mesma exigência da Alternativa A (qualquer modificação no `.dll` invalida assinatura existente; requer autoassinatura + certificado em `TrustedPublisher`/`Root` ou EV/WHQL). | **Moderada:** Requer privilégio de Administrador na instalação inicial e importação do certificado no store local (`Root`/`TrustedPublisher`). | **Baixa/Favorável para Testes:** O binário do driver `.sys`/`.dll` já possui assinatura digital válida reconhecida pelo Windows 11 sem `testsigning`, exigindo apenas Administrador uma única vez para instalar o pacote INF via `nefcon`/`pnputil`. |
| **3. Criação e Remoção Dinâmica de Monitor** | **Total:** Projetado sob medida via `IddCxMonitorArrival` / `IddCxMonitorDeparture` acionado por Named Pipe/IOCTL. | **Requer Implementação:** O sample original cria monitores fixos no `EvtDeviceD0Entry`; exige ~300 linhas de C++ para expor IOCTL de plug/unplug. | **Suportado:** Permite ativar/desativar o adaptador ou controlar via pipe/utilitário de dispositivo. | **Excelente:** A API IOCTL permite plugar o monitor virtual ao iniciar a sessão WebRTC e desplugar instantaneamente ao encerrar a sessão (mantendo um ping watchdog que remove o monitor automaticamente se o Agente travar). |
| **4. Suporte a Resoluções e Frequências** | **Total:** Qualquer modo adicionado na tabela de modos (`1280×720@30/60Hz`, `1920×1080@60Hz`, etc.). | **Requer Implementação:** O sample original traz apenas 3 resoluções fixas codificadas em constante C++; precisa ler tabela dinâmica. | **Alto:** Suporta lista extensível de resoluções e taxas de atualização (`30 Hz` a `240 Hz`) via arquivo de configuração. | **Alto:** Suporta resoluções padrão e customizadas (incluindo `1280×720`, `1366×768`, `1920×1080` a `30 Hz` e `60 Hz`). |
| **5. Compatibilidade com a API de Captura Escolhida** | **Total:** Quando o monitor virtual é criado via `IddCx`, o `DWM` o inclui na topologia do desktop; tanto `DXGI Desktop Duplication`, `Windows Graphics Capture (WGC)` quanto `GDI BitBlt` capturam a superfície normalmente. | **Total:** Compatível com DXGI, WGC e GDI. | **Total:** Compatível com DXGI, WGC e GDI. | **Total:** Compatível com DXGI, WGC e GDI. |
| **6. Manutenção, Licença e Redistribuição** | **Própria (100% autoral):** Sem restrições de terceiros, porém exige manter toolchain WDK C++ e pipeline de assinatura. | **Licença MS-PL (Microsoft Public License):** Permissiva para código, mas exige manter build WDK e assinatura própria. | **Licença MIT / GPLv3 (conforme variante):** Permite redistribuição open-source, mas exige atenção à licença se distribuído comercialmente. | **Restrição de Redistribuição:** O wrapper C/C# é MIT, mas o binário do driver pertence à Parsec (o usuário deve baixá-lo separadamente ou usá-lo apenas para validação local). |
| **7. Recuperação após Suspensão, Troca de Usuário e Reinicialização** | Exige implementar corretamente os callbacks PnP/Power do UMDF (`EvtDeviceD0Entry` / `EvtDeviceD0Exit`) e reconexão do canal IPC após Sleep/Hibernate ou troca de sessão WTS. | O sample lida com `D0Entry`/`D0Exit` básicos, mas recria monitores estaticamente após reboot se não for controlado pelo Agente. | Reativa o monitor virtual automaticamente no boot se o dispositivo permanecer habilitado no Gerenciador de Dispositivos (o que pode atrapalhar se o Chromebook não estiver conectado). | **Muito Segura:** Como exige um *heartbeat/ping* periódico do aplicativo controlador em user-mode, se o PC suspender, reiniciar ou o Agente fechar, o monitor virtual é desconectado automaticamente, evitando que janelas fiquem "presas" em uma tela invisível sem Chromebook conectado. |

---

## 4. Recomendação Arquitetural para a Etapa 3 (M3)

1. **Abstração no Agente Windows (`IVirtualDisplayController`):**
   - O Agente .NET deve interagir com o monitor virtual exclusivamente através de uma interface `IVirtualDisplayController`:
     - `Task<VirtualDisplayHandle> AcquireVirtualDisplayAsync(int width, int height, int refreshRateHz, CancellationToken ct)`
     - `ValueTask ReleaseVirtualDisplayAsync(VirtualDisplayHandle handle)`
   - Isso garante o princípio do documento de escopo: *"a possibilidade de substituir componentes sem reconstruir todo o sistema"*.

2. **Estratégia em Duas Fases na Etapa 3:**
   - **Fase 3A (Validação Rápida sem `testsigning`):** Implementar o adaptador `ParsecVddDisplayController` (ou `IddSampleDisplayController` com certificado de desenvolvimento local) com *watchdog heartbeat*, garantindo que o monitor virtual **só exista enquanto uma sessão WebRTC estiver no estado `Connected`/`Recovering`** e seja removido imediatamente quando a sessão voltar para `Disconnected`.
   - **Fase 3B (Código Próprio Redistribuível):** Manter em `virtual-display/` o código-fonte do driver baseado no `IddSampleDriver` (MS-PL) com extensão IOCTL de *plug/unplug* dinâmico + *watchdog*, permitindo compilação própria com WDK para distribuição independente.
