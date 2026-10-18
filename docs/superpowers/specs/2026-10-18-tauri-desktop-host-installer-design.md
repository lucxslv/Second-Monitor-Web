# Especificação de Design: Aplicativo Desktop Nativo Host & Instalador Windows (Tauri)

**Data**: 2026-10-18  
**Autor**: Antigravity & User  
**Status**: Aprovado  
**Branch Alvo**: `feat/tauri-desktop-host-installer`  

---

## 1. Visão Geral e Objetivos

O projeto Second Monitor Web consiste em um agente servidor C# .NET 8 que estende a área de trabalho do Windows e transmite a tela via WebRTC a 60 FPS com baixa latência, enquanto clientes leves (como Chromebooks, tablets ou outros computadores) conectam-se pelo navegador.

Atualmente, o agente é executado via script `.bat`, abrindo uma janela de console (CMD) no Windows.

### 1.1 Objetivos Centrais
1. **Aplicativo Desktop Nativo Profissional**:
   - Desenvolver um painel de controle nativo em Tauri (Rust + WebView2) com interface visual moderna e responsiva.
   - Fornecer ícone na bandeja do sistema (System Tray) com menu de contexto rápido.
   - Eliminar qualquer janela preta de console ou terminal: o agente .NET roda como um *sidecar* gerenciado e invisível (`CREATE_NO_WINDOW`).
2. **Acesso Remoto Além da Rede Local (WAN)**:
   - Fornecer acesso dentro de casa (Wi-Fi local) e fora de casa (4G/5G ou Wi-Fi externo).
   - Integrar túnel reverso seguro (Cloudflare Tunnel zero-config) que cria uma URL HTTPS pública automática sem exigir abertura de portas no roteador (*port forwarding*) e funcionando inclusive sob CGNAT duplo.
   - Manter sinalização WebSocket e conectividade WebRTC otimizada (STUN do Google e fallback para TURN relay).
3. **Gerador de Instalador Oficial Windows (.exe NSIS / .msi)**:
   - Empacotar toda a solução (Tauri App, Agente .NET Release, recursos web estáticos e driver virtual) em um instalador oficial do Windows.
   - Criar atalhos no Menu Iniciar, Área de Trabalho e registro de desinstalação padrão no Painel de Controle do Windows.

---

## 2. Arquitetura e Estrutura do Sistema

```mermaid
flowchart TD
    subgraph HostPC ["Windows PC (Host)"]
        subgraph TauriApp ["Tauri Desktop Host (desktop-host/)"]
            UI["Painel de Controle UI (HTML/CSS/JS)"] <--> |Tauri IPC Commands| RustBackend["Rust Backend (src-tauri)"]
            RustBackend <--> Tray["System Tray Icon (Bandeja)"]
            RustBackend --> JobObject["Windows Job Object (Auto-Kill Child)"]
            RustBackend <--> TunnelMgr["Tunnel Manager (cloudflared)"]
        end

        subgraph ManagedSidecar ["Sidecar em Segundo Plano (Invisível)"]
            JobObject -.-> AgentProc["SecondMonitor.Agent.exe"]
            AgentProc --> Kestrel["Kestrel HTTP / WebSocket (5000 / 5001)"]
            AgentProc --> ScreenCapture["DXGI / GDI 32-bit Screen Capture (60 FPS)"]
            AgentProc --> VDD["Parsec VDD Virtual Display Adapter"]
        end
    end

    subgraph ClientDevices ["Dispositivos Clientes (Chromebook, Tablet, etc.)"]
        LocalBrowser["Navegador Local (Wi-Fi)"] --> |https://192.168.x.x:5001| Kestrel
        RemoteBrowser["Navegador Remoto (4G / Wi-Fi Externo)"] --> |https://*.trycloudflare.com| TunnelMgr
        TunnelMgr --> Kestrel
    end
```

