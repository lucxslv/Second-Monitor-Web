# Manual do Usuário — Segundo Monitor Virtual via Navegador (Chromebook)

Este guia prático explica como instalar, configurar e utilizar o **Second Monitor Web**, permitindo transformar seu Chromebook em um segundo monitor virtual estendido para o seu computador com Windows 11, sem necessidade de instalar aplicativos nativos no Chromebook.

---

## 1. Visão Geral e Recursos

- **Zero Instalação no Chromebook:** Funciona diretamente no Google Chrome nativo do Chromebook via WebRTC de ultrabaixa latência (30–60 FPS).
- **Monitor Virtual Estendido (IDD):** Cria um monitor independente no Windows 11. Você pode arrastar abas do navegador, planilhas, PDFs e programas para a tela do Chromebook.
- **Interação Completa por Mouse e Teclado:** O Chromebook controla o Windows remotamente com baixa latência e suporte a clique, scroll e digitação.
- **Pareamento Persistente:** Guarde a chave de pareamento para nunca mais precisar digitar PIN ao reiniciar o computador.
- **Inicialização Silenciosa no Windows:** Inicie automaticamente com o Windows em segundo plano sem janelas de console abertas.
- **Adaptabilidade de Rede:** Algoritmo AIMD que calibra a qualidade do vídeo dinamicamente de acordo com o sinal Wi-Fi.

---

## 2. Pré-Requisitos

1. **Computador Host (Windows):**
   - Windows 10 (Build 19041+) ou Windows 11 x64.
   - .NET 8 Runtime instalado (ou pacote de distribuição auto-contido).
2. **Dispositivo Cliente (Chromebook ou Tablet):**
   - Chromebook com navegador Google Chrome atualizado.
3. **Rede Local:**
   - Computador e Chromebook conectados na mesma rede local (Wi-Fi ou Ethernet). Para melhor desempenho e latência mínima, recomenda-se rede Wi-Fi de 5 GHz.

---

## 3. Instalação Rápida no Windows (1 Clique)

1. Baixe ou acesse a pasta do **SecondMonitor**.
2. Abra o PowerShell como **Administrador** e execute:
   ```powershell
   powershell.exe -ExecutionPolicy Bypass -File scripts\setup.ps1
   ```
3. O script executará automaticamente:
   - Configuração de regra no Firewall do Windows na porta 5000.
   - Ativação do Auto-Start no boot do Windows (`--autostart enable`).
   - Verificação e instalação do driver de monitor virtual IDD (Parsec VDD).
   - Criação de um atalho amigável *"Second Monitor Agent"* na sua Área de Trabalho.
   - Teste de diagnóstico pré-voo (`--check-setup`).

---

## 4. Como Conectar o Chromebook pela Primeira Vez

1. **Inicie o Agente no Windows:**
   - Dê um duplo clique no atalho da Área de Trabalho ou execute `SecondMonitor.Agent.exe`.
   - O console exibirá:
     ```text
     ==========================================================
      SecondMonitor.Agent Ready
      URLs LAN : http://192.168.1.15:5000
      PIN One-Time (expira em 10 min): 482910
      Monitor Virtual IDD: Parsec VDD (Disponível=True)
      Comandos Console: [P] Novo PIN | [R] Revogar Sessão | [I] Controle Remoto | [V] Monitor Virtual | [S] Status
     ==========================================================
     ```

2. **Abra o Navegador no Chromebook:**
   - No Google Chrome do Chromebook, acerte a barra de endereços e digite a URL indicada (ex: `http://192.168.1.15:5000`).

3. **Autenticação:**
   - Digite o **PIN de 6 dígitos** exibido no console do Windows.
   - Deixe marcada a opção **"Lembrar este Chromebook"**.
   - Clique em **Parear Dispositivo**.

4. **Inicie o Segundo Monitor:**
   - No painel de controles, selecione:
     - **Monitor:** `➕ Monitor Virtual Estendido (Parsec VDD)`.
     - **Posição:** `À Direita` ou `À Esquerda`.
     - **Resolução:** `1366 × 768` (típica de Chromebooks) ou `1920 × 1080` (Full HD).
     - **Taxa de Quadros:** `30 FPS` ou `60 FPS`.
   - Clique em **Iniciar Transmissão**.

