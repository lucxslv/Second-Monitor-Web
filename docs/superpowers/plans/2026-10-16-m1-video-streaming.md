# Marco 1 (M1): Transmissão Multiplataforma e Investigação de Monitor Virtual — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Construir e validar o Marco 1 (M1) do Segundo Monitor Virtual via Navegador: Agente Windows em C# / .NET com captura de tela modular, codificação e transmissão WebRTC (Agente como Ofertante SDP), sinalização WebSocket autenticada com PIN de uso único e máquina de estados explícita, cliente web para Chromebook com métricas separadas por estágio e marcador experimental de latência, além da investigação comparativa de drivers de monitor virtual (IDD).

**Architecture:** Solução modular em C# / .NET (`SecondMonitor.Agent`) hospedando servidor Kestrel (HTTP/HTTPS + WebSocket `/ws/signaling`) e pilha WebRTC (`SIPSorcery` + codificação VP8), desacoplada em 4 domínios (`Capture`, `Session`, `Networking`, `Input`) e acompanhada por um cliente web vanilla JS (`web-client/`) sem dependências de instalação no Chromebook. Tanto o Agente quanto o Cliente Web operam sobre uma máquina de estados determinística (`Disconnected`, `Authenticating`, `Authorized`, `Negotiating`, `Connected`, `Recovering`, `Revoked`, `Expired`, `Failed`) com fila de candidatos ICE pré-SDP (`PendingIceCandidateQueue`).

**Tech Stack:** C# / .NET 8+, ASP.NET Core (Kestrel, WebSockets), `SIPSorcery` / `SIPSorceryMedia.Encoders`, Windows GDI / DXGI (`System.Drawing.Common` / Direct3D11 interop), `xUnit` (testes .NET), Vanilla JavaScript ES Modules + `node:test` (testes do cliente web).

**Spec:** `docs/superpowers/specs/2026-10-16-m1-video-streaming-design.md`

## Global Constraints

- **Plataforma do Agente:** Microsoft Windows 11 Pro (x64, Build 26300); o Agente nunca deve executar loops contínuos de captura ou codificação quando não houver sessão em `Negotiating`, `Connected` ou `Recovering`.
- **Resolução e Taxa de Referência M1:** `1280 × 720` a `30 FPS` configuráveis por sessão.
- **Papel na Negociação WebRTC:** O Agente Windows é **sempre o ofertante SDP (Offerer)** e o navegador do Chromebook é **sempre o respondente SDP (Answerer)** seguindo os 7 passos da Seção 3.2 da Spec.
- **Segurança de Pareamento e Sessão:** PIN de 6 dígitos com TTL de `5 minutos` e **uso único** (invalidado imediatamente após pareamento bem-sucedido); rate-limiting por IP (backoff $2^{n-2}\text{s}$ a partir da 3ª falha, lockout de 5 min na 5ª falha) e global (`10 falhas/min` invalida preventivamente o PIN ativo); `sessionToken` CSPRNG de 256 bits validado em tempo constante em **todos** os comandos sensíveis; payload máximo WebSocket de `64 KB`; validação obrigatória de cabeçalho `Origin`.
- **Medição de Latência e Métricas:** Jamais usar $\frac{1}{2}\text{RTT}$ como latência unidirecional nem rotular métricas do M1 como latência de entrada; registrar separadamente `captureDurationMs`, `encodeDurationMs`, `rttMs`, `jitterMs`, `packetsLost`, `bitrateKbps`, `framesDecoded`, `avgDecodeTimeMs`, `renderedFps`, `framesDropped`, `agentCpuPercent` e `agentMemoryMb` em `logs/metrics-<sessionId>.jsonl`.

## Review Focus

1. **Concorrência de Reconexão / Duplo `start_session`:** Dois comandos `start_session` ou tentativas de recuperação disparadas concorrentemente para a mesma sessão devem ser serializados por exclusão mútua (`SemaphoreSlim`) e substituir/limpar recursos anteriores sem criar duas `RTCPeerConnection` ou dois loops de captura simultâneos (`Task 4`).
2. **Candidatos ICE Recebidos Antes da Descrição Remota (SDP Offer/Answer):** Candidatos ICE recebidos enquanto `IsRemoteDescriptionSet == false` devem ser enfileirados (até 64 candidatos) e drenados na exata ordem FIFO assim que `MarkRemoteDescriptionSetAndDrain()` for chamado, descartando candidatos acima do limite de 64 sem lançar exceção (`Task 3`).
3. **Ataque Distribuído ao PIN (Múltiplos IPs Distintos):** Dez tentativas incorretas de PIN originadas de 10 endereços IP diferentes dentro de 1 minuto (1 falha por IP, abaixo do lockout individual de 5 por IP) devem acionar o limite global do `AuthRateLimiter` e invalidar preventivamente o PIN ativo (`Task 2`).
4. **Interrupção Transitória (`disconnected`) vs. Falha Definitiva (`failed`):** Quando o transporte WebRTC reporta `disconnected`, a sessão deve entrar em `Recovering` por até `8 segundos` (`DisconnectGracePeriodSeconds`) e retornar a `Connected` se o transporte se recuperar a tempo, ou transicionar para `Failed` e encerrar a captura caso o prazo expire (`Task 4`).
5. **Rejeição de WebSocket Não Autorizado, `Origin` Inválida ou Payload > 64 KB:** Qualquer comando pós-autenticação (`start_session`, `webrtc_answer`, `ice_candidate`, `session_end`) sem `sessionToken` válido, vindo de `Origin` não autorizada ou excedendo `64 KB` deve ser rejeitado imediatamente sem corromper o estado do Agente (`Task 6`).

---

### Task 1: Toolchain .NET, Estrutura da Solução e Documentação Arquitetural / Investigação IDD

**Files:**
- Create: `.gitignore`
- Create: `SecondMonitor.sln`
- Create: `windows-agent/SecondMonitor.Agent/SecondMonitor.Agent.csproj`
- Create: `windows-agent/SecondMonitor.Agent/Configuration/AgentOptions.cs`
- Create: `windows-agent/SecondMonitor.Agent/Input/IInputCommandChannel.cs`
- Create: `tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj`
- Create: `tests/SecondMonitor.Agent.Tests/AgentOptionsTests.cs`
- Create: `docs/scope.md`
- Create: `docs/architecture.md`
- Create: `docs/decisions.md`
- Create: `virtual-display/README.md`

