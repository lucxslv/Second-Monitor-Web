using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SecondMonitor.Agent.Capture;
using SecondMonitor.Agent.Configuration;
using SecondMonitor.Agent.Input;
using SecondMonitor.Agent.Networking;
using SecondMonitor.Agent.Session;
using SecondMonitor.Agent.Streaming;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public sealed class LongevityStressTests
{
    private sealed class MockLowLevelInputSender : ILowLevelInputSender
    {
        public VirtualDesktopBounds GetVirtualDesktopBounds() => new(0, 0, 1920, 1080);
        public void SendMouseMove(int absoluteVirtualX, int absoluteVirtualY) { }
        public void SendMouseButton(MouseButton button, bool isDown) { }
        public void SendMouseWheel(int deltaX, int deltaY) { }
        public void SendKey(ushort virtualKey, bool isExtended, bool isDown) { }
    }

    [Fact]
    public async Task ThirtyMinuteSimulatedLongevity_VerifiesMemoryStabilityAndCompleteIceRecovery()
    {
        // Configurações do teste de 30 minutos em modo simulado acelerado
        var options = new AgentOptions
        {
            DisconnectGracePeriodSeconds = 8,
            SessionTokenExpirationHours = 8
        };

        var pinManager = new PairingPinManager(TimeSpan.FromMinutes(60));
        var rateLimiter = new AuthRateLimiter();
        var sessionManager = new SessionManager(options, pinManager, rateLimiter);
        var captureSource = new CompositeScreenCaptureFactory().CreateCaptureSource();
        var inputSender = new MockLowLevelInputSender();
        var pressedTracker = new PressedInputStateTracker();
        var inputChannel = new InputCommandChannel(options, sessionManager, captureSource, inputSender, pressedTracker);

        var qualityController = new AdaptiveQualityController();
        var coordinator = new IceRestartCoordinator(
            sessionManager,
            Options.Create(options),
            NullLogger<IceRestartCoordinator>.Instance,
            phase1DurationMs: 100);

        string pin = pinManager.GenerateNewPin(DateTimeOffset.UtcNow);
        DateTimeOffset virtualTime = DateTimeOffset.UtcNow;
        var auth = await sessionManager.AuthenticateAsync("127.0.0.1", pin, "Chromebook-Stress", virtualTime);
        Assert.NotNull(auth.SessionToken);

        var lease = await sessionManager.BeginNegotiationAsync(auth.SessionToken, 0, 1280, 720, 30, virtualTime);
        Assert.NotNull(lease);

        await sessionManager.MarkConnectedAsync(lease.GenerationId);
        Assert.Equal(SessionState.Connected, sessionManager.CurrentState);

        // Coleta de linha de base de memória após inicialização completa
        GC.Collect(2, GCCollectionMode.Forced, true);
        GC.WaitForPendingFinalizers();
        long baselineMemoryBytes = GC.GetTotalMemory(true);

        int totalSimulatedMinutes = 30;
        int networkDropsAttempted = 0;
        int networkDropsRecovered = 0;

        for (int minute = 1; minute <= totalSimulatedMinutes; minute++)
        {
            virtualTime = virtualTime.AddMinutes(1);

            // Simula 60 segundos de tráfego contínuo por minuto
            for (int sec = 0; sec < 60; sec++)
            {
                // Telemetria de vídeo e adaptação de qualidade
                qualityController.ProcessMetricsSample(new ClientMetricsSample(
                    RttMs: 25 + (sec % 10),
                    JitterMs: 3.0,
                    PacketsLost: 0,
                    PacketsReceived: (minute * 60 + sec) * 30,
                    FramesDecoded: (minute * 60 + sec) * 30,
                    FramesDropped: 0,
                    RenderedFps: 30,
                    AvgDecodeTimeMs: 2.5));

                // Entrada de mouse e teclado
                if (sec % 5 == 0)
                {
                    inputChannel.ProcessCommand(new InputCommandDto
                    {
                        Action = "mouse_move",
                        NormX = 0.1 + (sec / 100.0),
                        NormY = 0.2 + (sec / 100.0)
                    }, virtualTime);
                }
            }

            // Injeta falha de rede transitória a cada 5 minutos (minutos 5, 10, 15, 20, 25, 30)
            if (minute % 5 == 0)
            {
                networkDropsAttempted++;

                // 1. Desconexão transitória
                await coordinator.NotifyConnectionStateChangedAsync("disconnected", CancellationToken.None);
                Assert.Equal(SessionState.Recovering, sessionManager.CurrentState);
                Assert.True(coordinator.IsRecovering);

                // Durante o estado de recuperação, simula entradas que não devem travar
                inputChannel.ProcessCommand(new InputCommandDto
                {
                    Action = "key_down",
                    Code = "KeyA"
                }, virtualTime);

                // 2. Reconexão bem-sucedida após 3 segundos simulados
                virtualTime = virtualTime.AddSeconds(3);
                await coordinator.NotifyConnectionStateChangedAsync("connected", CancellationToken.None);

                Assert.Equal(SessionState.Connected, sessionManager.CurrentState);
                Assert.False(coordinator.IsRecovering);
                networkDropsRecovered++;

                // Conexão limpa os estados pressionados
                inputChannel.ReleaseAllPressedInputs();
                Assert.Empty(pressedTracker.PressedKeys);
            }

            // Avalia expiração de sessão do SessionManager
            await sessionManager.EvaluateRecoveryDeadlineAsync(virtualTime);
            Assert.Equal(SessionState.Connected, sessionManager.CurrentState);
        }

        // Validação de Resiliência
        Assert.Equal(6, networkDropsAttempted);
        Assert.Equal(6, networkDropsRecovered);
        Assert.Equal(100.0, (networkDropsRecovered * 100.0) / networkDropsAttempted);

        // Validação de Prevenção contra Teclas Presas
        inputChannel.ReleaseAllPressedInputs();
        Assert.Empty(pressedTracker.PressedKeys);
        Assert.Empty(pressedTracker.PressedMouseButtons);

        // Validação de Vazamento de Memória: Delta de RAM deve ser inferior a 50 MB
        GC.Collect(2, GCCollectionMode.Forced, true);
        GC.WaitForPendingFinalizers();
        long finalMemoryBytes = GC.GetTotalMemory(true);
        long deltaBytes = finalMemoryBytes - baselineMemoryBytes;
        double deltaMb = deltaBytes / (1024.0 * 1024.0);

        // Delta de memória após 30 minutos virtuais deve ser bem menor que 50 MB (tipicamente < 5 MB)
        Assert.True(deltaMb < 50.0, $"Crescimento de memória excessivo: {deltaMb:F2} MB (limite: 50 MB)");
    }
}