### 2.1 Estrutura de Diretórios
```text
Second-Monitor-Web/
├── desktop-host/                         <-- Novo projeto desktop Tauri
│   ├── src-tauri/
│   │   ├── Cargo.toml                    <-- Dependências Rust (tauri v2, autostart, reqwest)
│   │   ├── tauri.conf.json               <-- Configuração da janela, tray, sidecar e bundler
│   │   ├── src/
│   │   │   ├── main.rs                   <-- Inicialização do Tauri, setup de tray e plugins
│   │   │   ├── agent_supervisor.rs       <-- Spawn e monitoramento do SecondMonitor.Agent via Job Object
│   │   │   ├── tunnel_manager.rs         <-- Gerenciamento do túnel remoto seguro
│   │   │   └── commands.rs               <-- Comandos IPC expostos ao frontend
│   │   └── icons/                        <-- Ícones da aplicação (32x32, 128x128, .ico)
│   └── ui/                               <-- Interface do Painel de Controle
│       ├── index.html                    <-- Estrutura visual do painel
│       ├── styles.css                    <-- Estilização moderna (Dark mode, visual Fluent)
│       ├── app.js                        <-- Lógica do frontend, chamadas IPC e polling de status
│       └── qrcode.min.js                 <-- Gerador autônomo de QR Code em SVG/Canvas
├── scripts/
│   ├── build-installer.ps1               <-- Script PowerShell para build e geração do instalador
│   └── publish-agent.ps1                 <-- Publicação do agente .NET Release
└── windows-agent/                        <-- Backend C# existente (166 testes aprovados)
```

---

## 3. Detalhamento dos Componentes

### 3.1 Gerenciamento do Sidecar e Blindagem contra Processos Órfãos (`agent_supervisor.rs`)
- **Criação de Processo**:
  - Utiliza `std::os::windows::process::CommandExt` com a flag `CREATE_NO_WINDOW = 0x08000000`.
  - Nenhuma janela preta de console (CMD) ou splash screen não autorizada é exibida.
- **Associação com Job Object Win32**:
  - O Rust cria um `CreateJobObjectW` com o limite `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`.
  - Associa o processo filho ao Job via `AssignProcessToJobObject`.
  - **Garantia**: Se o app Tauri for fechado, travar ou for encerrado no Gerenciador de Tarefas, o Windows encerra imediatamente o processo `SecondMonitor.Agent.exe`, liberando as portas 5000/5001 e o driver virtual.
- **Coleta e Rotação de Logs**:
  - `stdout` e `stderr` do agente são capturados assincronamente e armazenados em um ring buffer de 500 linhas em memória, acessível via comando IPC `get_agent_logs`.

### 3.2 Acesso Remoto Fora da Rede Local (`tunnel_manager.rs`)
- **Túnel Reverso Seguro**:
  - O Rust inclui ou orquestra o binário leve `cloudflared` configurado para túnel rápido (`cloudflared tunnel --url https://localhost:5001 --no-autoupdate`).
  - Captura da saída em tempo real a URL HTTPS pública gerada (ex: `https://xxx.trycloudflare.com`).
  - O link é repassado para a UI do painel e atualiza o QR Code instantaneamente.
- **Conectividade WebRTC**:
  - A sinalização WebSocket (`/ws/signaling`) opera perfeitamente através da conexão WebSocket tunelada.
  - Para a mídia UDP (vídeo de 60 FPS), o agente utiliza os servidores STUN públicos do Google (`stun:stun.l.google.com:19302`) para descoberta de portas reflexivas. Caso ambas as redes estejam sob CGNAT rígido, o coordenador de ICE escala para conexões de relay TURN.

### 3.3 Interface Gráfica e System Tray (`desktop-host/ui`)
- **Janela Principal**:
  - Largura: 480px, Altura: 640px, Centralizada, Redimensionamento desativado, Decorações personalizadas ou nativas elegantes.
  - Fechar janela (`[X]`): Oculta a janela para a bandeja do sistema (`hide()`) em vez de encerrar o processo.