**Interfaces:**
- Consumes: Nenhuma (tarefa fundacional).
- Produces:
  - `SecondMonitor.Agent.Configuration.AgentOptions`:
    - `int HttpPort { get; set; } = 5000`
    - `string? TlsCertificatePath { get; set; }`
    - `string? TlsCertificatePassword { get; set; }`
    - `int DefaultWidth { get; set; } = 1280`
    - `int DefaultHeight { get; set; } = 720`
    - `int DefaultFps { get; set; } = 30`
    - `int PinExpirationMinutes { get; set; } = 5`
    - `int SessionTokenExpirationHours { get; set; } = 8`
    - `int DisconnectGracePeriodSeconds { get; set; } = 8`
    - `int OrphanSessionTimeoutSeconds { get; set; } = 15`
    - `int MaxWebSocketPayloadBytes { get; set; } = 65536`
    - `string IceTransportPolicy { get; set; } = "all"`
    - `List<IceServerOption> IceServers { get; set; }`
    - `string? TurnSharedSecret { get; set; }`
    - `int TurnCredentialTtlSeconds { get; set; } = 3600`
    - `List<string> AllowedOrigins { get; set; }`
    - `string MetricsLogDirectory { get; set; } = "logs"`
  - `SecondMonitor.Agent.Input.IInputCommandChannel` (contrato preparatório para o M2).

- [ ] **Step 1: Verificar/instalar `.NET SDK` e inicializar a solução e projetos**

Run:
```powershell
dotnet --list-sdks
# Caso vazio, instalar Microsoft.DotNet.SDK.8 ou 10 via winget:
winget install Microsoft.DotNet.SDK.8 --accept-package-agreements --accept-source-agreements --silent
```
Criar `SecondMonitor.sln`, `windows-agent/SecondMonitor.Agent/SecondMonitor.Agent.csproj` (Web SDK, `net8.0-windows` ou compatível com o SDK instalado, `AllowUnsafeBlocks=true`) e `tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj` (`xUnit`).

- [ ] **Step 2: Escrever o teste de configuração inicial (`AgentOptionsTests.cs`)**

```csharp
using SecondMonitor.Agent.Configuration;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public class AgentOptionsTests
{
    [Fact]
    public void DefaultOptions_ShouldMatchM1SpecificationDefaults()
    {
        var options = new AgentOptions();
        Assert.Equal(1280, options.DefaultWidth);
        Assert.Equal(720, options.DefaultHeight);
        Assert.Equal(30, options.DefaultFps);
        Assert.Equal(5, options.PinExpirationMinutes);
        Assert.Equal(8, options.DisconnectGracePeriodSeconds);
        Assert.Equal(65536, options.MaxWebSocketPayloadBytes);
        Assert.Equal("all", options.IceTransportPolicy);
    }
}
```

- [ ] **Step 3: Executar o teste para confirmar que falha antes da implementação**

Run: `dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj`
Expected: FAIL (`AgentOptions` não encontrado).

- [ ] **Step 4: Implementar `AgentOptions.cs`, `IInputCommandChannel.cs` e documentação (`docs/scope.md`, `docs/architecture.md`, `docs/decisions.md`, `virtual-display/README.md`)**

Implementar `AgentOptions` com os valores exatos da Spec e redigir `virtual-display/README.md` avaliando **Driver UMDF2 IDD próprio**, **`IddSampleDriver` (Microsoft)** e **soluções IDD open-source (`Virtual-Display-Driver` / `Parsec VDD`)** nos 7 critérios obrigatórios da Seção 8 da Spec.

- [ ] **Step 5: Executar os testes e commitar**

Run: `dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj`
Expected: PASS

```powershell
git add .gitignore SecondMonitor.sln windows-agent/ tests/ docs/ virtual-display/
git commit -m "chore(m1): scaffold solution, agent options, docs and IDD investigation"
```

---

### Task 2: Autenticação por PIN de Uso Único, Rate-Limiter (IP + Global) e Tokens de Sessão

**Files:**
- Create: `windows-agent/SecondMonitor.Agent/Session/PairingPinManager.cs`
- Create: `windows-agent/SecondMonitor.Agent/Session/AuthRateLimiter.cs`
- Create: `tests/SecondMonitor.Agent.Tests/PairingAndRateLimiterTests.cs`

**Interfaces:**
- Consumes: `SecondMonitor.Agent.Configuration.AgentOptions`
- Produces:
  - `SecondMonitor.Agent.Session.PairingPinManager`:
    - `string GenerateNewPin(DateTimeOffset nowUtc)`
    - `string? GetActivePin(DateTimeOffset nowUtc)`
    - `void InvalidateActivePin()`
    - `bool TryConsumePin(string candidatePin, DateTimeOffset nowUtc)`
  - `SecondMonitor.Agent.Session.AuthRateLimiter`:
    - `RateLimitDecision CheckPreAuth(string clientIp, DateTimeOffset nowUtc)`
    - `RateLimitOutcome RecordFailure(string clientIp, DateTimeOffset nowUtc)`
    - `void RecordSuccess(string clientIp)`
  - `SecondMonitor.Agent.Session.RateLimitDecision` (`bool IsAllowed`, `TimeSpan RetryAfter`, `string Reason`)
  - `SecondMonitor.Agent.Session.RateLimitOutcome` (`bool GlobalLimitTriggered`, `TimeSpan NextDelay`, `bool IpLockedOut`)

- [ ] **Step 1: Escrever os testes falhos em `PairingAndRateLimiterTests.cs` (incluindo o item 3 do Review Focus: ataque distribuído de 10 IPs distintos)**