---

## 5. Dicas de Uso no Chromebook

| Ação | Como Fazer | Benefício |
|---|---|---|
| **Tela Cheia Nativa** | Pressione a tecla <kbd>F4</kbd> (ou botão *Tela Cheia*) | Oculta a barra de abas e a prateleira do ChromeOS, transformando o Chromebook em um monitor físico limpo. |
| **Barra de Controles** | Encoste o mouse no centro da borda de cima, toque no filete ou pressione <kbd>Shift+F4</kbd> | A barra desce e se recolhe 3 s depois que o mouse sai. O alfinete a deixa sempre aberta; clicar na latência mostra o marcador sobre o vídeo. |
| **Capturar o Cursor** | Clique sobre a área de exibição do vídeo | O cursor do mouse fica preso na tela do monitor remoto (Pointer Lock) para rolagem e cliques precisos. |
| **Liberar o Cursor** | Pressione e segure <kbd>Esc</kbd> ou aperte <kbd>F4</kbd> | Libera o mouse para voltar a usar o ChromeOS local. |
| **Atalhos do Teclado** | Use <kbd>Ctrl+C</kbd>, <kbd>Ctrl+V</kbd>, setas e atalhos | Todas as teclas são encaminhadas instantaneamente para o Windows. |
| **Fixar Aba no Navegador** | Clique com botão direito na aba > *Fixar aba* | Impede que a aba seja fechada acidentalmente. |

### Gestos de toque

| Gesto | Resultado no Windows |
|---|---|
| Tocar | Clique esquerdo onde o dedo pousou |
| Tocar duas vezes rápido | Duplo clique (a segunda batida reaproveita a posição exata da primeira) |
| Segurar parado (~0,5 s) | Clique direito |
| Tocar com dois dedos | Clique direito |
| Arrastar com um dedo | Arrasto com botão esquerdo, a partir do ponto onde o dedo tocou |
| Arrastar com dois dedos | Rolagem; ao soltar rápido, a rolagem continua por inércia |
| Pinçar com dois dedos | Zoom (Ctrl + roda do mouse), ancorado onde a pinça começou |
| Segurar uma tecla | A tecla se repete, como num teclado físico |

---

## 6. Reconexão Automática Pós-Reinicialização

Graças ao recurso **"Lembrar este dispositivo"**:
- Quando o computador for reiniciado ou suspenso, você **não** precisará digitar um novo PIN.
- Basta abrir a URL no Chromebook: o sistema detecta a credencial segura criptografada com SHA-256 e reconecta automaticamente em menos de 1 segundo!
- Se desejar revogar o acesso de todos os dispositivos salvos, pressione a tecla `[R]` no console do Windows.

**Se a imagem cair no meio do uso** (Wi-Fi instável, PC travado por alguns segundos, servidor reiniciado), a página mostra "Reconectando…" e volta sozinha à mesma transmissão, sem PIN. Ela continua tentando até o PC responder. Se o servidor tiver sido reiniciado, isso depende de "Lembrar este Chromebook" estar marcado.

A página só para de tentar quando você clica em **Encerrar**, quando o acesso é revogado no PC ou quando outro aparelho (ou outra aba) assume a conexão. Para voltar, clique em **Reconectar**.

---

## 7. Comandos da Linha de Comando (CLI)

O executável `SecondMonitor.Agent.exe` suporta os seguintes parâmetros:

- `SecondMonitor.Agent.exe --autostart enable`  
  *Ativa a inicialização automática no boot do Windows (HKCU).*
- `SecondMonitor.Agent.exe --autostart disable`  
  *Desativa a inicialização automática no boot do Windows.*
- `SecondMonitor.Agent.exe --autostart status`  
  *Exibe se a inicialização automática está habilitada e qual comando está registrado.*
- `SecondMonitor.Agent.exe --minimized`  
  *Inicia o agente de forma oculta/silenciosa em segundo plano sem janela de console.*
- `SecondMonitor.Agent.exe --check-setup`  
  *Executa o diagnóstico pré-voo checando portas, firewall, driver IDD e captura gráfica.*
- `SecondMonitor.Agent.exe --port 5001`  
  *Inicia o servidor HTTP em uma porta personalizada (padrão: 5000).*

