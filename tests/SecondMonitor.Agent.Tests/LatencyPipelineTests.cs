using System.Runtime.InteropServices;
using SecondMonitor.Agent.Capture;
using SecondMonitor.Agent.Input;
using SecondMonitor.Agent.Networking;
using SecondMonitor.Agent.Session;
using SecondMonitor.Agent.Streaming;
using Xunit;

namespace SecondMonitor.Agent.Tests;

/// <summary>
/// Pecas do caminho de baixa latencia: conversao I420 vetorizada, extensao
/// playout-delay, teto de fps por carga, descarte de movimento atrasado e o
/// cursor desenhado/apagado no quadro persistente.
/// </summary>
public sealed class LatencyPipelineTests
{
    // ---------- I420 (AVX2 x escalar) ----------

    public static TheoryData<int, int, int, int, int> ConversionCases => new()
    {
        // srcW, srcH, targetW, targetH, stridePadding (bytes)
        { 64, 32, 64, 32, 0 },
        { 1366, 768, 1360, 768, 0 },   // largura alinhada: as 6 colunas da direita ficam de fora
        { 1920, 1080, 1920, 1080, 64 }, // stride com sobra (linha da textura do DXGI)
        { 100, 51, 98, 52, 0 },         // altura impar na origem: ultima linha duplicada
        { 33, 17, 32, 16, 12 },         // cauda escalar (largura nao multipla de 16)
        { 16, 2, 16, 2, 0 },
    };