```csharp
using System;
using SecondMonitor.Agent.Session;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public class PairingAndRateLimiterTests
{
    [Fact]
    public void TryConsumePin_ShouldSucceedOnce_AndInvalidatePinImmediately()
    {
        var manager = new PairingPinManager(TimeSpan.FromMinutes(5));
        var now = DateTimeOffset.UtcNow;
        var pin = manager.GenerateNewPin(now);

        Assert.Equal(6, pin.Length);
        Assert.True(manager.TryConsumePin(pin, now.AddSeconds(10)));
        Assert.False(manager.TryConsumePin(pin, now.AddSeconds(11)));
        Assert.Null(manager.GetActivePin(now.AddSeconds(12)));
    }

    [Fact]
    public void TryConsumePin_ShouldRejectExpiredPin()
    {
        var manager = new PairingPinManager(TimeSpan.FromMinutes(5));
        var now = DateTimeOffset.UtcNow;
        var pin = manager.GenerateNewPin(now);

        Assert.False(manager.TryConsumePin(pin, now.AddMinutes(5).AddSeconds(1)));
    }

    [Fact]
    public void RateLimiter_ShouldApplyProgressiveBackoff_AndLockoutIpOnFifthFailure()
    {
        var limiter = new AuthRateLimiter();
        var now = DateTimeOffset.UtcNow;
        var ip = "192.168.1.50";

        limiter.RecordFailure(ip, now);
        limiter.RecordFailure(ip, now);
        var third = limiter.RecordFailure(ip, now);
        Assert.Equal(TimeSpan.FromSeconds(2), third.NextDelay);

        var fourth = limiter.RecordFailure(ip, now.AddSeconds(3));
        Assert.Equal(TimeSpan.FromSeconds(4), fourth.NextDelay);

        var fifth = limiter.RecordFailure(ip, now.AddSeconds(8));
        Assert.True(fifth.IpLockedOut);
        var decision = limiter.CheckPreAuth(ip, now.AddSeconds(10));
        Assert.False(decision.IsAllowed);
        Assert.True(decision.RetryAfter > TimeSpan.FromMinutes(4));
    }

    [Fact]
    public void RateLimiter_ShouldTriggerGlobalLimit_WhenTenDifferentIpsFailWithinOneMinute()
    {
        var limiter = new AuthRateLimiter();
        var now = DateTimeOffset.UtcNow;
        RateLimitOutcome lastOutcome = default;

        for (int i = 1; i <= 10; i++)
        {
            lastOutcome = limiter.RecordFailure($"10.0.0.{i}", now.AddSeconds(i));
        }

        Assert.True(lastOutcome.GlobalLimitTriggered);
        var check = limiter.CheckPreAuth("10.0.0.99", now.AddSeconds(15));
        Assert.False(check.IsAllowed);
    }
}
```

- [ ] **Step 2: Executar os testes para verificar que falham**

Run: `dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --filter PairingAndRateLimiterTests`
Expected: FAIL (`PairingPinManager` e `AuthRateLimiter` não definidos).

- [ ] **Step 3: Implementar `PairingPinManager.cs` e `AuthRateLimiter.cs`**

Usar `RandomNumberGenerator.GetInt32(0, 1_000_000)` para o PIN e `CryptographicOperations.FixedTimeEquals` sobre bytes UTF-8 na comparação do PIN para evitar timing side-channels.

- [ ] **Step 4: Executar os testes para confirmar que passam**

Run: `dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --filter PairingAndRateLimiterTests`
Expected: PASS (4 passed).

- [ ] **Step 5: Commitar**

```powershell
git add windows-agent/SecondMonitor.Agent/Session/PairingPinManager.cs windows-agent/SecondMonitor.Agent/Session/AuthRateLimiter.cs tests/SecondMonitor.Agent.Tests/PairingAndRateLimiterTests.cs
git commit -m "feat(auth): add one-time pairing PIN manager and IP/global progressive rate limiter"
```

---

### Task 3: Fila de Candidatos ICE Pré-SDP e Configuração STUN/TURN com Credenciais Efêmeras

**Files:**
- Create: `windows-agent/SecondMonitor.Agent/Networking/PendingIceCandidateQueue.cs`
- Create: `windows-agent/SecondMonitor.Agent/Networking/IceServerConfigurationService.cs`
- Create: `windows-agent/SecondMonitor.Agent/Networking/SignalingMessages.cs`
- Create: `tests/SecondMonitor.Agent.Tests/PendingIceCandidateQueueTests.cs`
- Create: `tests/SecondMonitor.Agent.Tests/IceServerConfigurationTests.cs`

**Interfaces:**
- Consumes: `SecondMonitor.Agent.Configuration.AgentOptions`
- Produces:
  - `SecondMonitor.Agent.Networking.IceCandidateDto(string Candidate, string? SdpMid, int? SdpMLineIndex)`
  - `SecondMonitor.Agent.Networking.PendingIceCandidateQueue`:
    - `bool IsRemoteDescriptionSet { get; }`
    - `int Count { get; }`
    - `bool EnqueueOrReady(IceCandidateDto candidate, out IceCandidateDto? immediateCandidate)`
    - `IReadOnlyList<IceCandidateDto> MarkRemoteDescriptionSetAndDrain()`
    - `void Reset()`
  - `SecondMonitor.Agent.Networking.IceServerConfigurationService`:
    - `IReadOnlyList<IceServerDto> BuildClientIceServers(string sessionId, DateTimeOffset nowUtc)`

- [ ] **Step 1: Escrever os testes falhos em `PendingIceCandidateQueueTests.cs` e `IceServerConfigurationTests.cs` (incluindo o item 2 do Review Focus: retenção FIFO e limite de 64 candidatos)**

