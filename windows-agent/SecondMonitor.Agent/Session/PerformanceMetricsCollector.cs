using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using SecondMonitor.Agent.Configuration;
using SecondMonitor.Agent.Networking;

namespace SecondMonitor.Agent.Session;

public sealed record StageMetricsSnapshot(
    [property: JsonPropertyName("timestampUtc")] DateTimeOffset TimestampUtc,
    [property: JsonPropertyName("sessionId")] string SessionId,
    [property: JsonPropertyName("width")] int Width,
    [property: JsonPropertyName("height")] int Height,
    [property: JsonPropertyName("captureDurationMs")] double CaptureDurationMs,
    [property: JsonPropertyName("encodeDurationMs")] double EncodeDurationMs,
    [property: JsonPropertyName("encodedFps")] double EncodedFps,
    [property: JsonPropertyName("rttMs")] double? RttMs,
    [property: JsonPropertyName("jitterMs")] double? JitterMs,
    [property: JsonPropertyName("packetsLost")] long? PacketsLost,
    [property: JsonPropertyName("bitrateKbps")] double? BitrateKbps,
    [property: JsonPropertyName("framesDecoded")] long? FramesDecoded,
    [property: JsonPropertyName("avgDecodeTimeMs")] double? AvgDecodeTimeMs,
    [property: JsonPropertyName("renderedFps")] double? RenderedFps,
    [property: JsonPropertyName("framesDropped")] long? FramesDropped,
    [property: JsonPropertyName("agentCpuPercent")] double AgentCpuPercent,
    [property: JsonPropertyName("agentMemoryMb")] double AgentMemoryMb);

public sealed class PerformanceMetricsCollector
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        WriteIndented = false
    };

    private readonly AgentOptions _options;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _fileWriteLock = new(1, 1);

    private double _captureSumMs;
    private double _encodeSumMs;
    private int _frameCount;
    private int _lastWidth = 1280;
    private int _lastHeight = 720;
    private DateTimeOffset _windowStartUtc = DateTimeOffset.UtcNow;
    private ClientMetricsPayload? _latestClientStats;

    private TimeSpan _lastCpuProcessorTime;
    private DateTimeOffset _lastCpuSampleTimeUtc;

    public PerformanceMetricsCollector(AgentOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        using var proc = Process.GetCurrentProcess();
        _lastCpuProcessorTime = proc.TotalProcessorTime;
        _lastCpuSampleTimeUtc = DateTimeOffset.UtcNow;
    }

    public void RecordServerFrame(double captureDurationMs, double encodeDurationMs, int width, int height)
    {
        lock (_sync)
        {
            _captureSumMs += Math.Max(0, captureDurationMs);
            _encodeSumMs += Math.Max(0, encodeDurationMs);
            _frameCount++;
            if (width > 0) _lastWidth = width;
            if (height > 0) _lastHeight = height;
        }
    }

    public void UpdateClientStats(ClientMetricsPayload payload)
    {
        lock (_sync)
        {
            _latestClientStats = payload;
        }
    }

    public async Task<StageMetricsSnapshot> EmitSnapshotAsync(string sessionId, CancellationToken ct)
    {
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        StageMetricsSnapshot snapshot;

        lock (_sync)
        {
            double elapsedSec = Math.Max(0.1, (nowUtc - _windowStartUtc).TotalSeconds);
            double avgCapture = _frameCount > 0 ? Math.Round(_captureSumMs / _frameCount, 2) : 0.0;
            double avgEncode = _frameCount > 0 ? Math.Round(_encodeSumMs / _frameCount, 2) : 0.0;
            double encodedFps = Math.Round(_frameCount / elapsedSec, 1);

            _captureSumMs = 0;
            _encodeSumMs = 0;
            _frameCount = 0;
            _windowStartUtc = nowUtc;

            var (cpuPercent, memoryMb) = SampleProcessResources(nowUtc);
            var client = _latestClientStats;

            snapshot = new StageMetricsSnapshot(
                nowUtc,
                sessionId,
                _lastWidth,
                _lastHeight,
                avgCapture,
                avgEncode,
                encodedFps,
                client?.RttMs,
                client?.JitterMs,
                client?.PacketsLost,
                client?.BitrateKbps,
                client?.FramesDecoded,
                client?.AvgDecodeTimeMs,
                client?.RenderedFps,
                client?.FramesDropped,
                cpuPercent,
                memoryMb);
        }

        if (!string.IsNullOrWhiteSpace(_options.MetricsLogDirectory))
        {
            Directory.CreateDirectory(_options.MetricsLogDirectory);
            string safeSessionId = string.Concat(sessionId.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_'));
            if (string.IsNullOrWhiteSpace(safeSessionId))
            {
                safeSessionId = "default";
            }

            string filePath = Path.Combine(_options.MetricsLogDirectory, $"metrics-{safeSessionId}.jsonl");
            string line = JsonSerializer.Serialize(snapshot, JsonOptions) + Environment.NewLine;
            await _fileWriteLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await File.AppendAllTextAsync(filePath, line, ct).ConfigureAwait(false);
            }
            finally
            {
                _fileWriteLock.Release();
            }
        }

        return snapshot;
    }

    private (double CpuPercent, double MemoryMb) SampleProcessResources(DateTimeOffset nowUtc)
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            TimeSpan currentCpu = proc.TotalProcessorTime;
            double wallMs = (nowUtc - _lastCpuSampleTimeUtc).TotalMilliseconds;
            double cpuPercent = 0.0;

            if (wallMs > 10)
            {
                double cpuMs = (currentCpu - _lastCpuProcessorTime).TotalMilliseconds;
                cpuPercent = Math.Round(Math.Clamp((cpuMs / (wallMs * Environment.ProcessorCount)) * 100.0, 0.0, 100.0), 2);
                _lastCpuProcessorTime = currentCpu;
                _lastCpuSampleTimeUtc = nowUtc;
            }

            double memoryMb = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 2);
            return (cpuPercent, memoryMb);
        }
        catch
        {
            return (0.0, 0.0);
        }
    }
}
