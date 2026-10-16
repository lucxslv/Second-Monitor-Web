# Especificação de Design — Marco 6 (M6)
# Distribuição, Auto-start, Pareamento Persistente e Experiência de Uso Final

**Data:** 16 de Outubro de 2026  
**Status:** Aprovado  
**Branch Alvo:** `feat/m6-distribution-user-experience` (a partir de `master` @ `f5e166c`)  
**Contexto de Escopo:** Escopo Técnico v1.0 — Módulo F (Configuração e Inicialização) e Etapa 6 (Distribuição e Experiência de Uso).

---

## 1. Visão Geral e Objetivos do Marco 6

O objetivo do Marco 6 é consolidar o projeto **Segundo Monitor Virtual via Navegador** em uma solução pronta para uso diário pelo usuário final. Nas etapas anteriores (M1 a M5), foram entregues:
- Transmissão WebRTC de vídeo de ultra-baixa latência com bitrate/framerate adaptativo AIMD (M1 + M5).
- Controle remoto de teclado e mouse com prevenção de teclas presas e normalização de coordenadas (M2).
- Driver de monitor virtual IDD efêmero, topologia estendida (`Left`/`Right`) e captura seletiva (M3 + M4).
- Resiliência de rede com ICE Restart em duas fases e credenciais efêmeras TURN RFC 5766 (M5).

O **Marco 6** entrega a camada operacional e de usabilidade:
1. **Inicialização Automática com o Windows (Auto-start):** Possibilidade de registrar o agente para iniciar no boot/login do usuário sem necessidade de abrir um terminal manualmente.
2. **Execução Oculta/Minimizada (`--minimized`):** Inicialização sem intrusão visual na tela, mantendo a escuta ativa para conexões do Chromebook.
3. **Pareamento Persistente ("Lembrar este Dispositivo"):** Mecanismo de chave de autorização persistente para que o Chromebook se conecte imediatamente após o boot do Windows, sem necessidade de consultar ou digitar novo PIN de 5 minutos a cada inicialização.
4. **Encerramento Limpo e Seguro (Graceful Shutdown):** Garantia absoluta de liberação de slots de monitores virtuais IDD, encerramento de sockets e reset de teclado/mouse ao fechar a aplicação, deslogar ou desligar o Windows.
5. **Diagnóstico Pré-Voo (`--check-setup`):** Verificador de ambiente que valida portas, firewall do Windows, drivers IDD instalados e suporte a captura gráfica.
6. **Scripts de Publicação e Documentação Final:** Pacote executável portátil para Windows (`win-x64`), scripts auxiliares de configuração em um clique e manual completo do usuário para operação com o Chromebook.

---

## 2. Arquitetura e Novos Componentes

```
                                  [ Windows Boot / Login ]
                                             │
                        ┌────────────────────┴────────────────────┐
                        ▼                                         ▼
            [ HKCU Run: SecondMonitor.exe ]             [ Execução Manual pelo Usuário ]
                 (com flag --minimized)                     (sem flags no terminal)
                        │                                         │
                        ▼                                         ▼
         [ WindowVisibilityController ]                 [ Console Interativo Completo ]
         (Oculta janela via ShowWindow)                 (Exibe PIN, IPs, Atalhos P/R/I/V/S)
                        │                                         │
                        └────────────────────┬────────────────────┘
                                             │
                                             ▼
                               [ SecondMonitor.Agent Core ]
                                             │
               ┌─────────────────────────────┼─────────────────────────────┐
               ▼                             ▼                             ▼
    [ IPairedDeviceStore ]       [ IAutoStartManager ]       [ GracefulShutdownCoordinator ]
    (Armazena hashes SHA-256     (Gerencia chaves de         (Trata SIGINT, CTRL_CLOSE,
     de tokens autorizados em     registro HKCU\...\Run       logoff e shutdown do Windows;
     %APPDATA%\...\devices.json)  com CLI --autostart)        desmonta VDD e reseta inputs)
               ▲
               │ (Valida Token / Emite Novo Token)
               ▼
    [ SignalingWebSocketHandler ] ◄─── (WSS / HTTP Port 5000) ───► [ Chromebook / Web Client ]
    (Suporta auth via PIN ou                                      (Salva pairedToken em
     via pairedToken persistente)                                  localStorage se opt-in)
```