```csharp
using SecondMonitor.Agent.Networking;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public class PendingIceCandidateQueueTests
{
    [Fact]
    public void EnqueueOrReady_BeforeRemoteDescription_ShouldBufferInOrder_AndDrainWhenSet()
    {
        var queue = new PendingIceCandidateQueue(maxCapacity: 64);
        var c1 = new IceCandidateDto("candidate:1", "0", 0);
        var c2 = new IceCandidateDto("candidate:2", "0", 0);

        Assert.False(queue.EnqueueOrReady(c1, out var imm1));
        Assert.Null(imm1);
        Assert.False(queue.EnqueueOrReady(c2, out var imm2));
        Assert.Null(imm2);
        Assert.Equal(2, queue.Count);

        var drained = queue.MarkRemoteDescriptionSetAndDrain();
        Assert.Equal(2, drained.Count);
        Assert.Equal("candidate:1", drained[0].Candidate);
        Assert.Equal("candidate:2", drained[1].Candidate);
        Assert.Equal(0, queue.Count);

        var c3 = new IceCandidateDto("candidate:3", "0", 0);
        Assert.True(queue.EnqueueOrReady(c3, out var imm3));
        Assert.Equal("candidate:3", imm3?.Candidate);
    }

    [Fact]
    public void EnqueueOrReady_ExceedingMaxCapacity_ShouldDropExcessWithoutThrowing()
    {
        var queue = new PendingIceCandidateQueue(maxCapacity: 64);
        for (int i = 0; i < 80; i++)
        {
            queue.EnqueueOrReady(new IceCandidateDto($"candidate:{i}", "0", 0), out _);
        }

        Assert.Equal(64, queue.Count);
    }
}
```
E em `IceServerConfigurationTests.cs`: testar que quando `TurnSharedSecret` está configurado, `BuildClientIceServers` gera `username` no formato `<expiryUnixTimestamp>:<sessionId>` e `credential` em Base64 do `HMACSHA1(TurnSharedSecret, username)`.

- [ ] **Step 2: Executar os testes para verificar que falham**

Run: `dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --filter "PendingIceCandidateQueueTests|IceServerConfigurationTests"`
Expected: FAIL.

- [ ] **Step 3: Implementar `SignalingMessages.cs`, `PendingIceCandidateQueue.cs` e `IceServerConfigurationService.cs`**

Garantir sincronização thread-safe em `PendingIceCandidateQueue` (usando `lock`) e geração HMAC-SHA1 padrão RFC 5389 / `coturn` em `IceServerConfigurationService`.

- [ ] **Step 4: Executar os testes para confirmar que passam**

Run: `dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --filter "PendingIceCandidateQueueTests|IceServerConfigurationTests"`
Expected: PASS.

- [ ] **Step 5: Commitar**

```powershell
git add windows-agent/SecondMonitor.Agent/Networking/ tests/SecondMonitor.Agent.Tests/PendingIceCandidateQueueTests.cs tests/SecondMonitor.Agent.Tests/IceServerConfigurationTests.cs
git commit -m "feat(networking): add pre-SDP ICE candidate queue and ephemeral TURN credential generator"
```

---

### Task 4: Máquina de Estados da Sessão, Tolerância a `disconnected` e Exclusão Mútua (`SessionManager`)

**Files:**
- Create: `windows-agent/SecondMonitor.Agent/Session/SessionState.cs`
- Create: `windows-agent/SecondMonitor.Agent/Session/SessionContext.cs`
- Create: `windows-agent/SecondMonitor.Agent/Session/SessionManager.cs`
- Create: `tests/SecondMonitor.Agent.Tests/SessionStateMachineTests.cs`

**Interfaces:**
- Consumes: `PairingPinManager`, `AuthRateLimiter`, `AgentOptions`
- Produces:
  - `SecondMonitor.Agent.Session.SessionState` (`Disconnected`, `Authenticating`, `Authorized`, `Negotiating`, `Connected`, `Recovering`, `Revoked`, `Expired`, `Failed`)
  - `SecondMonitor.Agent.Session.SessionManager`:
    - `SessionState CurrentState { get; }`
    - `long GenerationId { get; }`
    - `bool IsCaptureAllowed { get; }`
    - `Task<AuthResult> AuthenticateAsync(string clientIp, string pin, string clientName, DateTimeOffset nowUtc)`
    - `bool ValidateToken(string? sessionToken, DateTimeOffset nowUtc)`
    - `Task<NegotiationLease> BeginNegotiationAsync(string sessionToken, int displayIndex, int width, int height, int fps, DateTimeOffset nowUtc)`
    - `Task MarkConnectedAsync(long generationId)`
    - `Task HandleTransportDisconnectedAsync(long generationId, DateTimeOffset nowUtc)`
    - `Task HandleTransportRestoredAsync(long generationId, DateTimeOffset nowUtc)`
    - `Task EvaluateRecoveryDeadlineAsync(DateTimeOffset nowUtc)`
    - `Task HandleTransportFailedAsync(long generationId, string reason)`
    - `Task RevokeSessionAsync(string reason)`
    - `Task EndSessionAsync(string sessionToken)`

- [ ] **Step 1: Escrever os testes falhos em `SessionStateMachineTests.cs` (incluindo itens 1 e 4 do Review Focus: concorrência de `BeginNegotiationAsync` e janela de tolerância de 8s para `disconnected`)**

