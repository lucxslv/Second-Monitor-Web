using System.Buffers;

namespace SecondMonitor.Agent.Capture;

public sealed class RawFrame : IDisposable
{
    /// <summary>
    /// Nada mudou na tela nem no cursor desde o último quadro entregue: o
    /// encoder reaproveita o que já converteu (ver IScreenCaptureSource.WaitForFrameAsync).
    /// </summary>
    public static readonly RawFrame Unchanged = new(Array.Empty<byte>(), 0, 0, 0, 0, 0, 0, returnToPool: false);

    private byte[]? _pooledBuffer;

    public RawFrame(
        byte[] buffer,
        int dataLength,
        int width,
        int height,
        int stride,
        double captureDurationMs,
        long timestampTicks,
        bool returnToPool = true)
    {
        Buffer = buffer ?? throw new ArgumentNullException(nameof(buffer));
        DataLength = dataLength;
        Width = width;
        Height = height;
        Stride = stride;
        CaptureDurationMs = captureDurationMs;
        TimestampTicks = timestampTicks;
        _pooledBuffer = returnToPool ? buffer : null;
    }

    public byte[] Buffer { get; }
    public int DataLength { get; }
    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public double CaptureDurationMs { get; }
    /// <summary>Stopwatch do momento em que a imagem foi obtida (vira o timestamp RTP).</summary>
    public long TimestampTicks { get; }

    public bool IsUnchanged => ReferenceEquals(this, Unchanged);

    public void Dispose()
    {
        var buf = Interlocked.Exchange(ref _pooledBuffer, null);
        if (buf is not null)
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }
}
