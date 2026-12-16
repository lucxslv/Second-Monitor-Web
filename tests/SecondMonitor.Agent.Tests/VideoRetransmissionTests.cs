using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using SecondMonitor.Agent.Networking;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;
using Xunit;

namespace SecondMonitor.Agent.Tests;

/// <summary>
/// Reenvio dos pacotes de vídeo perdidos: anúncio do NACK no SDP, leitura do
/// pedido, histórico com limites e a sessão inteira sobre uma rede com perda.
/// </summary>
public sealed class VideoRetransmissionTests
{
    private const uint VideoSsrc = 0x11223344;

    // ---------- leitura do NACK ----------

    [Fact]
    public void Nack_PidAndBlpListEveryMissingPacket()
    {
        // BLP: bit 0 = PID+1, bit 15 = PID+16.
        byte[] packet = Concat(ReceiverReport(), Nack(VideoSsrc, (1000, 0b1000_0000_0000_0101)), SrtcpTrailer());

        Assert.Equal(new ushort[] { 1000, 1001, 1003, 1016 }, ReadNacks(packet));
    }

    [Fact]
    public void Nack_WrapsAroundTheSequenceNumber()
    {
        byte[] packet = Concat(ReceiverReport(), Nack(VideoSsrc, (65534, 0b0000_0000_0000_0111)), SrtcpTrailer());

        Assert.Equal(new ushort[] { 65534, 65535, 0, 1 }, ReadNacks(packet));
    }

    [Fact]
    public void Nack_ReadsEveryItemAndEverySubpacket()
    {
        byte[] packet = Concat(
            ReceiverReport(),
            Nack(VideoSsrc, (10, 0), (40, 1)),
            Nack(VideoSsrc, (90, 0)),
            SrtcpTrailer());

        Assert.Equal(new ushort[] { 10, 40, 41, 90 }, ReadNacks(packet));
    }

    [Fact]
    public void Nack_FromAnotherStreamOrTruncatedOrOfAnotherType_IsIgnored()
    {
        Assert.Empty(ReadNacks(Concat(ReceiverReport(), Nack(VideoSsrc + 1, (10, 0)))));

        byte[] nack = Concat(ReceiverReport(), Nack(VideoSsrc, (10, 0)));
        Assert.Empty(ReadNacks(nack.AsSpan(0, nack.Length - 1).ToArray()));

        byte[] transportCc = Nack(VideoSsrc, (10, 0));
        transportCc[0] = 0x80 | 15; // FMT 15 = transport-cc
        Assert.Empty(ReadNacks(transportCc));
        Assert.Empty(ReadNacks([]));
    }

    [Fact]
    public void Nack_IsNotAKeyFrameRequest()
    {
        Assert.False(SipsorceryVideoStreamSession.ContainsKeyFrameRequest(
            Concat(ReceiverReport(), Nack(VideoSsrc, (10, 0)), SrtcpTrailer())));
    }

    // ---------- historico e limites ----------

    private const int Kbps = 8000;

    [Fact]
    public void History_ReturnsACopyOfTheSamePacket()
    {
        var history = new RtpRetransmissionBuffer();
        byte[] sent = Packet(7, 900);
        history.Record(7, sent, At(0));

        Assert.Equal(RetransmissionDecision.Send, history.TryTake(7, At(5), 3, Kbps, out byte[]? resent));
        Assert.Equal(sent, resent);

        history.Record(7, Packet(9, 900), At(6));
        Assert.Equal(sent, resent);
    }