```csharp
using System;
using System.Threading.Tasks;
using SecondMonitor.Agent.Configuration;
using SecondMonitor.Agent.Session;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public class SessionStateMachineTests
{
    [Fact]
    public async Task FullLifecycle_ShouldTransitionThroughExpectedStates_AndRespectCaptureIdleRule()
    {
        var options = new AgentOptions { DisconnectGracePeriodSeconds = 8 };
        var pinManager = new PairingPinManager(TimeSpan.FromMinutes(5));
        var rateLimiter = new AuthRateLimiter();
        var manager = new SessionManager(options, pinManager, rateLimiter);

        var now = DateTimeOffset.UtcNow;
        var pin = pinManager.GenerateNewPin(now);

        Assert.Equal(SessionState.Disconnected, manager.CurrentState);
        Assert.False(manager.IsCaptureAllowed);

        var auth = await manager.AuthenticateAsync("192.168.1.10", pin, "Chromebook", now);
        Assert.True(auth.Success);
        Assert.Equal(SessionState.Authorized, manager.CurrentState);
        Assert.False(manager.IsCaptureAllowed);

        var lease = await manager.BeginNegotiationAsync(auth.SessionToken!, 0, 1280, 720, 30, now);
        Assert.Equal(SessionState.Negotiating, manager.CurrentState);
        Assert.True(manager.IsCaptureAllowed);

        await manager.MarkConnectedAsync(lease.GenerationId);
        Assert.Equal(SessionState.Connected, manager.CurrentState);
        Assert.True(manager.IsCaptureAllowed);

        // Interrupção transitória -> Recovering -> Recuperação dentro de 8s
        await manager.HandleTransportDisconnectedAsync(lease.GenerationId, now.AddSeconds(10));
        Assert.Equal(SessionState.Recovering, manager.CurrentState);

        await manager.HandleTransportRestoredAsync(lease.GenerationId, now.AddSeconds(14));
        Assert.Equal(SessionState.Connected, manager.CurrentState);

        // Nova interrupção transitória -> expira janela de 8s -> Failed -> Disconnected
        await manager.HandleTransportDisconnectedAsync(lease.GenerationId, now.AddSeconds(20));
        await manager.EvaluateRecoveryDeadlineAsync(now.AddSeconds(29));
        Assert.Equal(SessionState.Disconnected, manager.CurrentState);
        Assert.False(manager.IsCaptureAllowed);
    }

    [Fact]
    public async Task ConcurrentBeginNegotiation_ShouldIncrementGenerationId_AndInvalidatePreviousGeneration()
    {
        var options = new AgentOptions();
        var pinManager = new PairingPinManager(TimeSpan.FromMinutes(5));
        var rateLimiter = new AuthRateLimiter();
        var manager = new SessionManager(options, pinManager, rateLimiter);
        var now = DateTimeOffset.UtcNow;
        var pin = pinManager.GenerateNewPin(now);

        var auth = await manager.AuthenticateAsync("192.168.1.10", pin, "Chromebook", now);
        var t1 = manager.BeginNegotiationAsync(auth.SessionToken!, 0, 1280, 720, 30, now);
        var t2 = manager.BeginNegotiationAsync(auth.SessionToken!, 0, 1280, 720, 30, now);

        var leases = await Task.WhenAll(t1, t2);
        Assert.NotEqual(leases[0].GenerationId, leases[1].GenerationId);
        Assert.Equal(Math.Max(leases[0].GenerationId, leases[1].GenerationId), manager.GenerationId);
    }

    [Fact]
    public async Task RevokeSession_ShouldImmediatelyInvalidateToken_AndStopCapture()
    {
        var options = new AgentOptions();
        var pinManager = new PairingPinManager(TimeSpan.FromMinutes(5));
        var rateLimiter = new AuthRateLimiter();
        var manager = new SessionManager(options, pinManager, rateLimiter);
        var now = DateTimeOffset.UtcNow;
        var pin = pinManager.GenerateNewPin(now);

        var auth = await manager.AuthenticateAsync("192.168.1.10", pin, "Chromebook", now);
        var lease = await manager.BeginNegotiationAsync(auth.SessionToken!, 0, 1280, 720, 30, now);
        await manager.MarkConnectedAsync(lease.GenerationId);

        await manager.RevokeSessionAsync("User revoked from console");
        Assert.Equal(SessionState.Disconnected, manager.CurrentState);
        Assert.False(manager.ValidateToken(auth.SessionToken, now));
        Assert.False(manager.IsCaptureAllowed);
    }
}
```

- [ ] **Step 2: Executar os testes para verificar que falham**

Run: `dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --filter SessionStateMachineTests`
Expected: FAIL.

- [ ] **Step 3: Implementar `SessionState.cs`, `SessionContext.cs` e `SessionManager.cs`**

Garantir que `AuthenticateAsync` invoque `AuthRateLimiter` e, caso `GlobalLimitTriggered == true`, chame `pinManager.InvalidateActivePin()`. Garantir que `ValidateToken` use `CryptographicOperations.FixedTimeEquals` e verifique expiração.

- [ ] **Step 4: Executar os testes para confirmar que passam**

Run: `dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --filter SessionStateMachineTests`
Expected: PASS.

- [ ] **Step 5: Commitar**

```powershell
git add windows-agent/SecondMonitor.Agent/Session/ tests/SecondMonitor.Agent.Tests/SessionStateMachineTests.cs
git commit -m "feat(session): implement explicit session state machine, recovery grace period and concurrency lock"
```

---

### Task 5: Subsistema de Captura de Tela Modular (`Capture/`) e Coletor de Métricas por Estágio (`PerformanceMetricsCollector`)

**Files:**
- Create: `windows-agent/SecondMonitor.Agent/Capture/DisplayInfo.cs`
- Create: `windows-agent/SecondMonitor.Agent/Capture/RawFrame.cs`
- Create: `windows-agent/SecondMonitor.Agent/Capture/IScreenCaptureSource.cs`
- Create: `windows-agent/SecondMonitor.Agent/Capture/GdiScreenCapture.cs`
- Create: `windows-agent/SecondMonitor.Agent/Capture/DxgiScreenCapture.cs`
- Create: `windows-agent/SecondMonitor.Agent/Capture/CompositeScreenCaptureFactory.cs`
- Create: `windows-agent/SecondMonitor.Agent/Session/PerformanceMetricsCollector.cs`
- Create: `tests/SecondMonitor.Agent.Tests/ScreenCaptureTests.cs`
- Create: `tests/SecondMonitor.Agent.Tests/MetricsCollectorTests.cs`