    [Theory]
    [MemberData(nameof(ConversionCases))]
    public void BgraToI420_VectorizedMatchesScalarBitForBit(int srcW, int srcH, int targetW, int targetH, int padding)
    {
        int stride = (srcW * 4) + padding;
        var bgra = new byte[stride * srcH];
        new Random(srcW * 7919 + srcH).NextBytes(bgra);

        var expected = new byte[targetW * targetH * 3 / 2];
        var actual = new byte[expected.Length];
        I420Conversion.BgraToI420Scalar(bgra, expected, srcW, srcH, targetW, targetH, stride);
        I420Conversion.BgraToI420(bgra, actual, srcW, srcH, targetW, targetH, stride);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void BgraToI420_KnownColorsGiveStudioRangeValues()
    {
        // 2x2 de branco e 2x2 de preto lado a lado (BGRA).
        var bgra = new byte[4 * 2 * 4];
        for (int y = 0; y < 2; y++)
        {
            for (int x = 0; x < 2; x++)
            {
                int i = (y * 16) + (x * 4);
                bgra[i] = bgra[i + 1] = bgra[i + 2] = 255;
                bgra[i + 3] = 255;
            }
        }

        var i420 = new byte[4 * 2 * 3 / 2];
        I420Conversion.BgraToI420(bgra, i420, 4, 2, 4, 2);

        Assert.Equal(235, i420[0]); // Y do branco
        Assert.Equal(16, i420[2]);  // Y do preto
        Assert.Equal(128, i420[8]); // U do branco (neutro)
        Assert.Equal(128, i420[10]); // V do branco (neutro)
    }

    // ---------- playout-delay ----------

    [Fact]
    public void PlayoutDelay_LowModeAsksForZeroToHundredMilliseconds()
    {
        var ext = new PlayoutDelayExtension(1, PlayoutLatencyMode.Low);

        // id 1, tamanho 3 (L = 2); min 0; max 10 (x10 ms) em 12 + 12 bits.
        Assert.Equal(new byte[] { 0x12, 0x00, 0x00, 0x0A }, ext.Marshal());
        Assert.Equal(PlayoutDelayExtension.ExtensionUri, ext.Uri);
        Assert.Equal(3, ext.ExtensionSize);
    }

    [Fact]
    public void PlayoutDelay_StableModeGivesTheBrowserItsDefaultTenSeconds()
    {
        var ext = new PlayoutDelayExtension(3, PlayoutLatencyMode.Low) { Mode = PlayoutLatencyMode.Stable };

        // max 1000 (x10 ms) = 0x3E8 -> bytes 0x03, 0xE8.
        Assert.Equal(new byte[] { 0x32, 0x00, 0x03, 0xE8 }, ext.Marshal());
    }

    [Theory]
    [InlineData("low", true, PlayoutLatencyMode.Low)]
    [InlineData(" Stable ", true, PlayoutLatencyMode.Stable)]
    [InlineData("minimal", true, PlayoutLatencyMode.Low)]
    [InlineData("auto", false, PlayoutLatencyMode.Low)]
    [InlineData(null, false, PlayoutLatencyMode.Low)]
    public void PlayoutLatencyModes_ParsesTheWireNames(string? value, bool ok, PlayoutLatencyMode expected)
    {
        Assert.Equal(ok, PlayoutLatencyModes.TryParse(value, out var mode));
        Assert.Equal(expected, mode);
    }

    [Fact]
    public void PlayoutDelay_GoesIntoTheOfferSdp()
    {
        var track = new SIPSorcery.Net.MediaStreamTrack(
            new List<SIPSorceryMedia.Abstractions.VideoFormat> { new(SIPSorceryMedia.Abstractions.VideoCodecsEnum.VP8, 96) },
            SIPSorcery.Net.MediaStreamStatusEnum.SendOnly);
        var ext = new PlayoutDelayExtension(1);
        track.HeaderExtensions[ext.Id] = ext;

        using var pc = new SIPSorcery.Net.RTCPeerConnection(new SIPSorcery.Net.RTCConfiguration());
        pc.addTrack(track);
        var offer = pc.createOffer(null);

        Assert.Contains("a=extmap:1 " + PlayoutDelayExtension.ExtensionUri, offer.sdp);
    }

    // ---------- teto de fps por carga ----------

    private sealed class Feed
    {
        private long _decoded;
        private long _dropped;
        private long _received;

        public ClientMetricsSample Next(double decodeMs = 3, double serverMs = 4, int decodedFrames = 60, int droppedFrames = 0)
        {
            _decoded += decodedFrames;
            _dropped += droppedFrames;
            _received += 600;
            return new ClientMetricsSample(
                RttMs: 20, JitterMs: 5, PacketsLost: 0, PacketsReceived: _received,
                FramesDecoded: _decoded, FramesDropped: _dropped, RenderedFps: decodedFrames,
                AvgDecodeTimeMs: decodeMs, ServerFrameTimeMs: serverMs);
        }
    }

    [Fact]
    public void FpsCap_SlowDecoderLowersFpsAfterThreeWindowsWithoutTouchingTheProfile()
    {
        var controller = new AdaptiveQualityController();
        controller.Reset(QualityProfileLevel.High, requestedFps: 60);
        var feed = new Feed();
        controller.ProcessMetricsSample(feed.Next());

        // 60 fps = 16,7 ms por quadro; 30 ms de decodificacao nao cabe.
        Assert.False(controller.ProcessMetricsSample(feed.Next(decodeMs: 30)).FpsChanged);
        Assert.False(controller.ProcessMetricsSample(feed.Next(decodeMs: 30)).FpsChanged);
        var result = controller.ProcessMetricsSample(feed.Next(decodeMs: 30));

        Assert.True(result.FpsChanged);
        Assert.Equal(45, result.EffectiveFps);
        Assert.False(result.ProfileChanged);
        Assert.Equal(QualityProfileLevel.High, controller.CurrentProfile.Level);
    }

    [Fact]
    public void FpsCap_HardwareDecoderQueueUnderOneAndAHalfFramesIsNotOverload()
    {
        var controller = new AdaptiveQualityController();
        controller.Reset(QualityProfileLevel.High, requestedFps: 60);
        var feed = new Feed();
        controller.ProcessMetricsSample(feed.Next());

        for (int i = 0; i < 20; i++)
        {
            // 20 ms medidos por um decoder em pipeline a 60 fps: ainda entrega.
            Assert.False(controller.ProcessMetricsSample(feed.Next(decodeMs: 20)).FpsChanged);
        }

        Assert.Equal(60, controller.EffectiveFps);
    }

    [Fact]
    public void FpsCap_DroppedFramesAndSlowServerAlsoCount()
    {
        var dropping = new AdaptiveQualityController();
        dropping.Reset(QualityProfileLevel.Balanced, requestedFps: 60);
        var feed = new Feed();
        dropping.ProcessMetricsSample(feed.Next());
        for (int i = 0; i < 3; i++)
        {
            dropping.ProcessMetricsSample(feed.Next(decodedFrames: 40, droppedFrames: 20));
        }

        Assert.Equal(45, dropping.EffectiveFps);

        var slowServer = new AdaptiveQualityController();
        slowServer.Reset(QualityProfileLevel.Balanced, requestedFps: 60);
        var feed2 = new Feed();
        slowServer.ProcessMetricsSample(feed2.Next());
        for (int i = 0; i < 3; i++)
        {
            slowServer.ProcessMetricsSample(feed2.Next(serverMs: 25));
        }

        Assert.Equal(45, slowServer.EffectiveFps);
    }

    [Fact]
    public void FpsCap_ComesBackAfterARelaxedPeriodButNeverAboveTheRequest()
    {
        var controller = new AdaptiveQualityController();
        controller.Reset(QualityProfileLevel.High, requestedFps: 60);
        var feed = new Feed();
        controller.ProcessMetricsSample(feed.Next());
        for (int i = 0; i < 6; i++)
        {
            controller.ProcessMetricsSample(feed.Next(decodeMs: 40));
        }

        Assert.Equal(30, controller.EffectiveFps);

        int changes = 0;
        for (int i = 0; i < AdaptiveQualityController.RelaxedWindowsToRaiseFps * 4; i++)
        {
            if (controller.ProcessMetricsSample(feed.Next(decodeMs: 2, serverMs: 3)).FpsChanged)
            {
                changes++;
            }
        }

        Assert.Equal(1, changes); // 30 -> 60 direto: 5 ms cabem com folga nos dois
        Assert.Equal(60, controller.EffectiveFps);

        var thirty = new AdaptiveQualityController();
        thirty.Reset(QualityProfileLevel.Balanced, requestedFps: 30);
        var feed3 = new Feed();
        for (int i = 0; i < 40; i++)
        {
            Assert.False(thirty.ProcessMetricsSample(feed3.Next(decodeMs: 1, serverMs: 1)).FpsChanged);
        }

        Assert.Equal(30, thirty.EffectiveFps);
    }

    [Fact]
    public void FpsCap_ServerThatFitsTheUpperStepWithMarginComesBackTo60()
    {
        // Pico passageiro (25 ms) derruba para 45; depois 12 ms por quadro
        // (1080p real: captura ~8 ms + codificação ~4 ms) cabem em 60 fps com
        // folga e o teto volta. A regra antiga exigia < 8,3 ms e prendia em 45.
        var controller = new AdaptiveQualityController();
        controller.Reset(QualityProfileLevel.High, requestedFps: 60);
        var feed = new Feed();
        controller.ProcessMetricsSample(feed.Next());
        for (int i = 0; i < 3; i++)
        {
            controller.ProcessMetricsSample(feed.Next(serverMs: 25));
        }

        Assert.Equal(45, controller.EffectiveFps);
        for (int i = 0; i < AdaptiveQualityController.RelaxedWindowsToRaiseFps; i++)
        {
            controller.ProcessMetricsSample(feed.Next(decodeMs: 4, serverMs: 12));
        }

        Assert.Equal(60, controller.EffectiveFps);

        // Entre 80% e 100% do intervalo de 60 fps (13,3-16,7 ms): quem já está
        // em 60 fica; quem está em 45 não sobe (faixa de histerese).
        for (int i = 0; i < 30; i++)
        {
            Assert.False(controller.ProcessMetricsSample(feed.Next(decodeMs: 4, serverMs: 15)).FpsChanged);
        }

        var held = new AdaptiveQualityController();
        held.Reset(QualityProfileLevel.High, requestedFps: 60);
        var feed2 = new Feed();
        held.ProcessMetricsSample(feed2.Next());
        for (int i = 0; i < 3; i++)
        {
            held.ProcessMetricsSample(feed2.Next(serverMs: 25));
        }

        for (int i = 0; i < 60; i++)
        {
            held.ProcessMetricsSample(feed2.Next(decodeMs: 4, serverMs: 15));
        }

        Assert.Equal(45, held.EffectiveFps);
    }

    [Fact]
    public void FpsCap_RaiseThatDoesNotHoldDoublesTheNextWait()
    {
        // Decoder cuja fila cresce com o fps: 30 ms a 60 fps, 12 ms a 45.
        var controller = new AdaptiveQualityController();
        controller.Reset(QualityProfileLevel.High, requestedFps: 60);
        var feed = new Feed();
        controller.ProcessMetricsSample(feed.Next());

        int Run(int windows)
        {
            int raisedAt = -1;
            for (int i = 0; i < windows; i++)
            {
                double decode = controller.EffectiveFps >= 60 ? 30 : 12;
                var result = controller.ProcessMetricsSample(feed.Next(decodeMs: decode));
                if (result.FpsChanged && result.EffectiveFps == 60 && raisedAt < 0)
                {
                    raisedAt = i + 1;
                }
            }

            return raisedAt;
        }

        Assert.Equal(-1, Run(3)); // 3 janelas a 30 ms: desce para 45
        Assert.Equal(45, controller.EffectiveFps);
        Assert.Equal(AdaptiveQualityController.RelaxedWindowsToRaiseFps, Run(AdaptiveQualityController.RelaxedWindowsToRaiseFps));
        Assert.Equal(-1, Run(3)); // a subida não se sustentou: desce de novo
        Assert.Equal(45, controller.EffectiveFps);

        // A próxima tentativa espera o dobro.
        Assert.Equal(-1, Run((AdaptiveQualityController.RelaxedWindowsToRaiseFps * 2) - 1));
        Assert.Equal(1, Run(1));
    }

    [Fact]
    public void FpsCap_NetworkLossChangesTheBitrateProfileButKeepsTheFps()
    {
        var controller = new AdaptiveQualityController();
        controller.Reset(QualityProfileLevel.High, requestedFps: 60);
        controller.ProcessMetricsSample(new ClientMetricsSample(20, 5, 0, 1000, 100, 0, 60, 3, 4));
        var result = controller.ProcessMetricsSample(new ClientMetricsSample(20, 5, 200, 1800, 160, 0, 60, 3, 4));

        Assert.True(result.ProfileChanged);
        Assert.False(result.FpsChanged);
        Assert.Equal(60, result.EffectiveFps);
    }

    // ---------- movimento atrasado ----------

    private static InputCommandDto Command(string action, long seq, bool withPosition = true) => new()
    {
        Action = action,
        Seq = seq,
        NormX = withPosition ? 0.5 : null,
        NormY = withPosition ? 0.5 : null,
    };

    [Fact]
    public void StaleMove_LateRetransmittedMoveIsDroppedButClicksAlwaysPass()
    {
        long last = 0;
        Assert.False(SipsorceryVideoStreamSession.IsStaleMove(Command("mouse_move", 10), ref last));
        Assert.False(SipsorceryVideoStreamSession.IsStaleMove(Command("mouse_move", 12), ref last));

        // O 11 chegou depois do 12 (canal sem ordem): descartado.
        Assert.True(SipsorceryVideoStreamSession.IsStaleMove(Command("mouse_move", 11), ref last));

        // Clique com posicao mais nova vale e vira a nova marca.
        Assert.False(SipsorceryVideoStreamSession.IsStaleMove(Command("mouse_down", 14), ref last));
        Assert.True(SipsorceryVideoStreamSession.IsStaleMove(Command("mouse_move", 13), ref last));

        // Clique "velho" nunca e descartado (o canal dele e ordenado).
        Assert.False(SipsorceryVideoStreamSession.IsStaleMove(Command("mouse_up", 13), ref last));

        // Comandos sem posicao nao mexem na marca.
        Assert.False(SipsorceryVideoStreamSession.IsStaleMove(Command("key_down", 2, withPosition: false), ref last));
        Assert.Equal(14, last);
    }

    // ---------- metricas: quadros repetidos ----------

    [Fact]
    public async Task Metrics_RepeatedFramesCountAsEncodedButNotAsChanged()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "second-monitor-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var collector = new PerformanceMetricsCollector(new SecondMonitor.Agent.Configuration.AgentOptions { MetricsLogDirectory = tempDir });
            collector.RecordServerFrame(4, 6, 1360, 768);
            collector.RecordServerFrame(0, 2, 1360, 768, repeated: true);
            collector.RecordServerFrame(0, 2, 1360, 768, repeated: true);

            var snapshot = await collector.EmitSnapshotAsync("s", CancellationToken.None);

            Assert.Equal(4, snapshot.CaptureDurationMs); // so o quadro com imagem nova
            Assert.True(snapshot.EncodedFps > 0);
            Assert.NotNull(snapshot.ChangedFps);
            Assert.True(snapshot.ChangedFps < snapshot.EncodedFps);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // ---------- cursor no quadro persistente ----------

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursorW(IntPtr hInstance, IntPtr lpCursorName);

    [Fact]
    public void CursorOverlay_EraseRestoresExactlyThePixelsUnderTheCursor()
    {
        IntPtr arrow = LoadCursorW(IntPtr.Zero, 32512); // IDC_ARROW
        Assert.NotEqual(IntPtr.Zero, arrow);

        const int w = 128, h = 96, stride = w * 4;
        var frame = new byte[stride * h];
        new Random(42).NextBytes(frame);
        var original = (byte[])frame.Clone();

        using var overlay = new CursorOverlay();
        Assert.True(overlay.EnsureRendered(arrow));

        var at = new CursorOverlay.Placement(arrow, 40, 30);
        overlay.Apply(frame, w, h, stride, at);
        Assert.Equal(at, overlay.Drawn);
        Assert.NotEqual(original, frame);

        // Mover = apagar o antigo e desenhar no novo lugar.
        overlay.Apply(frame, w, h, stride, at with { X = 100, Y = 70 });
        overlay.Erase(frame, stride);

        Assert.Equal(original, frame);
        Assert.Equal(CursorOverlay.Placement.Hidden, overlay.Drawn);
    }

    // ---------- leitura só das regiões alteradas ----------

    [Theory]
    [InlineData(1920, 1080, 1920, 1080)] // sem escala: retângulos
    [InlineData(1366, 768, 1360, 768)]   // 1366 -> 1360: trechos contínuos
    [InlineData(1920, 1080, 1366, 768)]  // redução (gather)
    [InlineData(1280, 720, 1920, 1080)]  // ampliação (linhas repetidas)
    public void PartialRead_GivesTheSameFrameAsReadingTheWholeImage(int srcW, int srcH, int outW, int outH)
    {
        var rnd = new Random(7);
        int pitch = (srcW * 4) + 64; // RowPitch do staging costuma ter folga
        var before = new byte[pitch * srcH];
        rnd.NextBytes(before);
        var after = (byte[])before.Clone();
        var changed = new[]
        {
            new Vortice.RawRect(0, 0, 37, 5),                      // canto
            new Vortice.RawRect(srcW - 50, srcH - 3, srcW, srcH),  // borda direita/inferior
            new Vortice.RawRect(400, 200, 900, 260),               // janela
            new Vortice.RawRect(420, 230, 480, 300),               // sobrepõe a anterior
            new Vortice.RawRect(10, 100, 11, 101),                 // um pixel
        };
        foreach (var r in changed)
        {
            for (int y = r.Top; y < r.Bottom; y++)
            {
                rnd.NextBytes(after.AsSpan((y * pitch) + (r.Left * 4), (r.Right - r.Left) * 4));
            }
        }

        var incremental = new DxgiScreenCapture();
        var frame = new byte[outW * outH * 4];
        incremental.ReadForTest(before, pitch, srcW, srcH, frame, outW, outH, changed: null);
        incremental.ReadForTest(after, pitch, srcW, srcH, frame, outW, outH, changed);

        var whole = new byte[outW * outH * 4];
        new DxgiScreenCapture().ReadForTest(after, pitch, srcW, srcH, whole, outW, outH, changed: null);

        Assert.True(whole.AsSpan().SequenceEqual(frame), "a leitura parcial deixou pixels diferentes da leitura inteira");
    }
}
