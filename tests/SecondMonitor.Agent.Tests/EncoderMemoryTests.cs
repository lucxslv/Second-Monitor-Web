using System.Diagnostics;
using System.Reflection;
using SecondMonitor.Agent.Networking;
using SecondMonitor.Agent.Session;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;
using SIPSorceryMedia.Encoders;
using Xunit;
using Xunit.Abstractions;

namespace SecondMonitor.Agent.Tests;

/// <summary>Mede o processo inteiro: não pode rodar junto com outros testes de vídeo.</summary>
[CollectionDefinition(nameof(EncoderMemoryTests), DisableParallelization = true)]
public sealed class EncoderMemoryCollection;

/// <summary>
/// O agente fica dias ligado: nada que o encoder cria por quadro ou por sessão
/// pode sobrar. Um agente real chegou a 5,1 GB em 4 dias e passou a congelar
/// por 8 a 11 s, tempo bastante para o navegador dar a conexão por perdida.
/// </summary>
[Collection(nameof(EncoderMemoryTests))]
public sealed class EncoderMemoryTests(ITestOutputHelper output)
{
    [Fact]
    public void Collector_FindsTheRegistryOfTheInstalledPackage()
    {
        // Falha se uma versão nova do SIPSorceryMedia.Encoders mudar o binding.
        Assert.True(VpxBufferCollector.IsAvailable);
    }

    [Fact]
    public void EncodingForAWhile_DoesNotAccumulateBuffers()
    {
        const int width = 320, height = 240;
        using var encoder = new VpxVideoEncoder();
        var frame = new byte[width * height * 3 / 2];
        var clock = Stopwatch.StartNew();
        int frames = 0;
        int peak = 0;
        while (clock.Elapsed < TimeSpan.FromSeconds(4))
        {
            frame[frames % frame.Length]++;
            Assert.NotEmpty(encoder.EncodeVideo(width, height, frame, VideoPixelFormatsEnum.I420, VideoCodecsEnum.VP8));
            VpxBufferCollector.CollectIfDue();
            frames++;
            peak = Math.Max(peak, VpxBufferCollector.PendingCount);
            Thread.Sleep(1);
        }

        output.WriteLine($"pico de {peak} descritores vivos em {frames} quadros");
        // Sem coleta seriam 2 por quadro; com ela, no máximo os das duas últimas janelas de 1 s.
        Assert.True(frames > 100, $"só {frames} quadros");
        Assert.True(peak < 2 * frames * 0.75, $"{peak} descritores vivos em {frames} quadros");

        Thread.Sleep(VpxBufferCollector.Quarantine);
        VpxBufferCollector.CollectIfDue();
        Thread.Sleep(VpxBufferCollector.Quarantine);
        VpxBufferCollector.CollectIfDue();
        Assert.Equal(0, VpxBufferCollector.PendingCount);
    }

    [Fact]
    public async Task RunningSession_CollectsTheBuffersOfItsFrames()
    {
        const int fps = 30, seconds = 5;
        int pending = 0;
        await RunSessionAsync(TimeSpan.FromSeconds(seconds), () => pending = VpxBufferCollector.PendingCount);

        // Sem coleta seriam 2 por quadro desde o início; com ela, só os dos últimos 2 s.
        output.WriteLine($"{pending} descritores vivos depois de {seconds} s");
        Assert.InRange(pending, 1, 2 * fps * (seconds - 1.5));
    }

    [Fact]
    public async Task DisposingTheSession_ReleasesTheNativeEncoder()
    {
        await RunSessionAsync(); // aquece o que é criado uma vez só (libvpx, SIPSorcery, pool)
        double before = PrivateMegabytes();

        const int sessions = 4;
        for (int i = 0; i < sessions; i++)
        {
            await RunSessionAsync();
        }

        // Sem liberar, cada sessão nesta resolução deixava ~50 MB para trás.
        double growth = PrivateMegabytes() - before;
        output.WriteLine($"{growth:F0} MB a mais depois de {sessions} sessões");
        Assert.True(growth < sessions * 20, $"{growth:F0} MB a mais depois de {sessions} sessões");
    }

    private static async Task RunSessionAsync(TimeSpan streamFor = default, Action? beforeDispose = null)
    {
        var session = await SyntheticVideoSession.CreateAsync(new NoiseCaptureSource(noiseRows: 16));
        try
        {
            string offer = await session.InitializeAndCreateOfferAsync(0, 1360, 768, 30, [], "all", CancellationToken.None);
            var agentPeer = PrivateField<RTCPeerConnection>(session, "_peerConnection");
            using var link = new LossyVideoLink(agentPeer.GetRtpChannel().RTPPort, _ => false);
            using var viewer = new RTCPeerConnection(new RTCConfiguration());
            viewer.addTrack(new MediaStreamTrack(
                new List<VideoFormat> { new(VideoCodecsEnum.VP8, 96) }, MediaStreamStatusEnum.RecvOnly));

            Assert.Equal(SetDescriptionResultEnum.OK, viewer.setRemoteDescription(
                new RTCSessionDescriptionInit { type = RTCSdpType.offer, sdp = WithoutCandidates(offer) }));
            var answer = viewer.createAnswer(null);
            await viewer.setLocalDescription(answer);
            await session.ApplyRemoteAnswerAsync(WithoutCandidates(answer.sdp), CancellationToken.None);
            viewer.addIceCandidate(new RTCIceCandidateInit
            {
                candidate = LossyVideoLink.Candidate(link.ViewerFacingPort), sdpMid = "0", sdpMLineIndex = 0,
            });
            await session.AddRemoteIceCandidateAsync(
                new IceCandidateDto(LossyVideoLink.Candidate(link.AgentFacingPort), "0", 0), CancellationToken.None);

            var clock = Stopwatch.StartNew();
            while (link.VideoPackets < 60 && clock.Elapsed < TimeSpan.FromSeconds(20))
            {
                await Task.Delay(20);
            }

            Assert.True(link.VideoPackets >= 60, $"só {link.VideoPackets} pacotes ({viewer.connectionState})");
            await Task.Delay(streamFor);
            beforeDispose?.Invoke();
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    private static T PrivateField<T>(object owner, string name) =>
        (T)owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;

    private static string WithoutCandidates(string sdp) => string.Join(
        "\r\n", sdp.Split("\r\n").Where(l => !l.StartsWith("a=candidate", StringComparison.Ordinal)));

    private static double PrivateMegabytes()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        using var process = Process.GetCurrentProcess();
        return process.PrivateMemorySize64 / 1048576.0;
    }
}