**Interfaces:**
- Consumes: `AgentOptions`
- Produces:
  - `SecondMonitor.Agent.Capture.DisplayInfo(int Index, string Name, int Width, int Height, int BoundsX, int BoundsY, bool IsPrimary)`
  - `SecondMonitor.Agent.Capture.RawFrame(byte[] Buffer, int DataLength, int Width, int Height, int Stride, double CaptureDurationMs, long TimestampTicks, IDisposable? Lease)`
  - `SecondMonitor.Agent.Capture.IScreenCaptureSource`:
    - `IReadOnlyList<DisplayInfo> GetAvailableDisplays()`
    - `Task StartAsync(int displayIndex, int targetWidth, int targetHeight, CancellationToken ct)`
    - `ValueTask<RawFrame?> CaptureFrameAsync(CancellationToken ct)`
    - `ValueTask StopAsync()`
  - `SecondMonitor.Agent.Session.StageMetricsSnapshot`:
    - `DateTimeOffset TimestampUtc`, `string SessionId`, `int Width`, `int Height`, `double CaptureDurationMs`, `double EncodeDurationMs`, `double EncodedFps`, `double? RttMs`, `double? JitterMs`, `long? PacketsLost`, `double? BitrateKbps`, `long? FramesDecoded`, `double? AvgDecodeTimeMs`, `double? RenderedFps`, `long? FramesDropped`, `double AgentCpuPercent`, `double AgentMemoryMb`
  - `SecondMonitor.Agent.Session.PerformanceMetricsCollector`:
    - `void RecordServerFrame(double captureDurationMs, double encodeDurationMs, int width, int height)`
    - `void UpdateClientStats(ClientMetricsPayload payload)`
    - `Task<StageMetricsSnapshot> EmitSnapshotAsync(string sessionId, CancellationToken ct)`

- [ ] **Step 1: Escrever os testes falhos em `ScreenCaptureTests.cs` e `MetricsCollectorTests.cs`**

Testar em `ScreenCaptureTests`:
1. Enumeração real dos monitores do Windows (`GetAvailableDisplays()` retorna ao menos 1 monitor com `Width > 0` e `Height > 0`).
2. Captura de um quadro redimensionado para `1280×720` (`RawFrame.Width == 1280`, `RawFrame.Height == 720`, `RawFrame.CaptureDurationMs >= 0`).
3. Chamada a `CaptureFrameAsync` antes de `StartAsync` ou após `StopAsync` retorna `null` sem executar captura (disciplina de ociosidade).
Testar em `MetricsCollectorTests`:
1. Registro separado de `CaptureDurationMs`, `EncodeDurationMs`, estatísticas de transporte, decodificação e renderização sem misturar $\frac{1}{2}\text{RTT}$ como latência ponta a ponta.
2. Gravação em arquivo JSONL no diretório de logs configurado.

- [ ] **Step 2: Executar os testes para verificar que falham**

Run: `dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --filter "ScreenCaptureTests|MetricsCollectorTests"`
Expected: FAIL.

- [ ] **Step 3: Implementar os módulos de `Capture/` e `PerformanceMetricsCollector.cs`**

Usar Win32 `EnumDisplayMonitors` / `GetMonitorInfo` + `BitBlt` / `StretchBlt` (GDI32/User32 P/Invoke + `ArrayPool<byte>`) e integração DXGI com fallback automático, garantindo compatibilidade total no Windows 11 Build 26300 sem vazamento de handles GDI (`DeleteObject`, `DeleteDC`, `ReleaseDC`).

- [ ] **Step 4: Executar os testes para confirmar que passam**

Run: `dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --filter "ScreenCaptureTests|MetricsCollectorTests"`
Expected: PASS.

- [ ] **Step 5: Commitar**

```powershell
git add windows-agent/SecondMonitor.Agent/Capture/ windows-agent/SecondMonitor.Agent/Session/PerformanceMetricsCollector.cs tests/SecondMonitor.Agent.Tests/ScreenCaptureTests.cs tests/SecondMonitor.Agent.Tests/MetricsCollectorTests.cs
git commit -m "feat(capture,metrics): add Windows screen capture with ArrayPool and staged JSONL metrics collector"
```

---

### Task 6: Sessão de Vídeo WebRTC (`SIPSorcery`) e Servidor de Sinalização WebSocket (`SignalingWebSocketHandler` + `Program.cs`)

**Files:**
- Create: `windows-agent/SecondMonitor.Agent/Networking/IVideoStreamSession.cs`
- Create: `windows-agent/SecondMonitor.Agent/Networking/SipsorceryVideoStreamSession.cs`
- Create: `windows-agent/SecondMonitor.Agent/Networking/SignalingWebSocketHandler.cs`
- Create: `windows-agent/SecondMonitor.Agent/Program.cs`
- Create: `windows-agent/SecondMonitor.Agent/appsettings.json`
- Create: `tests/SecondMonitor.Agent.Tests/SignalingProtocolValidationTests.cs`

**Interfaces:**
- Consumes: `SessionManager`, `PendingIceCandidateQueue`, `IceServerConfigurationService`, `IScreenCaptureSource`, `PerformanceMetricsCollector`, `AgentOptions`
- Produces:
  - `SecondMonitor.Agent.Networking.IVideoStreamSession`:
    - `event Action<IceCandidateDto>? OnLocalIceCandidate`
    - `event Action<string>? OnConnectionStateChanged`
    - `Task<string> InitializeAndCreateOfferAsync(int displayIndex, int width, int height, int fps, IReadOnlyList<IceServerDto> iceServers, string iceTransportPolicy, CancellationToken ct)`
    - `Task ApplyRemoteAnswerAsync(string sdpAnswer, CancellationToken ct)`
    - `Task AddRemoteIceCandidateAsync(IceCandidateDto candidate, CancellationToken ct)`
    - `IAsyncDisposable` (para parar captura e fechar `RTCPeerConnection` imediatamente)
  - `SecondMonitor.Agent.Networking.SignalingWebSocketHandler`:
    - `bool IsOriginAllowed(string? originHeader, string hostHeader)`
    - `Task<SignalingResponseEnvelope> ProcessMessageAsync(string clientIp, string rawJson, CancellationToken ct)`

- [ ] **Step 1: Escrever os testes falhos em `SignalingProtocolValidationTests.cs` (incluindo o item 5 do Review Focus: rejeição de comandos sem token, payload > 64 KB, JSON inválido, `Origin` não autorizada e fluxo completo de 7 passos com Agente como Ofertante)**