---

## 3. Detalhamento dos Componentes

### 3.1. Gerenciamento de Auto-Start (`IAutoStartManager` e `WindowsRegistryAutoStartManager`)

Responsável por interagir com o Registro do Windows para registrar ou remover o executável do agente na inicialização da conta do usuário atual (sem exigir privilégios de administrador/UAC).

- **Localização no Registro:** `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`
- **Nome do Valor:** `SecondMonitorAgent`
- **Valor Configurado:** `"<CaminhoDoExecutavel>" --minimized`

#### Interface `IAutoStartManager`
```csharp
namespace SecondMonitor.Agent.Configuration;

public interface IAutoStartManager
{
    bool IsAutoStartEnabled();
    bool EnableAutoStart(string executablePath, string arguments);
    bool DisableAutoStart();
    string GetCurrentRegistrationCommand();
}
```

#### Comandos CLI Integrados no `Program.cs`
- `SecondMonitor.Agent.exe --autostart enable`: Registra o executável atual no registro HKCU com `--minimized` e exibe confirmação. Retorna código 0.
- `SecondMonitor.Agent.exe --autostart disable`: Remove a chave do registro HKCU. Retorna código 0.
- `SecondMonitor.Agent.exe --autostart status`: Exibe se a inicialização automática está habilitada ou desabilitada e o comando registrado.

---

### 3.2. Controle de Visibilidade de Janela (`WindowVisibilityController`)

Quando o agente inicia automaticamente no boot do Windows (`--minimized`), a janela de console não deve atrapalhar o usuário principal do Windows.

- **P/Invoke Win32:**
  - `GetConsoleWindow()` da `kernel32.dll`
  - `ShowWindow(IntPtr hWnd, int nCmdShow)` da `user32.dll` (`SW_HIDE = 0`, `SW_SHOW = 5`, `SW_MINIMIZE = 6`)
- **Comportamento:**
  - Se `args.Contains("--minimized", StringComparer.OrdinalIgnoreCase)`: Chama `ShowWindow(handle, SW_HIDE)`. O agente permanece executando em segundo plano.
  - Se executado sem a flag: Janela de console padrão visível, habilitando leitura de PIN e comandos de teclado (`[P]`, `[R]`, `[I]`, `[V]`, `[S]`).

---

### 3.3. Pareamento Persistente de Dispositivos (`IPairedDeviceStore`)

Permite que um Chromebook previamente autorizado reconecte sem exigir digitação de novo PIN dinâmico a cada reinicialização do Windows.

#### Modelo de Dados e Armazenamento
- **Arquivo Local:** `%APPDATA%\SecondMonitorAgent\paired_devices.json`
- **Segurança de Armazenamento:** O token bruto gerado (UUID criptográfico de 256 bits) é enviado apenas uma vez para o cliente web. O agente Windows armazena exclusivamente o hash **SHA-256** do token. Nenhum token em texto plano fica persistido no disco.
- **Estrutura do Registro:**
  ```csharp
  public sealed record PairedDeviceRecord(
      string DeviceId,
      string TokenHash,
      string DeviceName,
      DateTimeOffset CreatedAtUtc,
      DateTimeOffset LastUsedAtUtc);
  ```

#### Interface `IPairedDeviceStore`
```csharp
namespace SecondMonitor.Agent.Session;

public interface IPairedDeviceStore
{
    Task<string> RegisterDeviceAsync(string deviceName, CancellationToken ct = default);
    Task<bool> ValidateDeviceTokenAsync(string token, CancellationToken ct = default);
    Task<IReadOnlyList<PairedDeviceRecord>> ListDevicesAsync(CancellationToken ct = default);
    Task<bool> RevokeDeviceAsync(string deviceId, CancellationToken ct = default);
    Task RevokeAllDevicesAsync(CancellationToken ct = default);
}
```

