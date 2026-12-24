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
    [property: JsonPropertyName("agentMemoryMb")] double AgentMemoryMb,
    [property: JsonPropertyName("presentedFps")] double? PresentedFps = null,
    [property: JsonPropertyName("presentationRecoveries")] long? PresentationRecoveries = null,
    // Quadros com imagem nova (o resto de encodedFps repete o anterior: tela
    // parada ou refinando a nitidez).
    [property: JsonPropertyName("changedFps")] double? ChangedFps = null,
    [property: JsonPropertyName("jitterBufferMs")] double? JitterBufferMs = null,
    [property: JsonPropertyName("latencyMode")] string? LatencyMode = null,
    // Monitor e método da captura ("DISPLAY1 DXGI").
    [property: JsonPropertyName("captureSource")] string? CaptureSource = null,
    // agentMemoryMb é só o que está na RAM: um vazamento já paginado (5 GB num
    // caso real) não aparecia nele. Este conta tudo o que o agente alocou.
    [property: JsonPropertyName("agentPrivateMemoryMb")] double? AgentPrivateMemoryMb = null);

public sealed class PerformanceMetricsCollector
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        WriteIndented = false
    };

    private readonly AgentOptions _options;
    private readonly string? _metricsLogDirectory;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _fileWriteLock = new(1, 1);
    private bool _metricsWriteWarningEmitted;

    private double _captureSumMs;
    private double _encodeSumMs;
    private int _frameCount;
    private int _changedFrameCount;
    private int _lastWidth = 1280;
    private int _lastHeight = 720;
    private string? _captureSource;
    private DateTimeOffset _windowStartUtc = DateTimeOffset.UtcNow;
    private ClientMetricsPayload? _latestClientStats;

    private TimeSpan _lastCpuProcessorTime;
    private DateTimeOffset _lastCpuSampleTimeUtc;

    public PerformanceMetricsCollector(AgentOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _metricsLogDirectory = ResolveMetricsLogDirectory(options.MetricsLogDirectory);
        using var proc = Process.GetCurrentProcess();
        _lastCpuProcessorTime = proc.TotalProcessorTime;
        _lastCpuSampleTimeUtc = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Resolve o diretorio de logs de metricas uma unica vez, com probe real de
    /// escrita. Instalado via NSIS perMachine o agente roda SEM elevacao a partir
    /// de Program Files (somente leitura) — sem isso, Directory.CreateDirectory
    /// lanca UnauthorizedAccessException dentro do handler de WebSocket e a
    /// excecao nao tratada derruba a sessao remota inteira. Fallback gravavel:
    /// %LOCALAPPDATA%\SecondMonitorAgent\logs; se nada for gravavel, desabilita
    /// o log de metricas (best-effort) em vez de travar o servidor.
    /// </summary>
    private static string? ResolveMetricsLogDirectory(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            return null;
        }

        try
        {
            return ProbeWritable(configured) ? configured : null;
        }
        catch (Exception)
        {
            // segue para o fallback
        }

        string fallback = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SecondMonitorAgent",
            "logs");
        try
        {
            if (!ProbeWritable(fallback))
            {
                Console.Error.WriteLine("[metrics] nenhuma pasta gravavel disponivel; snapshots nao serao gravados");
                return null;
            }
            Console.Error.WriteLine($"[metrics] pasta '{configured}' e somente leitura; usando fallback '{fallback}'");
            return fallback;
        }
        catch (Exception)
        {
            Console.Error.WriteLine("[metrics] nenhuma pasta gravavel disponivel; snapshots nao serao gravados");
            return null;
        }
    }

    private static bool ProbeWritable(string directory)
    {
        Directory.CreateDirectory(directory);
        string probe = Path.Combine(directory, $".write-probe-{Guid.NewGuid():N}");
        File.WriteAllText(probe, "ok");
        File.Delete(probe);
        return true;
    }

    /// <summary>Pasta gravável dos registros (null = sem registro em disco).</summary>
    public string? LogDirectory => _metricsLogDirectory;

    public void RecordServerFrame(
        double captureDurationMs,
        double encodeDurationMs,
        int width,
        int height,
        bool repeated = false,
        string? captureSource = null)
    {
        lock (_sync)
        {
            // Captura media so dos quadros com imagem nova (repetir nao captura).
            if (!repeated)
            {
                _captureSumMs += Math.Max(0, captureDurationMs);
                _changedFrameCount++;
            }

            _encodeSumMs += Math.Max(0, encodeDurationMs);
            _frameCount++;
            if (width > 0) _lastWidth = width;
            if (height > 0) _lastHeight = height;
            _captureSource = captureSource;
        }
    }

    public void UpdateClientStats(ClientMetricsPayload payload)
    {
        lock (_sync)
        {
            _latestClientStats = payload;
        }
    }

    /// <summary>Último RTT medido pelo cliente (null antes da primeira amostra).</summary>
    public double? LatestClientRttMs
    {
        get
        {
            lock (_sync)
            {
                return _latestClientStats?.RttMs;
            }
        }
    }

    public async Task<StageMetricsSnapshot> EmitSnapshotAsync(string sessionId, CancellationToken ct)
    {
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        StageMetricsSnapshot snapshot;

        lock (_sync)
        {
            double elapsedSec = Math.Max(0.1, (nowUtc - _windowStartUtc).TotalSeconds);
            double avgCapture = _changedFrameCount > 0 ? Math.Round(_captureSumMs / _changedFrameCount, 2) : 0.0;
            double avgEncode = _frameCount > 0 ? Math.Round(_encodeSumMs / _frameCount, 2) : 0.0;
            double encodedFps = Math.Round(_frameCount / elapsedSec, 1);
            double changedFps = Math.Round(_changedFrameCount / elapsedSec, 1);

            _captureSumMs = 0;
            _encodeSumMs = 0;
            _frameCount = 0;
            _changedFrameCount = 0;
            _windowStartUtc = nowUtc;

            var (cpuPercent, memoryMb, privateMemoryMb) = SampleProcessResources(nowUtc);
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
                memoryMb,
                client?.PresentedFps,
                client?.PresentationRecoveries,
                changedFps,
                client?.JitterBufferMs,
                client?.LatencyMode,
                _captureSource,
                privateMemoryMb);
        }

        if (!string.IsNullOrWhiteSpace(_metricsLogDirectory))
        {
            // Log de metricas e best-effort: NUNCA deixa uma falha de I/O
            // derrubar a sessao remota (a excecao nao tratada anterior matava o
            // handler de WebSocket inteiro quando a pasta era somente leitura).
            try
            {
                string safeSessionId = string.Concat(sessionId.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_'));
                if (string.IsNullOrWhiteSpace(safeSessionId))
                {
                    safeSessionId = "default";
                }

                string filePath = Path.Combine(_metricsLogDirectory, $"metrics-{safeSessionId}.jsonl");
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
            catch (OperationCanceledException)
            {
                throw; // cancelamento de sessao/dispositivo e fluxo normal
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                if (!_metricsWriteWarningEmitted)
                {
                    _metricsWriteWarningEmitted = true;
                    Console.Error.WriteLine($"[metrics] falha ao gravar snapshot de metricas: {ex.Message}");
                }
            }
        }

        return snapshot;
    }

    private (double CpuPercent, double MemoryMb, double PrivateMemoryMb) SampleProcessResources(DateTimeOffset nowUtc)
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
            return (cpuPercent, memoryMb, Math.Round(proc.PrivateMemorySize64 / (1024.0 * 1024.0), 2));
        }
        catch
        {
            return (0.0, 0.0, 0.0);
        }
    }
}