```csharp
using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SecondMonitor.Agent.Configuration;
using SecondMonitor.Agent.Networking;
using SecondMonitor.Agent.Session;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public class SignalingProtocolValidationTests
{
    [Fact]
    public async Task SensitiveCommands_WithoutValidSessionToken_ShouldBeRejectedWithUnauthorized()
    {
        var handler = CreateTestHandler(out _);
        var raw = """{"type":"start_session","sessionToken":"invalid-token","displayIndex":0,"width":1280,"height":720,"fps":30}""";

        var response = await handler.ProcessMessageAsync("192.168.1.20", raw, CancellationToken.None);
        Assert.Equal("error", response.Type);
        Assert.Equal("UNAUTHORIZED", response.ErrorCode);
        Assert.True(response.ShouldCloseConnection);
    }

    [Fact]
    public async Task PayloadExceeding64Kb_ShouldBeRejectedImmediately()
    {
        var handler = CreateTestHandler(out _);
        var oversized = new string('A', 65537);

        var response = await handler.ProcessMessageAsync("192.168.1.20", oversized, CancellationToken.None);
        Assert.Equal("error", response.Type);
        Assert.Equal("PAYLOAD_TOO_LARGE", response.ErrorCode);
        Assert.True(response.ShouldCloseConnection);
    }

    [Fact]
    public void IsOriginAllowed_ShouldRejectUntrustedCrossOrigin()
    {
        var handler = CreateTestHandler(out _);
        Assert.True(handler.IsOriginAllowed("http://192.168.1.10:5000", "192.168.1.10:5000"));
        Assert.False(handler.IsOriginAllowed("https://malicious.example.com", "192.168.1.10:5000"));
    }

    [Fact]
    public async Task SevenStepSignalingFlow_ShouldEmitOfferFromAgent_AndDrainEarlyIceCandidatesAfterAnswer()
    {
        var handler = CreateTestHandler(out var pinManager);
        var pin = pinManager.GenerateNewPin(DateTimeOffset.UtcNow);

        // 1 & 2: Auth
        var authRes = await handler.ProcessMessageAsync("192.168.1.20",
            $$"""{"type":"auth_request","pin":"{{pin}}","clientName":"Chromebook"}""", CancellationToken.None);
        Assert.Equal("auth_response", authRes.Type);
        Assert.NotNull(authRes.SessionToken);

        // 3 & 4: Start session -> Agent creates Offer
        var startRes = await handler.ProcessMessageAsync("192.168.1.20",
            $$"""{"type":"start_session","sessionToken":"{{authRes.SessionToken}}","displayIndex":0,"width":1280,"height":720,"fps":30}""",
            CancellationToken.None);
        Assert.Equal("webrtc_offer", startRes.Type);
        Assert.Contains("v=0", startRes.Sdp);

        // 6a: Early ICE candidate arrives BEFORE SDP Answer -> queued
        var iceEarlyRes = await handler.ProcessMessageAsync("192.168.1.20",
            $$"""{"type":"ice_candidate","sessionToken":"{{authRes.SessionToken}}","candidate":"candidate:1 1 UDP 2130706431 192.168.1.20 50000 typ host","sdpMid":"0","sdpMLineIndex":0}""",
            CancellationToken.None);
        Assert.Equal("ice_ack", iceEarlyRes.Type);
        Assert.True(iceEarlyRes.Queued);

        // 5: SDP Answer arrives -> applies remote description & drains queued ICE candidates
        var answerRes = await handler.ProcessMessageAsync("192.168.1.20",
            $$"""{"type":"webrtc_answer","sessionToken":"{{authRes.SessionToken}}","sdp":"v=0\r\no=- 0 0 IN IP4 127.0.0.1\r\ns=-\r\nt=0 0\r\n"}""",
            CancellationToken.None);
        Assert.Equal("answer_ack", answerRes.Type);
        Assert.Equal(1, answerRes.DrainedIceCandidatesCount);
    }
}
```

- [ ] **Step 2: Executar os testes para verificar que falham**

Run: `dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj --filter SignalingProtocolValidationTests`
Expected: FAIL.

- [ ] **Step 3: Adicionar pacotes NuGet (`SIPSorcery`, `SIPSorceryMedia.Encoders`) e implementar `SipsorceryVideoStreamSession.cs`, `SignalingWebSocketHandler.cs` e `Program.cs`**

Em `SipsorceryVideoStreamSession.cs`:
- Configurar `RTCPeerConnection` com `RTCConfiguration` contendo `iceServers` e `X_BindAddress` / `iceTransportPolicy` (`RTCIceTransportPolicy.relay` quando configurado `"relay"`, ou `RTCIceTransportPolicy.all`).
- Usar `VideoEncoderEndPoint` (`SIPSorceryMedia.Encoders`) para codificar os quadros `BGR`/`BGRA` capturados de `IScreenCaptureSource` em VP8 na frequência alvo (`30 FPS`), registrando `captureDurationMs` e `encodeDurationMs` em `PerformanceMetricsCollector`.
Em `Program.cs`:
- Servir os arquivos estáticos de `web-client/public` e `web-client/src`, expor `/ws/signaling`, `/api/health` e comandos de controle interativo no console (`[P]` gerar novo PIN, `[R]` revogar sessão ativa, `[S]` exibir status/métricas).

- [ ] **Step 4: Executar os testes para confirmar que passam**

Run: `dotnet test tests/SecondMonitor.Agent.Tests/SecondMonitor.Agent.Tests.csproj`
Expected: PASS.

- [ ] **Step 5: Commitar**

```powershell
git add windows-agent/ tests/SecondMonitor.Agent.Tests/SignalingProtocolValidationTests.cs
git commit -m "feat(webrtc,signaling): implement SIPSorcery offerer session and authenticated WebSocket signaling"
```

---

### Task 7: Cliente Web para Chromebook (`web-client/`) e Marcador Experimental de Latência (`latency-stamp.html`)

**Files:**
- Create: `web-client/public/index.html`
- Create: `web-client/public/styles.css`
- Create: `web-client/public/latency-stamp.html`
- Create: `web-client/src/state-machine.js`
- Create: `web-client/src/ice-queue.js`
- Create: `web-client/src/signaling-client.js`
- Create: `web-client/src/webrtc-receiver.js`
- Create: `web-client/src/metrics-collector.js`
- Create: `web-client/src/app.js`
- Create: `web-client/tests/client-unit.test.mjs`

