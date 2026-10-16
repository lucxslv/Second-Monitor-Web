using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;

namespace SecondMonitor.Agent.VirtualDisplay;

/// <summary>
/// Adaptador Named Pipe para o driver IDD próprio (SecondMonitor Custom IDD em virtual-display/driver/).
/// Protocolo textual linha a linha:
/// - "PLUG" -> "OK:<slotIndex>"
/// - "PING:<slotIndex>" -> "OK:<slotIndex>"
/// - "UNPLUG:<slotIndex>" -> "OK:<slotIndex>"
/// </summary>
public sealed class CustomIddPipeDriverAdapter : IVirtualDisplayDriverAdapter
{
    public const string DefaultPipeName = "SecondMonitorIddControl";

    private readonly string _pipeName;
    private readonly int _connectTimeoutMs;

    public CustomIddPipeDriverAdapter(
        string pipeName = DefaultPipeName,
        int connectTimeoutMs = 150)
    {
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? DefaultPipeName : pipeName.Trim();
        _connectTimeoutMs = Math.Max(20, connectTimeoutMs);
    }

    public string DriverName => "SecondMonitor Custom IDD";

    public VirtualDisplayDriverStatus Probe()
    {
        string fullPipePath = $@"\\.\pipe\{_pipeName}";
        if (WaitNamedPipeW(fullPipePath, (uint)_connectTimeoutMs))
        {
            return new VirtualDisplayDriverStatus(true, DriverName, $"Named Pipe {fullPipePath} ativo.");
        }

        return new VirtualDisplayDriverStatus(
            false,
            DriverName,
            $"Named Pipe {fullPipePath} indisponível (driver IDD não iniciado).");
    }

    public async Task<int?> PlugMonitorAsync(CancellationToken ct)
    {
        string? response = await SendCommandAsync("PLUG", ct).ConfigureAwait(false);
        if (response is not null &&
            response.StartsWith("OK:", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(response.AsSpan(3), out int slotIndex) &&
            slotIndex >= 0)
        {
            return slotIndex;
        }

        return null;
    }

    public async Task<bool> UnplugMonitorAsync(int slotIndex, CancellationToken ct)
    {
        string? response = await SendCommandAsync($"UNPLUG:{slotIndex}", ct).ConfigureAwait(false);
        return response is not null && response.StartsWith("OK", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<bool> PingWatchdogAsync(int slotIndex, CancellationToken ct)
    {
        string? response = await SendCommandAsync($"PING:{slotIndex}", ct).ConfigureAwait(false);
        return response is not null && response.StartsWith("OK", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<string?> SendCommandAsync(string command, CancellationToken ct)
    {
        try
        {
            await using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(_connectTimeoutMs, ct).ConfigureAwait(false);

            byte[] requestBytes = Encoding.UTF8.GetBytes(command + "\n");
            await client.WriteAsync(requestBytes, ct).ConfigureAwait(false);
            await client.FlushAsync(ct).ConfigureAwait(false);

            using var reader = new StreamReader(client, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 256, leaveOpen: true);
            return await reader.ReadLineAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WaitNamedPipeW(string lpNamedPipeName, uint nTimeOut);
}
