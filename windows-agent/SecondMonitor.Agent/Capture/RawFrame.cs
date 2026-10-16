using System.Buffers;

namespace SecondMonitor.Agent.Capture;

public sealed class RawFrame : IDisposable
{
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
    public long TimestampTicks { get; }

    public void Dispose()
    {
        var buf = Interlocked.Exchange(ref _pooledBuffer, null);
        if (buf is not null)
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }
}