**Interfaces:**
- Consumes: Protocolo JSON `/ws/signaling` do Agente Windows.
- Produces:
  - `ClientStateMachine` (`state-machine.js`): mesmas transições determinísticas do Agente (`Disconnected`, `Authenticating`, `Authorized`, `Negotiating`, `Connected`, `Recovering`, `Revoked`, `Expired`, `Failed`).
  - `PendingIceQueue` (`ice-queue.js`): `enqueueOrReady(candidate)`, `markRemoteDescriptionSetAndDrain()`, `reset()`.
  - `MetricsCollector` (`metrics-collector.js`): extrai de `RTCPeerConnection.getStats()` separadamente `rttMs`, `jitterMs`, `packetsLost`, `bitrateKbps`, `framesDecoded`, `avgDecodeTimeMs`, `renderedFps`, `framesDropped`.
  - `/latency-stamp.html`: marcador visual com timestamp em milissegundos, contador de frames e barra de fase cíclica para medição experimental ponta a ponta.

- [ ] **Step 1: Escrever os testes unitários do cliente web em `web-client/tests/client-unit.test.mjs`**

Testar com `node --test`:
1. `PendingIceQueue` retém candidatos antes do SDP Offer ser aplicado e drena na ordem exata após `markRemoteDescriptionSetAndDrain()`.
2. `ClientStateMachine` segue `Disconnected -> Authenticating -> Authorized -> Negotiating -> Connected -> Recovering -> Connected` e transiciona para `Disconnected` após `Revoked` ou `Failed`.
3. `MetricsCollector.parseRtcStats(report)` separa corretamente métricas de transporte (`rttMs`, `jitterMs`), decodificação (`avgDecodeTimeMs`) e renderização (`renderedFps`) sem usar $\frac{1}{2}\text{RTT}$ como latência unidirecional.

- [ ] **Step 2: Executar `node --test` para verificar que falha**

Run: `node --test web-client/tests/client-unit.test.mjs`
Expected: FAIL (módulos não encontrados).

- [ ] **Step 3: Implementar os módulos JS (`state-machine.js`, `ice-queue.js`, `signaling-client.js`, `webrtc-receiver.js`, `metrics-collector.js`, `app.js`) e páginas (`index.html`, `styles.css`, `latency-stamp.html`)**

Garantir que o cliente web:
- Permita inserir o PIN de 6 dígitos, selecionar o monitor do Windows, a resolução (`1280×720` padrão), o FPS (`30` padrão) e alternar modo tela cheia.
- Aplique a oferta SDP do Agente (`setRemoteDescription`), drene a fila ICE, envie `webrtc_answer`, exiba o `<video autoplay playsinline>` e apresente o HUD das 6 categorias de métricas em tempo real.
- Trate `disconnected` entrando em `Recovering` (aguardando recuperação) e permita encerrar a sessão ou reconectar sem recarregar a página.

- [ ] **Step 4: Executar `node --test` para confirmar que passa**

Run: `node --test web-client/tests/client-unit.test.mjs`
Expected: PASS.

- [ ] **Step 5: Commitar**

```powershell
git add web-client/
git commit -m "feat(web-client): add Chromebook web client, ICE queue, staged metrics HUD and visual latency stamp"
```

---

### Task 8: Bateria de Validação dos 7 Testes de Aceitação do M1 e Documentação de Execução (`README.md`)

**Files:**
- Create: `tests/SecondMonitor.Agent.Tests/M1AcceptanceIntegrationTests.cs`
- Create: `README.md`

**Interfaces:**
- Consumes: Todos os módulos do Agente Windows e do Cliente Web.
- Produces:
  - Testes automatizados de integração ponta a ponta (`WebApplicationFactory` / Kestrel real em loopback) validando os cenários T1–T7 do M1.
  - `README.md` com instruções completas de execução em LAN, configuração de STUN/TURN e túneis para redes diferentes, uso do marcador visual de latência e resultados medidos dos testes do M1.

- [ ] **Step 1: Escrever os testes de integração dos critérios de aceitação do M1 em `M1AcceptanceIntegrationTests.cs`**

Cobrir:
- **Teste 1 & 2 (Captura, Sinalização e Desempenho):** Sobe o servidor real, autentica com PIN, negocia sessão WebRTC `1280×720 @ 30 FPS`, captura quadros reais do Windows e verifica geração do arquivo `logs/metrics-<sessionId>.jsonl` com resolução, FPS, tempos de captura/codificação e uso de CPU/RAM.
- **Teste 3 (Rede local - Múltiplas Sessões):** Inicia uma sessão, encerra (`session_end`), gera novo PIN e inicia segunda sessão limpa sem reiniciar o Agente.
- **Teste 4 (Redes diferentes - Configuração STUN/TURN e modo `relay`):** Valida negociação com `iceTransportPolicy: "relay"` e credenciais TURN temporárias geradas pelo Agente.
- **Teste 5 (Segurança):** Verifica rejeição de PIN reutilizado (uso único), bloqueio após 5 falhas por IP, rejeição de comandos sem token e interrupção imediata ao chamar `RevokeSessionAsync`.
- **Teste 7 (Recuperação):** Simula `disconnected` transitório (recuperando dentro da janela) e queda abrupta do cliente seguida de nova sessão sem reiniciar o Agente.

- [ ] **Step 2: Executar a suíte completa de testes (.NET + Node.js)**

Run:
```powershell
dotnet test SecondMonitor.sln --logger "console;verbosity=detailed"
node --test web-client/tests/client-unit.test.mjs
```
Expected: PASS em 100% dos testes unitários e de integração.

- [ ] **Step 3: Escrever `README.md` detalhando arquitetura, execução, configuração LAN/WAN (STUN/TURN/Túneis), método experimental de latência e relatório de validação dos 7 testes do M1**

Documentar com precisão técnica todos os comandos, configurações de `appsettings.json`, limitações conhecidas e métricas reais coletadas no ambiente Windows 11 Build 26300.

- [ ] **Step 4: Commitar versão final do M1**

```powershell
git add tests/SecondMonitor.Agent.Tests/M1AcceptanceIntegrationTests.cs README.md
git commit -m "test(m1): add end-to-end M1 acceptance tests and complete project documentation"
```