- **Cartões da Interface**:
  1. **Header com Status Pulsante**:
     - 🟢 *Online (Servidor Pronto)* / 🟡 *Conectado (Chromebook ativo - 60 FPS)* / 🔴 *Parado*.
  2. **Cartão de PIN**:
     - Exibição de 6 dígitos em tipografia monoespaçada ampla.
     - Botão "Copiar" com feedback tátil/visual.
  3. **Cartão de Conexão com Alternância de Abas**:
     - **Aba Local (Wi-Fi)**: Lista de IPs locais da máquina (`https://192.168.x.x:5001`).
     - **Aba Remota (Fora de Casa)**: Interruptor para ativar/desativar o túnel com exibição do link público seguro.
     - **QR Code Interativo**: Renderizado na tela para o usuário escanear com a câmera do Chromebook ou tablet e conectar sem digitar URLs longas.
  4. **Cartão de Ferramentas e Configurações**:
     - Status do Driver Parsec VDD (Instalado / Não Instalado).
     - Botão "Instalar Driver" (executa com elevação UAC do Windows).
     - Checkbox "Iniciar com o Windows" (utilizando `tauri-plugin-autostart` no registro `Run`).
     - Botões de ação rápida: "Reiniciar Servidor" e "Parar/Iniciar".
- **Menu da Bandeja do Sistema (System Tray)**:
  - Clique simples: Mostra/Oculta o Painel de Controle.
  - Clique direito: Menu com *Abrir Painel*, *Copiar PIN*, *Copiar Link*, *Reiniciar Servidor*, *Separador*, *Sair*.

### 3.4 Empacotamento e Instalador Oficial (`build-installer.ps1`)
- O comando `cargo tauri build` é executado com as configurações do `tauri.conf.json`:
  - `bundle.active = true`
  - `bundle.targets = ["nsis", "msi"]`
  - `bundle.icon = ["icons/icon.ico"]`
  - `bundle.resources = ["sidecars/**", "drivers/**"]`
- O instalador NSIS (`SecondMonitor-Setup.exe`) gerado:
  - Cria pasta em `C:\Program Files\SecondMonitor`.
  - Instala o executável desktop e suas dependências.
  - Cria atalhos no Menu Iniciar e na Área de Trabalho.
  - Registra o aplicativo no Painel de Controle do Windows para desinstalação segura e completa.

---

## 4. Plano de Testes e Validação

1. **Testes do Sidecar**:
   - Iniciar o app Tauri e verificar se `SecondMonitor.Agent.exe` inicializa sem nenhuma janela preta.
   - Encerramento forçado do app Tauri e validação de que nenhum processo `SecondMonitor.Agent.exe` permanece ativo na memória (Job Object).
2. **Testes da Interface e System Tray**:
   - Minimizar para a bandeja ao fechar a janela.
   - Copiar PIN e abrir o painel pelo menu do System Tray.
3. **Testes de Conectividade Local e Remota**:
   - Conexão do Chromebook via Wi-Fi local a 60 FPS com PIN.
   - Ativação do túnel remoto, obtenção da URL pública e teste de handshake de sinalização fora da rede local.
4. **Testes do Instalador**:
   - Execução do instalador `SecondMonitor-Setup.exe` em ambiente Windows limpo.
   - Verificação dos atalhos e da inicialização com o Windows.

---

## 5. Critérios de Conclusão e Entrega
- [ ] Projeto `desktop-host/` criado e compilando sem erros via Rust/Cargo e Tauri v2.
- [ ] Processo .NET controlado silenciosamente como sidecar com kill-on-close via Job Object.
- [ ] System Tray funcional com menu interativo.
- [ ] Acesso local com QR Code e acesso remoto com túnel funcional.
- [ ] Script `build-installer.ps1` gera com sucesso o instalador `SecondMonitor-Setup.exe` na pasta `dist/installer/`.
- [ ] Suítes de testes (.NET 166 testes e frontend 11 testes) mantidas 100% aprovadas.
