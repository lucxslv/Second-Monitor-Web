using SecondMonitor.Agent.Capture;
using SecondMonitor.Agent.Configuration;
using SecondMonitor.Agent.Input;
using SecondMonitor.Agent.Session;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public sealed class InputCommandChannelTests
{
    private sealed class FakeScreenCaptureSource : IScreenCaptureSource
    {
        public IReadOnlyList<DisplayInfo> Displays { get; set; } =
        [
            new DisplayInfo(0, @"\\.\DISPLAY1", 1920, 1080, 0, 0, true),
            new DisplayInfo(1, @"\\.\DISPLAY2", 1280, 720, 1920, 0, false),
        ];

        public int GetAvailableDisplaysCallCount { get; private set; }
        public bool IsRunning => false;
        public IReadOnlyList<DisplayInfo> GetAvailableDisplays()
        {
            GetAvailableDisplaysCallCount++;
            return Displays;
        }
        public Task StartAsync(int displayIndex, int targetWidth, int targetHeight, CancellationToken ct) => Task.CompletedTask;
        public ValueTask<RawFrame?> CaptureFrameAsync(CancellationToken ct) => ValueTask.FromResult<RawFrame?>(null);
        public ValueTask StopAsync() => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void Dispose() { }
    }

    private sealed class RecordingInputSender : ILowLevelInputSender
    {
        public List<(int AbsX, int AbsY)> MouseMoves { get; } = [];
        public List<(int PixelX, int PixelY, int AbsX, int AbsY)> MouseMovesWithPixels { get; } = [];
        public List<(MouseButton Button, bool IsDown)> MouseButtons { get; } = [];
        public List<(int DeltaX, int DeltaY)> MouseWheels { get; } = [];
        public List<(int DeltaX, int DeltaY)> RelativeMoves { get; } = [];
        public List<(ushort Vk, bool IsExtended, bool IsDown)> Keys { get; } = [];

        public VirtualDesktopBounds VirtualDesktop { get; set; } = new(0, 0, 3200, 1080);

        public VirtualDesktopBounds GetVirtualDesktopBounds() => VirtualDesktop;

        public void SendMouseMove(int absoluteVirtualX, int absoluteVirtualY) =>
            MouseMoves.Add((absoluteVirtualX, absoluteVirtualY));

        public void SendMouseMove(int pixelX, int pixelY, int absoluteVirtualX, int absoluteVirtualY)
        {
            MouseMovesWithPixels.Add((pixelX, pixelY, absoluteVirtualX, absoluteVirtualY));
            MouseMoves.Add((absoluteVirtualX, absoluteVirtualY));
        }

        public void SendMouseButton(MouseButton button, bool isDown) =>
            MouseButtons.Add((button, isDown));

        public void SendMouseWheel(int deltaX, int deltaY) =>
            MouseWheels.Add((deltaX, deltaY));

        public void SendMouseMoveRelative(int deltaX, int deltaY) =>
            RelativeMoves.Add((deltaX, deltaY));

        public void SendKey(ushort virtualKey, bool isExtended, bool isDown) =>
            Keys.Add((virtualKey, isExtended, isDown));
    }

    private static async Task<(SessionManager SessionManager, string Token, DateTimeOffset Now)> CreateConnectedSessionAsync(
        AgentOptions options,
        int displayIndex = 1,
        int width = 1280,
        int height = 720)
    {
        var now = DateTimeOffset.UtcNow;
        var pinManager = new PairingPinManager(TimeSpan.FromMinutes(options.PinExpirationMinutes));
        var rateLimiter = new AuthRateLimiter();
        var sessionManager = new SessionManager(options, pinManager, rateLimiter);

        string pin = pinManager.GenerateNewPin(now);
        var auth = await sessionManager.AuthenticateAsync("192.168.1.50", pin, "Chromebook", now);
        var lease = await sessionManager.BeginNegotiationAsync(auth.SessionToken!, displayIndex, width, height, 30, now);
        await sessionManager.MarkConnectedAsync(lease.GenerationId);

        return (sessionManager, auth.SessionToken!, now);
    }

    [Fact]
    public async Task MouseMove_WhenAnotherMonitorBecomesPrimary_UsesTheNewBoundsAtOnce()
    {
        var options = new AgentOptions();
        var (sessionManager, token, now) = await CreateConnectedSessionAsync(options, displayIndex: 1);
        var capture = new FakeScreenCaptureSource();
        var sender = new RecordingInputSender();
        using var channel = new InputCommandChannel(options, sessionManager, capture, sender, new PressedInputStateTracker());
        InputCommandDto Center() => new() { SessionToken = token, Action = "mouse_move", NormX = 0, NormY = 0 };

        channel.ProcessCommand(Center(), now);
        Assert.Equal((1920, 0), (sender.MouseMovesWithPixels[^1].PixelX, sender.MouseMovesWithPixels[^1].PixelY));

        // DISPLAY2 vira o principal: passa à origem e a DISPLAY1 vai para a esquerda.
        capture.Displays =
        [
            new DisplayInfo(0, @"\\.\DISPLAY1", 1920, 1080, -1920, 0, false),
            new DisplayInfo(1, @"\\.\DISPLAY2", 1280, 720, 0, 0, true),
        ];
        sender.VirtualDesktop = new(-1920, 0, 3200, 1080);
        channel.ProcessCommand(Center(), now.AddMilliseconds(5));

        Assert.Equal((0, 0), (sender.MouseMovesWithPixels[^1].PixelX, sender.MouseMovesWithPixels[^1].PixelY));
    }

    [Fact]
    public async Task MouseMove_WhileTheSessionMonitorIsOff_GoesToThePrimaryAndComesBack()
    {
        var tv = new DisplayInfo(0, @"\\.\DISPLAY1", 1920, 1080, 0, 0, true);
        var virtualDisplay = new DisplayInfo(0, @"\\.\DISPLAY9", 1920, 1080, 0, 0, true);
        var options = new AgentOptions();
        var now = DateTimeOffset.UtcNow;
        var pins = new PairingPinManager(TimeSpan.FromMinutes(5));
        var sessionManager = new SessionManager(options, pins, new AuthRateLimiter());
        var capture = new FakeScreenCaptureSource { Displays = [tv, new DisplayInfo(1, @"\\.\DISPLAY2", 1280, 720, 1920, 0, false)] };
        var sender = new RecordingInputSender();
        using var channel = new InputCommandChannel(options, sessionManager, capture, sender, new PressedInputStateTracker());
        var auth = await sessionManager.AuthenticateAsync("192.168.1.50", pins.GenerateNewPin(now), "Chromebook", now);
        var lease = await sessionManager.BeginNegotiationAsync(auth.SessionToken!, 1, 1280, 720, 30, now);
        await sessionManager.MarkConnectedAsync(lease.GenerationId);

        (int X, int Y) Move(IReadOnlyList<DisplayInfo> displays, int seconds)
        {
            capture.Displays = displays;
            channel.ProcessCommand(new InputCommandDto { SessionToken = auth.SessionToken!, Action = "mouse_move", NormX = 0.5, NormY = 0.5 }, now.AddSeconds(seconds));
            return (sender.MouseMovesWithPixels[^1].PixelX, sender.MouseMovesWithPixels[^1].PixelY);
        }

        // A sessão é da DISPLAY2, que sai antes mesmo do primeiro movimento: o
        // índice 1 passa a ser de outro monitor, e não pode valer por ele.
        var other = new DisplayInfo(1, @"\\.\DISPLAY3", 1280, 720, -1280, 0, false);
        Assert.Equal((960, 540), Move([tv, other], 2));
        Assert.Equal((960, 540), Move([virtualDisplay], 4));
        Assert.Equal((2560, 360), Move([tv, other, new DisplayInfo(2, @"\\.\DISPLAY2", 1280, 720, 1920, 0, false)], 6));
    }

    [Fact]
    public async Task MouseMove_WhenIndicesShift_KeepsFollowingTheSameMonitor()
    {
        var options = new AgentOptions();
        var (sessionManager, token, now) = await CreateConnectedSessionAsync(options, displayIndex: 1);
        var capture = new FakeScreenCaptureSource();
        var sender = new RecordingInputSender();
        using var channel = new InputCommandChannel(options, sessionManager, capture, sender, new PressedInputStateTracker());
        InputCommandDto Corner() => new() { SessionToken = token, Action = "mouse_move", NormX = 0, NormY = 0 };
        channel.ProcessCommand(Corner(), now);

        // Um monitor novo entra no meio da lista e fica com o índice 1.
        capture.Displays =
        [
            new DisplayInfo(0, @"\\.\DISPLAY1", 1920, 1080, 0, 0, true),
            new DisplayInfo(1, @"\\.\DISPLAY5", 800, 600, 3200, 0, false),
            new DisplayInfo(2, @"\\.\DISPLAY2", 1280, 720, 1920, 0, false),
        ];
        sender.VirtualDesktop = new(0, 0, 4000, 1080);
        channel.ProcessCommand(Corner(), now.AddMilliseconds(5));

        Assert.Equal(1920, sender.MouseMovesWithPixels[^1].PixelX);
    }

    [Fact]
    public async Task ProcessCommand_WhenUnauthorizedOrNotConnected_RejectsWithoutInjecting()
    {
        var options = new AgentOptions();
        var (sessionManager, token, now) = await CreateConnectedSessionAsync(options);
        var capture = new FakeScreenCaptureSource();
        var sender = new RecordingInputSender();
        using var channel = new InputCommandChannel(options, sessionManager, capture, sender, new PressedInputStateTracker());

        var badTokenResult = channel.ProcessCommand(new InputCommandDto
        {
            SessionToken = "wrong-token",
            Action = "mouse_move",
            NormX = 0.5,
            NormY = 0.5,
        }, now);

        Assert.False(badTokenResult.Accepted);
        Assert.Equal("UNAUTHORIZED", badTokenResult.StatusCode);
        Assert.Empty(sender.MouseMoves);

        await sessionManager.RevokeSessionAsync("test revoke");

        var disconnectedResult = channel.ProcessCommand(new InputCommandDto
        {
            SessionToken = token,
            Action = "mouse_move",
            NormX = 0.5,
            NormY = 0.5,
        }, now);

        Assert.False(disconnectedResult.Accepted);
        Assert.Equal("UNAUTHORIZED", disconnectedResult.StatusCode);
        Assert.Empty(sender.MouseMoves);
    }

    [Fact]
    public async Task ProcessCommand_OnSessionDisconnectOrDisable_AutomaticallyReleasesAllHeldInputs()
    {
        var options = new AgentOptions();
        var (sessionManager, token, now) = await CreateConnectedSessionAsync(options, displayIndex: 1);
        var capture = new FakeScreenCaptureSource();
        var sender = new RecordingInputSender();
        var tracker = new PressedInputStateTracker();
        using var channel = new InputCommandChannel(options, sessionManager, capture, sender, tracker);

        // Hold ShiftLeft, KeyW, and Left mouse button (Review Focus #2)
        Assert.True(channel.ProcessCommand(new InputCommandDto
        {
            SessionToken = token,
            Action = "key_down",
            Code = "ShiftLeft",
        }, now).Accepted);

        Assert.True(channel.ProcessCommand(new InputCommandDto
        {
            SessionToken = token,
            Action = "key_down",
            Code = "KeyW",
        }, now).Accepted);

        Assert.True(channel.ProcessCommand(new InputCommandDto
        {
            SessionToken = token,
            Action = "mouse_down",
            Button = "left",
            NormX = 0.25,
            NormY = 0.25,
        }, now).Accepted);

        Assert.Equal(2, tracker.PressedKeys.Count);
        Assert.Single(tracker.PressedMouseButtons);

        // Transition session to Recovering -> must immediately release all 3 inputs
        await sessionManager.HandleTransportDisconnectedAsync(sessionManager.GenerationId, now.AddSeconds(1));

        Assert.Empty(tracker.PressedKeys);
        Assert.Empty(tracker.PressedMouseButtons);
        Assert.Contains((MouseButton.Left, false), sender.MouseButtons);
        Assert.Contains(((ushort)0xA0, false, false), sender.Keys);
        Assert.Contains(((ushort)0x57, false, false), sender.Keys);
    }

    [Fact]
    public async Task ProcessCommand_RateLimiterUnderFlood_BlocksExcessDownMoveButPreservesMouseUpAndKeyUp()
    {
        var options = new AgentOptions { MaxInputCommandsPerSecond = 5 };
        var (sessionManager, token, now) = await CreateConnectedSessionAsync(options);
        var capture = new FakeScreenCaptureSource();
        var sender = new RecordingInputSender();
        var tracker = new PressedInputStateTracker();
        using var channel = new InputCommandChannel(options, sessionManager, capture, sender, tracker);

        // 1: key_down KeyA
        Assert.True(channel.ProcessCommand(new InputCommandDto
        {
            SessionToken = token,
            Action = "key_down",
            Code = "KeyA",
        }, now).Accepted);

        // 2: mouse_down left
        Assert.True(channel.ProcessCommand(new InputCommandDto
        {
            SessionToken = token,
            Action = "mouse_down",
            Button = "left",
            NormX = 0.5,
            NormY = 0.5,
        }, now).Accepted);

        // 3, 4, 5: mouse_move (reaches limit of 5 commands/sec)
        for (int i = 0; i < 3; i++)
        {
            var moveRes = channel.ProcessCommand(new InputCommandDto
            {
                SessionToken = token,
                Action = "mouse_move",
                NormX = 0.5,
                NormY = 0.5,
            }, now.AddMilliseconds(10 * (i + 1)));
            Assert.True(moveRes.Accepted);
        }

        // 6th non-release command in same second -> RATE_LIMITED
        var floodMove = channel.ProcessCommand(new InputCommandDto
        {
            SessionToken = token,
            Action = "mouse_move",
            NormX = 0.6,
            NormY = 0.6,
        }, now.AddMilliseconds(50));

        Assert.False(floodMove.Accepted);
        Assert.Equal("RATE_LIMITED", floodMove.StatusCode);

        // Review Focus #3: mouse_up and key_up MUST still pass even while rate-limited!
        var mouseUpRes = channel.ProcessCommand(new InputCommandDto
        {
            SessionToken = token,
            Action = "mouse_up",
            Button = "left",
        }, now.AddMilliseconds(60));
        Assert.True(mouseUpRes.Accepted);
        Assert.Equal("OK", mouseUpRes.StatusCode);

        var keyUpRes = channel.ProcessCommand(new InputCommandDto
        {
            SessionToken = token,
            Action = "key_up",
            Code = "KeyA",
        }, now.AddMilliseconds(70));
        Assert.True(keyUpRes.Accepted);
        Assert.Equal("OK", keyUpRes.StatusCode);

        Assert.Empty(tracker.PressedKeys);
        Assert.Empty(tracker.PressedMouseButtons);
    }

    [Fact]
    public async Task ProcessCommand_WhenWinPressedAndKeyLSent_BlocksWinLWithoutLeavingWinStuck()
    {
        var options = new AgentOptions();
        var (sessionManager, token, now) = await CreateConnectedSessionAsync(options);
        var capture = new FakeScreenCaptureSource();
        var sender = new RecordingInputSender();
        var tracker = new PressedInputStateTracker();
        using var channel = new InputCommandChannel(options, sessionManager, capture, sender, tracker);

        // Press MetaLeft (Win)
        var winDown = channel.ProcessCommand(new InputCommandDto
        {
            SessionToken = token,
            Action = "key_down",
            Code = "MetaLeft",
        }, now);
        Assert.True(winDown.Accepted);

        // Attempt KeyL while MetaLeft is held (Review Focus #4)
        var keyLDown = channel.ProcessCommand(new InputCommandDto
        {
            SessionToken = token,
            Action = "key_down",
            Code = "KeyL",
        }, now.AddMilliseconds(20));

        Assert.False(keyLDown.Accepted);
        Assert.Equal("BLOCKED_SHORTCUT", keyLDown.StatusCode);
        Assert.DoesNotContain(sender.Keys, k => k.Vk == 0x4C);

        // Release MetaLeft cleanly
        var winUp = channel.ProcessCommand(new InputCommandDto
        {
            SessionToken = token,
            Action = "key_up",
            Code = "MetaLeft",
        }, now.AddMilliseconds(40));
        Assert.True(winUp.Accepted);
        Assert.Empty(tracker.PressedKeys);
    }

    [Fact]
    public async Task ConsoleCommandI_TogglesInputChannelAndReleasesHeldKeysWhenDisabled()
    {
        var options = new AgentOptions();
        var (sessionManager, token, now) = await CreateConnectedSessionAsync(options);
        var pinManager = new PairingPinManager(TimeSpan.FromMinutes(options.PinExpirationMinutes));
        var capture = new FakeScreenCaptureSource();
        var sender = new RecordingInputSender();
        var tracker = new PressedInputStateTracker();
        using var channel = new InputCommandChannel(options, sessionManager, capture, sender, tracker);
        var consoleProcessor = new AgentConsoleCommandProcessor(pinManager, sessionManager, channel);

        // Hold KeyA
        channel.ProcessCommand(new InputCommandDto
        {
            SessionToken = token,
            Action = "key_down",
            Code = "KeyA",
        }, now);
        Assert.Single(tracker.PressedKeys);

        // Press [I] in console -> disables input and releases KeyA
        string msg1 = await consoleProcessor.ExecuteCommandAsync('I');
        Assert.False(channel.IsEnabled);
        Assert.Empty(tracker.PressedKeys);
        Assert.Contains("Somente Visualização", msg1);

        // Input while disabled returns INPUT_DISABLED
        var disabledRes = channel.ProcessCommand(new InputCommandDto
        {
            SessionToken = token,
            Action = "mouse_move",
            NormX = 0.5,
            NormY = 0.5,
        }, now.AddMilliseconds(50));
        Assert.False(disabledRes.Accepted);
        Assert.Equal("INPUT_DISABLED", disabledRes.StatusCode);

        // Press [I] again -> re-enables input
        string msg2 = await consoleProcessor.ExecuteCommandAsync('I');
        Assert.True(channel.IsEnabled);
        Assert.Contains("Controle Ativo", msg2);
    }

    [Fact]
    public async Task ProcessCommand_MouseUpWithInvalidCoordinates_StillReleasesMouseButtonAndCachesDisplayEnumeration()
    {
        var options = new AgentOptions();
        var (sessionManager, token, now) = await CreateConnectedSessionAsync(options);
        var capture = new FakeScreenCaptureSource();
        var sender = new RecordingInputSender();
        var tracker = new PressedInputStateTracker();
        using var channel = new InputCommandChannel(options, sessionManager, capture, sender, tracker);

        // 1. Hold left mouse button
        Assert.True(channel.ProcessCommand(new InputCommandDto
        {
            SessionToken = token,
            Action = "mouse_down",
            Button = "left",
            NormX = 0.5,
            NormY = 0.5,
        }, now).Accepted);
        Assert.Single(tracker.PressedMouseButtons);

        // 2. [I2] Send 20 mouse_move events within 200ms -> GetAvailableDisplays should be cached (called only once)
        for (int i = 0; i < 20; i++)
        {
            Assert.True(channel.ProcessCommand(new InputCommandDto
            {
                SessionToken = token,
                Action = "mouse_move",
                NormX = 0.5,
                NormY = 0.5,
            }, now.AddMilliseconds(5 * (i + 1))).Accepted);
        }
        Assert.Equal(1, capture.GetAvailableDisplaysCallCount);

        // 3. [I1] Send mouse_up with NaN coordinates -> MUST still release the left mouse button!
        var mouseUpResult = channel.ProcessCommand(new InputCommandDto
        {
            SessionToken = token,
            Action = "mouse_up",
            Button = "left",
            NormX = double.NaN,
            NormY = double.NaN,
        }, now.AddMilliseconds(200));

        Assert.True(mouseUpResult.Accepted);
        Assert.Empty(tracker.PressedMouseButtons);
        Assert.Contains((MouseButton.Left, false), sender.MouseButtons);
    }

    [Fact]
    public async Task ProcessCommand_MouseMove_InvokesLowLevelSenderWithAccuratePixelCoordinates()
    {
        var options = new AgentOptions();
        var (sessionManager, token, now) = await CreateConnectedSessionAsync(options, displayIndex: 1);
        var capture = new FakeScreenCaptureSource();
        var sender = new RecordingInputSender();
        var tracker = new PressedInputStateTracker();
        using var channel = new InputCommandChannel(options, sessionManager, capture, sender, tracker);

        // Fake display 1: BoundsX=1920, BoundsY=0, Width=1280, Height=720
        // NormX=0.5 -> localX=640 -> PixelX=1920+640=2560
        // NormY=0.5 -> localY=360 -> PixelY=0+360=360
        var res = channel.ProcessCommand(new InputCommandDto
        {
            SessionToken = token,
            Action = "mouse_move",
            NormX = 0.5,
            NormY = 0.5,
        }, now);

        Assert.True(res.Accepted);
        Assert.Single(sender.MouseMovesWithPixels);
        var move = sender.MouseMovesWithPixels[0];
        Assert.Equal(2560, move.PixelX);
        Assert.Equal(360, move.PixelY);
    }

    [Fact]
    public async Task ProcessCommand_At1366Wide_RightEdgeOfVideoReachesTheLastColumnOfTheScreen()
    {
        // 1366x768 é o padrão do Chromebook. O encoder envia 1360 de largura,
        // mas a captura reduz a tela INTEIRA para esse tamanho (antes cortava
        // os 6 px da direita): a borda direita do vídeo é a borda da tela.
        var options = new AgentOptions();
        var (sessionManager, token, now) = await CreateConnectedSessionAsync(options, displayIndex: 0, width: 1366, height: 768);
        var capture = new FakeScreenCaptureSource();
        var sender = new RecordingInputSender();
        using var channel = new InputCommandChannel(options, sessionManager, capture, sender, new PressedInputStateTracker());

        Assert.True(channel.ProcessCommand(new InputCommandDto
        {
            SessionToken = token,
            Action = "mouse_move",
            NormX = 1.0,
            NormY = 1.0,
        }, now).Accepted);

        // Display 0: 1920x1080 em (0,0): última coluna e última linha.
        var move = Assert.Single(sender.MouseMovesWithPixels);
        Assert.Equal(1919, move.PixelX);
        Assert.Equal(1079, move.PixelY);
    }

    [Theory]
    [InlineData(1366, 1360)]
    [InlineData(1280, 1280)]
    [InlineData(1600, 1600)]
    [InlineData(1920, 1920)]
    [InlineData(200, 320)]
    public void VideoFrameGeometry_AlignEncodeWidth_MatchesEncoderAndNeverReportsMoreThanCaptured(int width, int expected)
    {
        // Tamanho da 1.0.3 (alinha para baixo). Completar para cima congelava
        // o vídeo no Chromebook. A captura é reduzida para esse tamanho.
        int encoded = SecondMonitor.Agent.Streaming.VideoFrameGeometry.AlignEncodeWidth(width);
        Assert.Equal(expected, encoded);
        Assert.Equal(0, encoded % 16);
        Assert.True(encoded <= Math.Max(width, 320));
    }

    [Theory]
    // Mesma proporção: a tela inteira do cliente.
    [InlineData(1366, 768, 1920, 1080, 1366, 768)]
    [InlineData(1920, 1080, 1920, 1080, 1920, 1080)]
    // Cliente 3:2 vendo monitor 16:9: largura toda, altura na proporção da origem (sem achatar).
    [InlineData(1858, 1238, 1920, 1080, 1858, 1044)]
    // Cliente 16:9 vendo monitor 16:10: altura toda, largura proporcional.
    [InlineData(1366, 768, 1920, 1200, 1228, 768)]
    // Nunca amplia além da origem.
    [InlineData(2560, 1440, 1920, 1080, 1920, 1080)]
    // Sem geometria da origem: o tamanho pedido.
    [InlineData(1366, 768, 0, 0, 1366, 768)]
    public void VideoFrameGeometry_FitToSource_KeepsSourceAspectInsideClientScreen(
        int reqW, int reqH, int srcW, int srcH, int expectedW, int expectedH)
    {
        var (w, h) = SecondMonitor.Agent.Streaming.VideoFrameGeometry.FitToSource(reqW, reqH, srcW, srcH);
        Assert.Equal((expectedW, expectedH), (w, h));
    }

    [Fact]
    public async Task ProcessCommand_MouseMoveRelative_SendsDeltaWithoutTouchingAbsolutePosition()
    {
        // Modo jogo: o cursor do Chromebook está travado; a câmera do jogo
        // precisa do deslocamento cru (Raw Input), não de uma posição.
        var options = new AgentOptions();
        var (sessionManager, token, now) = await CreateConnectedSessionAsync(options, displayIndex: 0);
        var sender = new RecordingInputSender();
        using var channel = new InputCommandChannel(options, sessionManager, new FakeScreenCaptureSource(), sender, new PressedInputStateTracker());

        Assert.True(channel.ProcessCommand(new InputCommandDto
        {
            SessionToken = token,
            Action = "mouse_move_relative",
            DeltaX = 12,
            DeltaY = -7,
        }, now).Accepted);
        Assert.True(channel.ProcessCommand(new InputCommandDto
        {
            SessionToken = token,
            Action = "mouse_move_relative",
            DeltaX = 999_999,
            DeltaY = 0,
        }, now).Accepted);

        Assert.Equal(new List<(int, int)> { (12, -7), (4000, 0) }, sender.RelativeMoves);
        Assert.Empty(sender.MouseMoves);
    }

    [Fact]
    public async Task ProcessCommand_MouseDownWithoutCoordinates_ClicksWhereTheCursorIs()
    {
        // Com o cursor travado o clique vem sem posição: não pode mexer a mira.
        var options = new AgentOptions();
        var (sessionManager, token, now) = await CreateConnectedSessionAsync(options, displayIndex: 0);
        var sender = new RecordingInputSender();
        using var channel = new InputCommandChannel(options, sessionManager, new FakeScreenCaptureSource(), sender, new PressedInputStateTracker());

        Assert.True(channel.ProcessCommand(new InputCommandDto { SessionToken = token, Action = "mouse_down", Button = "left" }, now).Accepted);
        Assert.True(channel.ProcessCommand(new InputCommandDto { SessionToken = token, Action = "mouse_up", Button = "left" }, now).Accepted);

        Assert.Equal(new List<(MouseButton, bool)> { (MouseButton.Left, true), (MouseButton.Left, false) }, sender.MouseButtons);
        Assert.Empty(sender.MouseMoves);
    }
}