---

## 8. Comandos Interativos no Console do Windows

Quando o agente estiver em execução no modo interativo, basta pressionar as teclas correspondentes no teclado:

- **`[P]` (Novo PIN):** Gera um novo código PIN temporário de pareamento imediatamente.
- **`[R]` (Revogar Sessão):** Desconecta imediatamente o cliente ativo, limpa o token de sessão, revoga chaves salvas e desmonta o monitor virtual IDD.
- **`[I]` (Alternar Entrada):** Alterna o controle remoto entre **Ativo** (mouse/teclado liberados) e **Visualização** (somente tela, entradas desativadas).
- **`[V]` (Alternar Monitor Virtual):** Monta ou desmonta manualmente a tela virtual estendida.
- **`[S]` (Status):** Exibe estado da sessão, contadores de frames, latência WebRTC e estado do driver IDD.

---

## 9. Resolução de Problemas Comuns (Troubleshooting)

### A página não carrega no navegador do Chromebook
1. Certifique-se de que o computador com Windows e o Chromebook estão na mesma rede Wi-Fi.
2. No Windows, execute `SecondMonitor.Agent.exe --check-setup` para verificar se a regra de Firewall está ativa. Se não estiver, execute `scripts\setup.ps1` como Administrador.
3. Teste abrir no próprio Windows a URL `http://localhost:5000/api/health`.

### A tela fica preta ou não estende a área de trabalho
1. O Windows requer que o driver de monitor virtual esteja instalado para a extensão de desktop. Verifique se `Parsec VDD` está instalado executando `virtual-display\scripts\install-virtual-display.ps1`.
2. Caso o driver não esteja instalado, o agente operará no modo de espelhamento do monitor principal.

### Posso desligar a TV ou o monitor do PC durante a transmissão?
Pode. Sem nenhum monitor ligado, o Windows passa a desenhar a tela só umas 11 vezes por segundo, e a imagem ficaria lenta em qualquer aparelho. O agente percebe isso em cerca de 1 segundo e passa a transmissão para o monitor virtual, na **Resolução da transmissão** escolhida no painel (por padrão, a que melhor cabe na tela do Chromebook). Assim o texto fica em tamanho normal, sem mexer na resolução do Windows. Quando o monitor do PC é ligado de novo, a transmissão volta para ele, com a resolução dele.

Isso usa o driver `Parsec VDD`. Sem ele, o Chromebook mostra um aviso pedindo para ligar o monitor do PC.

### A conexão cai com frequência
O motivo de cada queda fica em `sessoes.log`, na pasta de registros do agente (`%LOCALAPPDATA%\SecondMonitorAgent\logs`), com a hora e a memória que o agente usava. Uma linha `[vigia] o agente ficou X s parado` indica que o PC travou, não a rede.

### O mouse parou de responder ou ficou preso
1. Pressione `Esc` no Chromebook para soltar o ponteiro do mouse.
2. Pressione `[I]` no console do Windows para reativar as entradas.
3. O sistema possui um watchdog anti-travamento que libera automaticamente todas as teclas e cliques após 10 segundos de inatividade da rede.

### A imagem engasga a cada ~20 segundos (principalmente em jogos)
Esse padrão vem do Wi-Fi, não do PC: nas medições, o Chromebook ficou sem responder por 0,5–1 s em intervalos regulares de ~20,5 s, enquanto o roteador (ligado por cabo ao PC) respondia normalmente. É o comportamento típico de varredura de redes em segundo plano ou de troca de banda/ponto de acesso do Wi-Fi.

O agente já reduz o estrago: limita o bitrate e o tamanho dos keyframes para que a rajada acumulada durante o apagão não estoure a fila do roteador, e, se o apagão causar perda, mantém a qualidade um degrau abaixo por um tempo. Para eliminar o engasgo em si:
1. Ligue o Chromebook à rede por cabo (adaptador USB-Ethernet). É a solução definitiva.
2. Use a rede de 5 GHz e fique perto do roteador (sinal forte reduz as varreduras).
3. No roteador, desative a "troca automática de banda" (*Smart Connect* / *Band Steering*) e a varredura automática de canal, ou separe as redes de 2,4 e 5 GHz com nomes diferentes.