#### Fluxo de Autenticação Dual (`PIN` ou `PairedToken`)
No manipulador de sinalização (`SignalingWebSocketHandler`):
1. **Cliente Web envia `auth`:**
   ```json
   {
     "type": "auth",
     "pin": "123456",
     "pairedToken": "uuid-token-salvo",
     "rememberDevice": true,
     "clientName": "Chromebook Lucas"
   }
   ```
2. **Avaliação pelo Agente:**
   - Se `pairedToken` for fornecido: O agente calcula o hash SHA-256 e valida contra `IPairedDeviceStore`. Se válido, autoriza imediatamente sem consultar PIN e atualiza `LastUsedAtUtc`.
   - Se `pairedToken` for inválido ou omitido: Valida o `pin` temporário através de `SessionManager.AuthenticateAsync(...)`.
   - Se autenticado por PIN e `rememberDevice == true`: Invoca `_pairedDeviceStore.RegisterDeviceAsync(...)` e retorna o novo `pairedToken` no envelope `auth_ack`.
3. **Revogação Total:** O comando de console `[R]` ou a chamada da API de revogação não apenas derruba a sessão ativa, mas também remove todas as chaves persistentes cadastradas no `IPairedDeviceStore`.

---

### 3.4. Encerramento Seguro e Liberação Garantida de Recursos (`GracefulShutdownCoordinator`)

Garante que o monitor virtual IDD nunca fique "preso" ou "órfão" no Windows caso o agente seja fechado via `Ctrl+C`, fechamento da janela de console, encerramento de sessão (logoff) ou desligamento do computador.

- **Pontos de Captura de Eventos:**
  1. `IHostApplicationLifetime.ApplicationStopping`: Disparado na parada controlada do ASP.NET Core Kestrel.
  2. `SetConsoleCtrlHandler` (Win32 API):
     - `CTRL_C_EVENT (0)`
     - `CTRL_BREAK_EVENT (1)`
     - `CTRL_CLOSE_EVENT (2)`
     - `CTRL_LOGOFF_EVENT (5)`
     - `CTRL_SHUTDOWN_EVENT (6)`
- **Sequência de Encerramento (Idempotente com `Interlocked.Exchange`):**
  1. Marca flag de encerramento para bloquear novas conexões.
  2. Dispara `_inputCommandChannel?.ReleaseAllPressedInputs()` para liberar qualquer tecla ou clique do mouse imediatamente no desktop do Windows.
  3. Desconecta ativamente os WebSockets de sinalização com status code `1001 (Going Away)` e mensagem informativa.
  4. Executa `_virtualDisplayController.TeardownVirtualDisplayAsync(CancellationToken.None)` de forma síncrona/bloqueante com timeout de 2 segundos, garantindo a ejeção do monitor virtual antes de sair.

---

### 3.5. Diagnóstico Pré-Voo (`AgentSetupDiagnostics`)

Disponível via CLI `SecondMonitor.Agent.exe --check-setup` e via endpoint `/api/setup-status`.

Realiza checagens automáticas e exibe relatório legível no console:
1. **Porta HTTP/WS:** Testa se a porta configurada (default 5000) está livre ou ocupada por outro processo.
2. **Firewall do Windows:** Executa verificação para constatar se há regra de entrada permitindo tráfego na porta do agente. Caso não haja, orienta a execução do comando `netsh` ou do script `setup.ps1`.
3. **Detecção de Driver IDD:** Avalia `IVirtualDisplayDriverAdapter.QueryDriverAvailability()`, reportando se o driver `Parsec VDD` ou `Custom IDD Pipe` está operacional.
4. **Captura Gráfica Primária:** Tenta inicializar temporariamente uma captura primária via `CompositeScreenCaptureFactory` para confirmar funcionamento da API DXGI / Windows Graphics Capture.

