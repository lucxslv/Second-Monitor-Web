using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using SecondMonitor.Agent.Capture;
using SecondMonitor.Agent.Configuration;
using SecondMonitor.Agent.Networking;
using SecondMonitor.Agent.Session;

namespace SecondMonitor.Agent.Tests;

/// <summary>
/// Rede com perda entre o agente e quem assiste: um repassador UDP em 127.0.0.1
/// que pode sumir com pacotes de vídeo no sentido agente -> navegador. A perda
/// acontece fora dos dois lados, como no Wi-Fi: o pacote é cifrado e enviado de
/// verdade e quem recebe nunca o vê.
/// </summary>
internal sealed class LossyVideoLink : IDisposable
{
    private const byte Vp8PayloadType = 96;

    private readonly Socket _agentSide = CreateSocket();
    private readonly Socket _viewerSide = CreateSocket();
    private readonly IPEndPoint _agent;
    private readonly Func<VideoPacket, bool> _shouldDrop;
    private readonly Dictionary<ushort, byte[]> _dropped = new();
    private volatile EndPoint? _viewer;
    private long _videoPackets;
    private int _recovered;
    private int _alteredRetransmissions;

    internal readonly record struct VideoPacket(ushort SequenceNumber, long Index, bool IsRetransmission);

    public LossyVideoLink(int agentPort, Func<VideoPacket, bool> shouldDrop)
    {
        _agent = new IPEndPoint(IPAddress.Loopback, agentPort);
        _shouldDrop = shouldDrop;
        new Thread(ForwardToAgent) { IsBackground = true }.Start();
        new Thread(ForwardToViewer) { IsBackground = true }.Start();
    }

    /// <summary>Endereço que quem assiste usa como se fosse o agente.</summary>
    public int ViewerFacingPort => ((IPEndPoint)_viewerSide.LocalEndPoint!).Port;

    /// <summary>Endereço que o agente usa como se fosse quem assiste.</summary>
    public int AgentFacingPort => ((IPEndPoint)_agentSide.LocalEndPoint!).Port;

    public long VideoPackets => Interlocked.Read(ref _videoPackets);

    public int DroppedCount
    {
        get
        {
            lock (_dropped)
            {
                return _dropped.Count + _recovered;
            }
        }
    }

    /// <summary>Pacotes perdidos que o agente reenviou depois.</summary>
    public int RecoveredCount => Volatile.Read(ref _recovered);

    /// <summary>Reenvios cujos bytes SRTP diferem do pacote original.</summary>
    public int AlteredRetransmissions => Volatile.Read(ref _alteredRetransmissions);

    public static string Candidate(int port) => $"candidate:1 1 udp 2113937151 127.0.0.1 {port} typ host";

    private static Socket CreateSocket()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        // Porta fechada do outro lado não pode derrubar o ReceiveFrom (WSAECONNRESET).
        socket.IOControl(unchecked((int)0x9800000C), new byte[4], null);
        socket.ReceiveBufferSize = 4 * 1024 * 1024;
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return socket;
    }

    private void ForwardToAgent()
    {
        var buffer = new byte[65536];
        EndPoint from = new IPEndPoint(IPAddress.Any, 0);
        try
        {
            while (true)
            {
                int length = _viewerSide.ReceiveFrom(buffer, ref from);
                _viewer = from;
                _agentSide.SendTo(buffer, length, SocketFlags.None, _agent);
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // Fim do teste.
        }
    }

    private void ForwardToViewer()
    {
        var buffer = new byte[65536];
        EndPoint from = new IPEndPoint(IPAddress.Any, 0);
        try
        {
            while (true)
            {
                int length = _agentSide.ReceiveFrom(buffer, ref from);
                if (_viewer is { } viewer && !DropVideo(buffer.AsSpan(0, length)))
                {
                    _viewerSide.SendTo(buffer, length, SocketFlags.None, viewer);
                }
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // Fim do teste.
        }
    }

    private bool DropVideo(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 12 || (packet[0] >> 6) != 2 || (packet[1] & 0x7F) != Vp8PayloadType)
        {
            return false;
        }

        ushort sequenceNumber = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
        lock (_dropped)
        {
            if (_dropped.TryGetValue(sequenceNumber, out byte[]? original))
            {
                if (_shouldDrop(new VideoPacket(sequenceNumber, _videoPackets, IsRetransmission: true)))
                {
                    return true;
                }

                _dropped.Remove(sequenceNumber);
                _recovered++;
                if (!packet.SequenceEqual(original))
                {
                    _alteredRetransmissions++;
                }

                return false;
            }

            long index = _videoPackets++;
            if (!_shouldDrop(new VideoPacket(sequenceNumber, index, IsRetransmission: false)))
            {
                return false;
            }

            _dropped[sequenceNumber] = packet.ToArray();
            return true;
        }
    }

    public void Dispose()
    {
        _agentSide.Dispose();
        _viewerSide.Dispose();
    }
}

/// <summary>Tela sintética: ruído que muda a cada quadro (cada quadro vira vários pacotes).</summary>
internal sealed class NoiseCaptureSource(int noiseRows) : IScreenCaptureSource
{
    private readonly Random _random = new(1234);
    private byte[] _pixels = [];
    private int _width;
    private int _height;

    public bool IsRunning => true;

    public IReadOnlyList<DisplayInfo> GetAvailableDisplays() => [new(0, "SINTETICO", _width, _height, 0, 0, true)];

    public Task StartAsync(int displayIndex, int targetWidth, int targetHeight, CancellationToken ct)
    {
        (_width, _height) = (targetWidth, targetHeight);
        _pixels = new byte[targetWidth * targetHeight * 4];
        return Task.CompletedTask;
    }

    public ValueTask<RawFrame?> CaptureFrameAsync(CancellationToken ct)
    {
        _random.NextBytes(_pixels.AsSpan(0, Math.Min(noiseRows, _height) * _width * 4));
        return ValueTask.FromResult<RawFrame?>(new RawFrame(
            _pixels, _pixels.Length, _width, _height, _width * 4, 0, Stopwatch.GetTimestamp(), returnToPool: false));
    }

    public ValueTask StopAsync() => ValueTask.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    public void Dispose() { }
}

/// <summary>Sessão de vídeo do agente de verdade, com a tela sintética.</summary>
internal static class SyntheticVideoSession
{
    public static async Task<SipsorceryVideoStreamSession> CreateAsync(IScreenCaptureSource capture)
    {
        var options = new AgentOptions();
        var sessions = new SessionManager(options, new PairingPinManager(TimeSpan.FromMinutes(5)), new AuthRateLimiter());
        var auth = await sessions.AuthenticateWithPrevalidatedTokenAsync("127.0.0.1", "teste", DateTimeOffset.UtcNow);
        // A captura só roda com uma negociação em andamento.
        await sessions.BeginNegotiationAsync(auth.SessionToken!, 0, 640, 360, 30, DateTimeOffset.UtcNow);
        var session = new SipsorceryVideoStreamSession(capture, sessions, new PerformanceMetricsCollector(options));
        session.SetAudioEnabled(false);
        return session;
    }
}