    [Fact]
    public void History_KeepsPacketsAcrossTheSequenceWrap()
    {
        var history = new RtpRetransmissionBuffer();
        for (int i = 65530; i < 65536 + 6; i++)
        {
            history.Record((ushort)i, Packet((ushort)i, 100), At(0));
        }

        foreach (ushort seq in new ushort[] { 65530, 65535, 0, 5 })
        {
            Assert.Equal(RetransmissionDecision.Send, history.TryTake(seq, At(5), 3, Kbps, out byte[]? packet));
            Assert.Equal(seq, BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(2)));
        }
    }

    [Fact]
    public void History_UnknownOverwrittenOrOldPacketsAreUnavailable()
    {
        var history = new RtpRetransmissionBuffer();
        Assert.Equal(RetransmissionDecision.Unavailable, history.TryTake(0, At(0), 3, Kbps, out _));

        history.Record(10, Packet(10, 100), At(0));
        Assert.Equal(RetransmissionDecision.Unavailable, history.TryTake(11, At(1), 3, Kbps, out _));
        // Mesma posição do anel, outro número.
        Assert.Equal(RetransmissionDecision.Unavailable, history.TryTake(10 + 4096, At(1), 3, Kbps, out _));
        Assert.Equal(RetransmissionDecision.Unavailable, history.TryTake(10, At(1001), 3, Kbps, out _));
        Assert.Equal(RetransmissionDecision.Send, history.TryTake(10, At(999), 3, Kbps, out _));
    }

    [Fact]
    public void History_DoesNotResendTheSamePacketTwiceWithinOneRtt()
    {
        var history = new RtpRetransmissionBuffer();
        history.Record(10, Packet(10, 100), At(0));

        Assert.Equal(RetransmissionDecision.Send, history.TryTake(10, At(50), 80, Kbps, out _));
        Assert.Equal(RetransmissionDecision.TooSoon, history.TryTake(10, At(129), 80, Kbps, out _));
        Assert.Equal(RetransmissionDecision.Send, history.TryTake(10, At(131), 80, Kbps, out _));
    }

    [Fact]
    public void History_LimitsTheRetransmissionRate()
    {
        var history = new RtpRetransmissionBuffer();
        for (ushort seq = 0; seq < 1000; seq++)
        {
            history.Record(seq, Packet(seq, 1200), At(0));
        }

        int CountSent(int from, double atMs) => Enumerable.Range(from, 200).Count(seq =>
            history.TryTake((ushort)seq, At(atMs), 3, Kbps, out _) == RetransmissionDecision.Send);

        // Rajada: 96 KB / 1200 = 81 pacotes; depois 25% de 8 Mbps = 250 KB/s.
        Assert.Equal(81, CountSent(0, 1));
        Assert.Equal(0, CountSent(200, 1));
        Assert.InRange(CountSent(400, 101), 20, 22);
    }

    // ---------- SDP ----------

    [Fact]
    public void Sdp_NackIsAddedOnlyToVp8AndOnlyOnce()
    {
        const string Sdp =
            "v=0\r\nm=audio 9 UDP/TLS/RTP/SAVPF 111\r\na=rtpmap:111 opus/48000/2\r\na=rtcp-fb:111 transport-cc\r\n" +
            "m=video 9 UDP/TLS/RTP/SAVPF 96\r\na=rtpmap:96 VP8/90000\r\na=rtcp-fb:96 transport-cc\r\na=sendonly\r\n";

        string result = VideoFeedbackSdp.AddNack(Sdp);

        Assert.Equal(
            Sdp.Replace("VP8/90000\r\n", "VP8/90000\r\na=rtcp-fb:96 nack\r\na=rtcp-fb:96 nack pli\r\n"),
            result);
        Assert.Equal(result, VideoFeedbackSdp.AddNack(result));
        Assert.False(VideoFeedbackSdp.AcceptsNack(Sdp));
        Assert.True(VideoFeedbackSdp.AcceptsNack(result));
    }

    // ---------- sessao inteira com perda ----------

    [Fact]
    public async Task LossyLink_VideoNeverStopsForLongWhenThePacketsAreResent()
    {
        var run = await RunLossySessionAsync(answerNacks: true);

        Assert.True(run.Dropped >= 10, $"perda simulada: {run.Dropped} pacotes");
        Assert.Equal(run.Dropped, run.Recovered);
        Assert.Equal(0, run.AlteredRetransmissions);
        Assert.True(run.SequenceWrapped, "a sequência deveria ter dado a volta em 65535");
        Assert.True(run.LongestStallMs < 200, $"parada de {run.LongestStallMs:F0} ms");
    }

    [Fact]
    public async Task LossyLink_WithoutNackTheVideoStops()
    {
        // Controle: a mesma perda sem pedir reenvio. Garante que o teste acima
        // mede mesmo o reenvio, e não uma perda que nem apareceria.
        var run = await RunLossySessionAsync(answerNacks: false);

        Assert.Equal(0, run.Recovered);
        Assert.True(run.LongestStallMs > 1000, $"parada de {run.LongestStallMs:F0} ms");
    }

    private sealed record LossyRun(
        int Dropped, int Recovered, int AlteredRetransmissions, bool SequenceWrapped, double LongestStallMs);

    private static async Task<LossyRun> RunLossySessionAsync(bool answerNacks)
    {
        const ushort FirstSequenceNumber = 65000;
        await using var session = await SyntheticVideoSession.CreateAsync(new NoiseCaptureSource(noiseRows: 64));
        string offer = await session.InitializeAndCreateOfferAsync(0, 640, 360, 30, [], "all", CancellationToken.None);
        Assert.Contains("a=rtcp-fb:96 nack\r\n", offer);

        var agentPeer = (RTCPeerConnection)typeof(SipsorceryVideoStreamSession)
            .GetField("_peerConnection", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
        var videoTrack = agentPeer.VideoStream.LocalTrack;
        typeof(MediaStreamTrack).GetProperty(nameof(MediaStreamTrack.SeqNum))!
            .GetSetMethod(nonPublic: true)!.Invoke(videoTrack, [FirstSequenceNumber]);

        // Perdas isoladas, rajadas de 5 e a volta da sequência (65534 a 1). Sem
        // perda no fim, para todo reenvio chegar antes da contagem.
        using var link = new LossyVideoLink(
            agentPeer.GetRtpChannel().RTPPort,
            p => !p.IsRetransmission && p.Index is > 30 and < 1400 && (p.Index % 97 == 0 || p.Index % 400 < 5 || p.SequenceNumber is 65534 or 65535 or 0 or 1));

        using var viewer = new RTCPeerConnection(new RTCConfiguration());
        viewer.addTrack(new MediaStreamTrack(
            new List<VideoFormat> { new(VideoCodecsEnum.VP8, 96) }, MediaStreamStatusEnum.RecvOnly));
        var decoder = new NackingReceiver(viewer, videoTrack.Ssrc, answerNacks);

        string withoutCandidates = string.Join(
            "\r\n", offer.Split("\r\n").Where(l => !l.StartsWith("a=candidate", StringComparison.Ordinal)));
        Assert.Equal(SetDescriptionResultEnum.OK, viewer.setRemoteDescription(
            new RTCSessionDescriptionInit { type = RTCSdpType.offer, sdp = withoutCandidates }));
        var answer = viewer.createAnswer(null);
        await viewer.setLocalDescription(answer);
        await session.ApplyRemoteAnswerAsync(
            string.Join("\r\n", answer.sdp.Split("\r\n").Where(l => !l.StartsWith("a=candidate", StringComparison.Ordinal))),
            CancellationToken.None);
        viewer.addIceCandidate(new RTCIceCandidateInit
        {
            candidate = LossyVideoLink.Candidate(link.ViewerFacingPort), sdpMid = "0", sdpMLineIndex = 0,
        });
        await session.AddRemoteIceCandidateAsync(
            new IceCandidateDto(LossyVideoLink.Candidate(link.AgentFacingPort), "0", 0), CancellationToken.None);

        var deadline = Stopwatch.StartNew();
        while (link.VideoPackets < 1500 && deadline.Elapsed < TimeSpan.FromSeconds(40))
        {
            await Task.Delay(20);
        }

        Assert.True(link.VideoPackets >= 1500, $"só {link.VideoPackets} pacotes de vídeo (conexão: {viewer.connectionState})");
        double longestStallMs = decoder.LongestStallMs();
        await Task.Delay(100); // os últimos reenvios ainda a caminho
        return new LossyRun(
            link.DroppedCount, link.RecoveredCount, link.AlteredRetransmissions, decoder.SequenceWrapped, longestStallMs);
    }

    /// <summary>
    /// Faz o papel do Chrome: só "decodifica" um quadro quando todos os pacotes
    /// até ele chegaram, e pede por NACK os que faltam.
    /// </summary>
    private sealed class NackingReceiver
    {
        private readonly object _sync = new();
        private readonly Dictionary<ushort, bool> _waiting = new();
        private bool _started;
        private ushort _next;
        private long _lastFrameTicks;
        private double _longestStallMs;

        public NackingReceiver(RTCPeerConnection peer, uint mediaSsrc, bool sendNacks)
        {
            // Lê o cabeçalho RTP direto do pacote (ele não é cifrado no SRTP). O
            // SRTP do SIPSorcery 8.0.23 não serve para receber reenvios: marca o
            // bit errado na janela anti-repetição quando um pacote chega fora de
            // ordem e passa a recusar pacotes bons. O Chrome não tem esse defeito.
            peer.GetRtpChannel().OnRTPDataReceived += (_, _, packet) =>
            {
                if (packet.Length >= 12 && (packet[0] >> 6) == 2 && (packet[1] & 0x7F) == 96)
                {
                    Receive(BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(2)), (packet[1] & 0x80) != 0);
                }
            };

            if (sendNacks)
            {
                _ = Task.Run(async () =>
                {
                    while (!peer.IsClosed)
                    {
                        foreach (ushort missing in Missing())
                        {
                            // Como o Chrome num vídeo sendonly: SSRC de quem envia = 1.
                            peer.SendRtcpFeedback(
                                SDPMediaTypesEnum.video,
                                new RTCPFeedback(1, mediaSsrc, RTCPFeedbackTypesEnum.NACK, missing, 0));
                        }

                        await Task.Delay(20);
                    }
                });
            }
        }

        public bool SequenceWrapped { get; private set; }

        public double LongestStallMs()
        {
            lock (_sync)
            {
                return Math.Max(_longestStallMs, Stopwatch.GetElapsedTime(_lastFrameTicks).TotalMilliseconds);
            }
        }

        private void Receive(ushort seq, bool marker)
        {
            lock (_sync)
            {
                if (!_started)
                {
                    _started = true;
                    _next = seq;
                    _lastFrameTicks = Stopwatch.GetTimestamp();
                }

                if (unchecked((short)(seq - _next)) < 0)
                {
                    return;
                }

                _waiting[seq] = marker;
                while (_waiting.Remove(_next, out bool endOfFrame))
                {
                    SequenceWrapped |= _next == 0;
                    _next = unchecked((ushort)(_next + 1));
                    if (endOfFrame)
                    {
                        _longestStallMs = Math.Max(
                            _longestStallMs, Stopwatch.GetElapsedTime(_lastFrameTicks).TotalMilliseconds);
                        _lastFrameTicks = Stopwatch.GetTimestamp();
                    }
                }
            }
        }

        private List<ushort> Missing()
        {
            lock (_sync)
            {
                var missing = new List<ushort>();
                int newest = _waiting.Count == 0 ? -1 : _waiting.Keys.Max(s => (int)unchecked((ushort)(s - _next)));
                for (int i = 0; i < newest; i++)
                {
                    ushort seq = unchecked((ushort)(_next + i));
                    if (!_waiting.ContainsKey(seq))
                    {
                        missing.Add(seq);
                    }
                }

                return missing;
            }
        }
    }

    private static long At(double ms) => (long)((1000 + ms) * Stopwatch.Frequency / 1000);

    private static byte[] Packet(ushort seq, int length)
    {
        var packet = new byte[length];
        packet[0] = 0x90;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), seq);
        packet.AsSpan(12).Fill((byte)(seq + 1));
        return packet;
    }

    private static List<ushort> ReadNacks(byte[] packet)
    {
        var list = new List<ushort>();
        RtcpFeedback.ReadNacks(packet, VideoSsrc, list);
        return list;
    }

    private static byte[] Nack(uint mediaSsrc, params (ushort Pid, ushort Blp)[] items)
    {
        var nack = new byte[12 + (items.Length * 4)];
        nack[0] = 0x81; // FMT 1
        nack[1] = 205;
        BinaryPrimitives.WriteUInt16BigEndian(nack.AsSpan(2), (ushort)((nack.Length / 4) - 1));
        BinaryPrimitives.WriteUInt32BigEndian(nack.AsSpan(4), 1); // o Chrome manda SSRC 1
        BinaryPrimitives.WriteUInt32BigEndian(nack.AsSpan(8), mediaSsrc);
        for (int i = 0; i < items.Length; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(nack.AsSpan(12 + (i * 4)), items[i].Pid);
            BinaryPrimitives.WriteUInt16BigEndian(nack.AsSpan(14 + (i * 4)), items[i].Blp);
        }

        return nack;
    }

    private static byte[] ReceiverReport()
    {
        var rr = new byte[32];
        rr[0] = 0x81; rr[1] = 201; rr[3] = 7;
        BinaryPrimitives.WriteUInt32BigEndian(rr.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(rr.AsSpan(8), VideoSsrc);
        return rr;
    }

    // Índice SRTCP e uma tag que, lida como RTCP, pareceria um NACK.
    private static byte[] SrtcpTrailer() => [0x80, 0, 0, 0x2A, 0x81, 205, 0, 2, 1, 2, 3, 4, 5, 6];

    private static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();
}