---

### 3.6. Experiência do Usuário no Cliente Web (`web-client/`)

Aprimoramentos na interface web acessada pelo Chromebook:
1. **Opção "Lembrar este dispositivo":** Checkbox discreto abaixo do campo de PIN.
2. **Auto-Reconexão com Chave Salva:** Se houver um `pairedToken` em `localStorage`, a tela de PIN é omitida e o cliente tenta autenticar automaticamente. Se o token tiver sido revogado no Windows, o cliente limpa o `localStorage` e exibe amigavelmente o formulário de PIN novamente.
3. **Banner de Desconexão / Offline:** Indicador visual claro caso o agente Windows seja encerrado ou o computador entre em suspensão/hibernação.
4. **Guia Rápido de Teclas de Atalho do Chromebook:** Modal com dicas:
   - Tecla `F4` (FullScreen no Chromebook) para imersão como monitor nativo.
   - Alternância de captura de cursor (`Pointer Lock` via clique na tela).
   - Saída de tela cheia via `Esc` longo.

---

### 3.7. Scripts de Publicação e Empacotamento

- **`scripts/publish-agent.ps1`:**
  - Compila `SecondMonitor.Agent` em modo Release para `win-x64` auto-contido ou framework-dependent.
  - Copia a pasta `web-client/public` e `web-client/src` para a pasta de saída.
  - Empacota scripts de setup e drivers IDD necessários em `dist/SecondMonitor-Windows-x64/`.
- **`scripts/setup.ps1`:**
  - Script PowerShell interativo executado no Windows que:
    1. Pergunta se deseja configurar regra de Firewall do Windows na porta 5000 (executando comando `netsh advfirewall firewall add rule`).
    2. Pergunta se deseja ativar o Auto-Start no boot do Windows (`--autostart enable`).
    3. Cria atalho amigável no Desktop para iniciar o agente.

---

## 4. Estratégia de Testes (TDD)

1. **`AutoStartManagerTests.cs`:**
   - Testar validação de caminhos e parâmetros de inicialização.
   - Testar comandos enable/disable/status com abstração de registro.
2. **`PairedDeviceStoreTests.cs`:**
   - Testar geração de token e verificação contra hash SHA-256.
   - Testar expiração / revogação individual e revogação geral.
   - Testar persistência em arquivo JSON e resiliência a arquivos inexistentes ou corrompidos.
3. **`GracefulShutdownTests.cs`:**
   - Simular encerramento de aplicação e verificar que `ReleaseAllPressedInputs` e `TeardownVirtualDisplayAsync` foram invocados com `CancellationToken.None`.
4. **`AgentSetupDiagnosticsTests.cs`:**
   - Testar cenários de diagnóstico de portas e drivers com mocks adequados.
5. **`client-unit.test.mjs`:**
   - Testar lógica de armazenamento e auto-reconexão com `pairedToken` no cliente web.

---

## 5. Critérios de Conclusão e Aceite do Marco 6

- [ ] Executável do agente suporta `--autostart enable`, `--autostart disable`, `--autostart status` e `--minimized`.
- [ ] Execução com `--minimized` inicia o serviço em segundo plano sem janela de terminal aberta.
- [ ] Suporte a token persistente de pareamento no cliente web com reconexão automática comprovada sem digitação de PIN pós-boot.
- [ ] Shutdown seguro com garantia de desmontagem de monitor virtual e reset de inputs.
- [ ] `--check-setup` funcional reportando status de portas, firewall e drivers IDD.
- [ ] Script de publicação `publish-agent.ps1` e script de configuração `setup.ps1` criados e funcionais.
- [ ] Documentação completa atualizada em `README.md` e novo guia `docs/MANUAL_USUARIO.md`.
- [ ] 100% dos testes unitários e de integração aprovados em .NET e Node.js.
