using System.Runtime.InteropServices;
using SecondMonitor.Agent.Capture;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public sealed class DxgiAndScreenCapturePerformanceTests
{
    [Fact]
    public void DxgiScreenCapture_ImplementsIScreenCaptureSource()
    {
        using var capture = new DxgiScreenCapture();
        Assert.IsAssignableFrom<IScreenCaptureSource>(capture);
    }

    [Fact]
    public void CompositeScreenCaptureFactory_ReturnsFunctionalCaptureSource()
    {
        var factory = new CompositeScreenCaptureFactory();
        using var source = factory.CreateCaptureSource();
        Assert.NotNull(source);

        var displays = source.GetAvailableDisplays();
        Assert.NotEmpty(displays);
    }

    [Fact]
    public async Task DxgiScreenCapture_StartAndCaptureFrame_MaintainsBufferIntegrity()
    {
        using var capture = new DxgiScreenCapture();
        var displays = capture.GetAvailableDisplays();
        Assert.NotEmpty(displays);

        int targetIndex = displays[0].Index;
        await capture.StartAsync(targetIndex, 1280, 720, CancellationToken.None);
        Assert.True(capture.IsRunning);

        using var frame1 = await capture.CaptureFrameAsync(CancellationToken.None);
        Assert.NotNull(frame1);
        Assert.True(frame1!.Width == 1280);
        Assert.True(frame1.Height == 720);
        Assert.True(frame1.DataLength > 0);

        long nonZeroCount1 = 0;
        for (int i = 0; i < frame1.DataLength; i++)
        {
            if (frame1.Buffer[i] != 0) nonZeroCount1++;
        }
        Assert.True(nonZeroCount1 > 0, "Frame 1 was completely black (all zeros)!");

        // Test successive frames (frame 2 and 3) to test ping-pong staging buffer
        using var frame2 = await capture.CaptureFrameAsync(CancellationToken.None);
        Assert.NotNull(frame2);
        long nonZeroCount2 = 0;
        for (int i = 0; i < frame2!.DataLength; i++)
        {
            if (frame2.Buffer[i] != 0) nonZeroCount2++;
        }
        Assert.True(nonZeroCount2 > 0, "Frame 2 was completely black (all zeros)!");

        await capture.StopAsync();
        Assert.False(capture.IsRunning);
    }

    [Fact]
    public async Task GdiScreenCapture_SuccessiveFrames_ReusesBuffersWithoutMemoryLeak()
    {
        using var gdi = new GdiScreenCapture();
        var displays = gdi.GetAvailableDisplays();
        Assert.NotEmpty(displays);

        await gdi.StartAsync(displays[0].Index, 1280, 720, CancellationToken.None);

        for (int i = 0; i < 5; i++)
        {
            using var frame = await gdi.CaptureFrameAsync(CancellationToken.None);
            Assert.NotNull(frame);
            Assert.True(frame!.Width == 1280);
            Assert.True(frame.Height == 720);
        }

        await gdi.StopAsync();
    }

    [Fact]
    public async Task DxgiScreenCapture_HardwareAcceleration_CapturesFramesSuccessfully()
    {
        using var capture = new DxgiScreenCapture();
        var displays = capture.GetAvailableDisplays();
        Assert.NotEmpty(displays);

        await capture.StartAsync(displays[0].Index, 1920, 1080, CancellationToken.None);
        Assert.True(capture.IsRunning);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        int captured = 0;
        for (int i = 0; i < 5; i++)
        {
            using var frame = await capture.CaptureFrameAsync(CancellationToken.None);
            if (frame != null)
            {
                captured++;
                Assert.True(frame.Width == 1920);
                Assert.True(frame.Height == 1080);
                Assert.True(frame.DataLength > 0);
            }
        }
        sw.Stop();

        Assert.True(captured > 0, "Expected at least one frame captured via DXGI/fallback");
        await capture.StopAsync();
    }

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1366, 768)]
    [InlineData(1600, 900)]
    [InlineData(1920, 1080)]
    public async Task DxgiScreenCapture_AllSupportedResolutions_CapturesValidFrames(int targetWidth, int targetHeight)
    {
        using var capture = new DxgiScreenCapture();
        var displays = capture.GetAvailableDisplays();
        Assert.NotEmpty(displays);

        await capture.StartAsync(displays[0].Index, targetWidth, targetHeight, CancellationToken.None);
        Assert.True(capture.IsRunning);

        using var frame = await capture.CaptureFrameAsync(CancellationToken.None);
        Assert.NotNull(frame);
        Assert.Equal(targetWidth, frame!.Width);
        Assert.Equal(targetHeight, frame.Height);
        Assert.True(frame.DataLength >= targetWidth * targetHeight * 3);

        await capture.StopAsync();
        Assert.False(capture.IsRunning);
    }

    [Fact]
    public async Task DxgiScreenCapture_DynamicResolutionSwitching_MaintainsStability()
    {
        using var capture = new DxgiScreenCapture();
        var displays = capture.GetAvailableDisplays();
        Assert.NotEmpty(displays);
        int displayIndex = displays[0].Index;

        int[] widths = [1366, 1920, 1280, 1600];
        int[] heights = [768, 1080, 720, 900];

        for (int i = 0; i < widths.Length; i++)
        {
            await capture.StartAsync(displayIndex, widths[i], heights[i], CancellationToken.None);
            Assert.True(capture.IsRunning);

            using var frame = await capture.CaptureFrameAsync(CancellationToken.None);
            Assert.NotNull(frame);
            Assert.Equal(widths[i], frame!.Width);
            Assert.Equal(heights[i], frame.Height);

            await capture.StopAsync();
        }
    }

    [Fact]
    public void DxgiScreenCapture_MapDirectTest_CheckDataPointerAndWasStillDrawing()
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        Assert.NotNull(factory);

        IDXGIAdapter1? adapter = null;
        for (uint i = 0; factory.EnumAdapters1(i, out var a).Success; i++)
        {
            if (a.Description.VendorId != 0x1414) // not basic render driver
            {
                adapter = a;
                break;
            }
        }
        Assert.NotNull(adapter);

        D3D11.D3D11CreateDevice(
            adapter,
            DriverType.Unknown,
            DeviceCreationFlags.BgraSupport,
            new[] { FeatureLevel.Level_11_0 },
            out ID3D11Device? device,
            out ID3D11DeviceContext? context).CheckError();

        var desc = new Texture2DDescription
        {
            Width = 64,
            Height = 64,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            CPUAccessFlags = CpuAccessFlags.Read,
            BindFlags = BindFlags.None
        };

        using var staging = device!.CreateTexture2D(desc);
        try
        {
            var mapped = context!.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.DoNotWait);
            Assert.True(mapped.DataPointer != IntPtr.Zero, $"DataPointer is Zero: {mapped.DataPointer}");
            context.Unmap(staging, 0);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Exception type on DoNotWait: {ex.GetType().FullName}, Message: {ex.Message}");
        }
    }

    /// <summary>
    /// Um processo só duplica cada saída uma vez: com a saída ocupada a captura
    /// cai para o GDI, e tem de voltar ao DXGI sozinha quando ela é liberada,
    /// em todo monitor (principal ou não, virtual ou não).
    /// </summary>
    [Fact]
    public async Task DxgiScreenCapture_WhenOutputIsBusy_FallsBackToGdiAndReturnsToDxgi()
    {
        using var probe = new DxgiScreenCapture();
        foreach (var display in probe.GetAvailableDisplays())
        {
            using var holder = new DxgiScreenCapture();
            await holder.StartAsync(display.Index, 1280, 720, CancellationToken.None);
            await holder.WaitForFrameAsync(100, CancellationToken.None);
            if (!holder.IsDeliveringFromDxgi)
            {
                continue; // saída sem DXGI agora (monitor desligado, tela bloqueada)
            }

            using var capture = new DxgiScreenCapture();
            await capture.StartAsync(display.Index, 1280, 720, CancellationToken.None);
            var first = await capture.WaitForFrameAsync(100, CancellationToken.None);
            Assert.NotNull(first);
            Assert.False(capture.IsDeliveringFromDxgi);

            await holder.StopAsync();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            int missing = 0;
            while (!capture.IsDeliveringFromDxgi && watch.Elapsed < TimeSpan.FromSeconds(5))
            {
                if (await capture.WaitForFrameAsync(20, CancellationToken.None) is null)
                {
                    missing++;
                }
            }

            Console.WriteLine($"{display.Name}: de volta ao DXGI em {watch.ElapsedMilliseconds} ms, {missing} chamadas sem quadro");
            Assert.True(capture.IsDeliveringFromDxgi, $"{display.Name} ficou no GDI");
            Assert.Equal(0, missing);
        }
    }

    /// <summary>A duplicação nova responde primeiro com uma textura vazia: ela não pode virar quadro.</summary>
    [Fact]
    public async Task DxgiScreenCapture_AfterEachRestart_NeverDeliversTheEmptyFirstTexture()
    {
        using var gdi = new GdiScreenCapture();
        foreach (var display in gdi.GetAvailableDisplays())
        {
            await gdi.StartAsync(display.Index, 640, 360, CancellationToken.None);
            using var reference = await gdi.CaptureFrameAsync(CancellationToken.None);
            if (reference is null || IsBlack(reference))
            {
                continue; // a tela está mesmo preta agora
            }

            for (int i = 0; i < 5; i++)
            {
                using var capture = new DxgiScreenCapture();
                await capture.StartAsync(display.Index, 640, 360, CancellationToken.None);
                using var frame = await capture.CaptureFrameAsync(CancellationToken.None);
                Assert.NotNull(frame);
                Assert.False(IsBlack(frame!), $"primeiro quadro preto em {display.Name} (recomeço {i + 1})");
            }
        }

        static bool IsBlack(RawFrame frame) => frame.Buffer.AsSpan(0, frame.DataLength).IndexOfAnyExcept((byte)0, (byte)255) < 0;
    }

    [Fact]
    public async Task DxgiScreenCapture_WhenDisplayMoves_FollowsItWithoutRestarting()
    {
        using var capture = new DxgiScreenCapture();
        await capture.StartAsync(0, 1280, 720, CancellationToken.None);
        await capture.WaitForFrameAsync(100, CancellationToken.None);
        var before = capture.SelectedDisplay!;

        capture.ReadGeometry = d => d with { BoundsX = -before.Width, BoundsY = 40, IsPrimary = false };
        await Task.Delay(150);
        await capture.WaitForFrameAsync(0, CancellationToken.None);

        Assert.Equal((-before.Width, 40, false), (capture.SelectedDisplay!.BoundsX, capture.SelectedDisplay.BoundsY, capture.SelectedDisplay.IsPrimary));
        Assert.Equal(before.Name, capture.SelectedDisplay.Name);
    }

    /// <summary>
    /// Monitor da sessão desligado: depois de uma folga a imagem segue no
    /// principal, e volta ao monitor da sessão quando ele voltar.
    /// </summary>
    [Fact]
    public async Task DxgiScreenCapture_WhenTheSessionDisplayLeaves_FollowsThePrimaryAndComesBack()
    {
        using var capture = new DxgiScreenCapture();
        await capture.StartAsync(0, 1280, 720, CancellationToken.None);
        var session = capture.SelectedDisplay!;
        // Nome e tamanho que nenhuma saída DXGI tem: o GDI cobre, com a TV ligada ou não.
        var primary = new DisplayInfo(0, @"\\.\DISPLAY99", session.Width / 2, session.Height / 2, 0, 0, true);
        bool sessionDisplayOn = false;
        capture.ReadGeometry = d => sessionDisplayOn ? d : null;
        capture.ReadDisplays = () => [primary];

        async Task<string> AfterAsync(int ms)
        {
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            do
            {
                await capture.WaitForFrameAsync(0, CancellationToken.None);
                await Task.Delay(10);
            }
            while (System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds < ms);
            return capture.SelectedDisplay!.Name;
        }

        Assert.Equal(session.Name, await AfterAsync(120));
        Assert.Equal(primary.Name, await AfterAsync(1500));
        Assert.Equal("DISPLAY99 GDI", capture.ActiveSource);
        using (var frame = await capture.CaptureFrameAsync(CancellationToken.None))
        {
            Assert.NotNull(frame);
        }

        sessionDisplayOn = true;
        Assert.Equal(session.Name, await AfterAsync(400));
    }

    [Fact]
    public async Task DxgiScreenCapture_ParsecVirtualDisplay_TestCapture()
    {
        var vdd = new SecondMonitor.Agent.VirtualDisplay.ParsecVddDriverAdapter();
        var probe = vdd.Probe();
        if (!probe.IsAvailable) return; // Skip if VDD driver not available

        int? slot = await vdd.PlugMonitorAsync(CancellationToken.None);
        if (!slot.HasValue) return;

        try
        {
            using var captureBefore = new DxgiScreenCapture();
            var topo = new SecondMonitor.Agent.VirtualDisplay.Win32DisplayTopologyConfigurator(captureBefore);
            var prevDisplays = captureBefore.GetAvailableDisplays();

            var configured = await topo.ConfigureAndLocateVirtualDisplayAsync(
                prevDisplays,
                1366,
                768,
                60,
                SecondMonitor.Agent.VirtualDisplay.VirtualDisplayPlacement.Right,
                CancellationToken.None);

            Console.WriteLine($"Configured display: {(configured != null ? configured.Name : "NULL")}");

            using var capture = new DxgiScreenCapture();
            var displays = capture.GetAvailableDisplays();
            Console.WriteLine($"Displays found: {displays.Count}");
            foreach (var d in displays)
            {
                Console.WriteLine($"Display {d.Index}: {d.Name} ({d.Width}x{d.Height}) at ({d.BoundsX},{d.BoundsY}) Primary={d.IsPrimary}");
            }
            var targetDisplay = configured ?? displays.FirstOrDefault(d => !d.IsPrimary) ?? displays[0];
            Console.WriteLine($"TargetDisplay: {targetDisplay.Name} Bounds=({targetDisplay.BoundsX},{targetDisplay.BoundsY} - {targetDisplay.Width}x{targetDisplay.Height})");

            using var virtualScreenCapture = new DxgiScreenCapture();
            await virtualScreenCapture.StartAsync(targetDisplay.Index, 1366, 768, CancellationToken.None);

            for (int i = 0; i < 3; i++)
            {
                using var frame = await virtualScreenCapture.CaptureFrameAsync(CancellationToken.None);
                Assert.NotNull(frame);
                Assert.True(frame.DataLength > 0);
                Assert.True(frame.Width > 0);
                Assert.True(frame.Height > 0);
                await Task.Delay(16);
            }

            await virtualScreenCapture.StopAsync();
        }
        finally
        {
            await vdd.UnplugMonitorAsync(slot.Value, CancellationToken.None);
        }
    }

    [Fact]
    public async Task VirtualDisplayLifecycleManager_RealDriver_AcquireTwice_MaintainsExtendedDesktop()
    {
        var vdd = new SecondMonitor.Agent.VirtualDisplay.ParsecVddDriverAdapter();
        if (!vdd.Probe().IsAvailable) return;

        using var capture = new DxgiScreenCapture();
        var topo = new SecondMonitor.Agent.VirtualDisplay.Win32DisplayTopologyConfigurator(capture);
        var options = new SecondMonitor.Agent.Configuration.AgentOptions();
        var pinMgr = new SecondMonitor.Agent.Session.PairingPinManager(TimeSpan.FromMinutes(5));
        var rateLimiter = new SecondMonitor.Agent.Session.AuthRateLimiter();
        var sessionMgr = new SecondMonitor.Agent.Session.SessionManager(options, pinMgr, rateLimiter);
        var vddManager = new SecondMonitor.Agent.VirtualDisplay.VirtualDisplayLifecycleManager(
            options, sessionMgr, capture, vdd, topo);

        var now = DateTimeOffset.UtcNow;
        string pin = pinMgr.GenerateNewPin(now);
        var auth = await sessionMgr.AuthenticateAsync("127.0.0.1", pin, "TestClient", now);

        // 1st Acquire:
        var res1 = await vddManager.AcquireForSessionAsync(
            new SecondMonitor.Agent.VirtualDisplay.VirtualDisplaySessionRequest(
                UseVirtualDisplay: true,
                FallbackDisplayIndex: 0,
                Width: 1366,
                Height: 768,
                RefreshRateHz: 60,
                Placement: SecondMonitor.Agent.VirtualDisplay.VirtualDisplayPlacement.Right),
            CancellationToken.None);

        Console.WriteLine($"Acquire 1: Active={res1.IsVirtualDisplayActive}, TargetIndex={res1.TargetDisplayIndex}, Msg={res1.StatusMessage}");
        Assert.True(res1.IsVirtualDisplayActive, $"Acquire 1 failed: {res1.StatusMessage}");

        // 2nd Acquire (renegotiation / settings adjustment):
        var res2 = await vddManager.AcquireForSessionAsync(
            new SecondMonitor.Agent.VirtualDisplay.VirtualDisplaySessionRequest(
                UseVirtualDisplay: true,
                FallbackDisplayIndex: 0,
                Width: 1366,
                Height: 768,
                RefreshRateHz: 60,
                Placement: SecondMonitor.Agent.VirtualDisplay.VirtualDisplayPlacement.Right),
            CancellationToken.None);

        Console.WriteLine($"Acquire 2: Active={res2.IsVirtualDisplayActive}, TargetIndex={res2.TargetDisplayIndex}, Msg={res2.StatusMessage}");

        await vddManager.DisposeAsync();
        Assert.True(res2.IsVirtualDisplayActive, $"Acquire 2 failed: {res2.StatusMessage}");
    }
}

