using System.IO.Pipes;
using System.Text;
using SecondMonitor.Agent.Capture;
using SecondMonitor.Agent.VirtualDisplay;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public sealed class VirtualDisplayAdapterAndTopologyTests
{
    private sealed class StubAdapter : IVirtualDisplayDriverAdapter
    {
        private readonly bool _available;
        public string DriverName { get; }
        public int PlugCalls { get; private set; }
        public int UnplugCalls { get; private set; }
        public int PingCalls { get; private set; }

        public StubAdapter(string name, bool available)
        {
            DriverName = name;
            _available = available;
        }

        public VirtualDisplayDriverStatus Probe() =>
            new(_available, DriverName, _available ? "Ready" : "Not installed");

        public Task<int?> PlugMonitorAsync(CancellationToken ct)
        {
            if (!_available) return Task.FromResult<int?>(null);
            PlugCalls++;
            return Task.FromResult<int?>(0);
        }

        public Task<bool> UnplugMonitorAsync(int slotIndex, CancellationToken ct)
        {
            UnplugCalls++;
            return Task.FromResult(_available);
        }

        public Task<bool> PingWatchdogAsync(int slotIndex, CancellationToken ct)
        {
            PingCalls++;
            return Task.FromResult(_available);
        }
    }

    [Fact]
    public async Task CompositeVirtualDisplayAdapter_SelectsFirstAvailableBackend_OrReportsUnavailable()
    {
        var unavailable = new StubAdapter("Parsec Virtual Display Adapter", available: false);
        var available = new StubAdapter("SecondMonitor Custom IDD", available: true);

        var composite = new CompositeVirtualDisplayAdapter([unavailable, available]);
        var status = composite.Probe();

        Assert.True(status.IsAvailable);
        Assert.Equal("SecondMonitor Custom IDD", status.DriverName);

        int? slot = await composite.PlugMonitorAsync(CancellationToken.None);
        Assert.Equal(0, slot);
        Assert.Equal(0, unavailable.PlugCalls);
        Assert.Equal(1, available.PlugCalls);

        Assert.True(await composite.PingWatchdogAsync(0, CancellationToken.None));
        Assert.Equal(1, available.PingCalls);

        Assert.True(await composite.UnplugMonitorAsync(0, CancellationToken.None));
        Assert.Equal(1, available.UnplugCalls);
    }

    [Fact]
    public void CalculateExtendedBounds_RightAndLeftPlacement_PositionsAdjacentToPrimaryMonitor()
    {
        var primary = new DisplayInfo(0, @"\\.\DISPLAY1", 1920, 1080, 0, 0, true);

        // Review Focus #4: Right placement -> BoundsX = 1920, BoundsY = 0
        var (rightX, rightY) = Win32DisplayTopologyConfigurator.CalculateExtendedBounds(
            primary, 1280, 720, VirtualDisplayPlacement.Right);
        Assert.Equal(1920, rightX);
        Assert.Equal(0, rightY);

        // Review Focus #4: Left placement -> BoundsX = -1280, BoundsY = 0
        var (leftX, leftY) = Win32DisplayTopologyConfigurator.CalculateExtendedBounds(
            primary, 1280, 720, VirtualDisplayPlacement.Left);
        Assert.Equal(-1280, leftX);
        Assert.Equal(0, leftY);

        // Above placement -> BoundsX = 0, BoundsY = -720
        var (aboveX, aboveY) = Win32DisplayTopologyConfigurator.CalculateExtendedBounds(
            primary, 1280, 720, VirtualDisplayPlacement.Above);
        Assert.Equal(0, aboveX);
        Assert.Equal(-720, aboveY);

        // Below placement -> BoundsX = 0, BoundsY = 1080
        var (belowX, belowY) = Win32DisplayTopologyConfigurator.CalculateExtendedBounds(
            primary, 1280, 720, VirtualDisplayPlacement.Below);
        Assert.Equal(0, belowX);
        Assert.Equal(1080, belowY);
    }

    [Fact]
    public void DetectNewlyAttachedDisplay_FindsDisplayAddedAfterPlug()
    {
        var before = new List<DisplayInfo>
        {
            new(0, @"\\.\DISPLAY1", 1920, 1080, 0, 0, true),
        };

        var after = new List<DisplayInfo>
        {
            new(0, @"\\.\DISPLAY1", 1920, 1080, 0, 0, true),
            new(1, @"\\.\DISPLAY2", 1280, 720, 1920, 0, false),
        };

        DisplayInfo? detected = Win32DisplayTopologyConfigurator.DetectNewlyAttachedDisplay(before, after);

        Assert.NotNull(detected);
        Assert.Equal(1, detected!.Index);
        Assert.Equal(@"\\.\DISPLAY2", detected.Name);
    }

    [Fact]
    public void DetectNewlyAttachedDisplay_WhenNoNewDisplayAttached_ReturnsNullEvenIfNonPrimaryDisplaysExist()
    {
        // CRITICAL-2: Máquina com 2 monitores físicos antes da conexão não pode retornar o monitor secundário já existente!
        var before = new List<DisplayInfo>
        {
            new(0, @"\\.\DISPLAY1", 1920, 1080, 0, 0, true),
            new(1, @"\\.\DISPLAY2", 1920, 1080, 1920, 0, false),
        };

        var after = new List<DisplayInfo>
        {
            new(0, @"\\.\DISPLAY1", 1920, 1080, 0, 0, true),
            new(1, @"\\.\DISPLAY2", 1920, 1080, 1920, 0, false),
        };

        DisplayInfo? detected = Win32DisplayTopologyConfigurator.DetectNewlyAttachedDisplay(before, after);
        Assert.Null(detected);
    }

    [Theory]
    [InlineData("DISPLAY1", @"\\.\DISPLAY1")]
    [InlineData(@"\\.\DISPLAY1", @"\\.\DISPLAY1")]
    [InlineData(@"DISPLAY2", @"\\.\DISPLAY2")]
    public void NormalizeWin32DeviceName_EnsuresDoubleBackslashPrefix(string input, string expected)
    {
        // CRITICAL-1: EnumDisplaySettingsExW / ChangeDisplaySettingsExW exigem \\.\DISPLAY prefix
        string normalized = Win32DisplayTopologyConfigurator.NormalizeDeviceName(input);
        Assert.Equal(expected, normalized);
    }

    [Fact]
    public async Task CustomIddPipeDriverAdapter_CommunicatesPlugPingAndUnplugOverNamedPipe()
    {
        string pipeName = $"SecondMonitorIddTestPipe_{Guid.NewGuid():N}";
        // Prazo de conexão folgado: no CI os testes rodam em paralelo e o
        // runner pode demorar a agendar o servidor. O que se testa aqui é o
        // protocolo, não a latência.
        var adapter = new CustomIddPipeDriverAdapter(pipeName, connectTimeoutMs: 5000);

        // Só uma rede de segurança contra travamento; não é o critério do teste.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var receivedCommands = new List<string>();
        var receivedLock = new object();
        byte[] okResponse = Encoding.UTF8.GetBytes("OK:0\n");

        // As 3 instâncias do pipe existem ANTES do primeiro comando. Antes o
        // servidor criava a próxima só depois de fechar a anterior, numa
        // continuação do thread pool: sob carga no CI o PING caía nesse
        // intervalo, o adaptador desistia (null) e o servidor ficava esperando
        // uma 3ª conexão que nunca vinha até o cancelamento.
        var servers = Enumerable.Range(0, 3)
            .Select(_ => new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous))
            .ToList();

        async Task ServeOneCommandAsync(NamedPipeServerStream server)
        {
            await using (server)
            {
                await server.WaitForConnectionAsync(cts.Token);
                using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 256, leaveOpen: true);

                string? line = await reader.ReadLineAsync(cts.Token);
                if (line is null)
                {
                    return;
                }

                // O cliente só manda o próximo comando depois deste OK: a ordem
                // de chegada é a ordem de envio.
                lock (receivedLock)
                {
                    receivedCommands.Add(line);
                }

                try
                {
                    await server.WriteAsync(okResponse, cts.Token);
                    await server.FlushAsync(cts.Token);
                }
                catch (IOException)
                {
                    // Cliente pode fechar o pipe imediatamente após receber a linha OK:0
                }
            }
        }

        var serverTasks = servers.Select(ServeOneCommandAsync).ToArray();

        int? slot = await adapter.PlugMonitorAsync(cts.Token);
        bool pingOk = await adapter.PingWatchdogAsync(slot ?? 0, cts.Token);
        bool unplugOk = await adapter.UnplugMonitorAsync(slot ?? 0, cts.Token);

        await Task.WhenAll(serverTasks);

        Assert.Equal(0, slot);
        Assert.True(pingOk);
        Assert.True(unplugOk);
        Assert.Equal(["PLUG", "PING:0", "UNPLUG:0"], receivedCommands);
    }

    [Fact]
    public void FindUnattachedVirtualDisplayDevice_WhenAllDisplaysAreInPrevious_DoesNotThrow()
    {
        var previous = new List<DisplayInfo>
        {
            new(0, @"\\.\DISPLAY1", 1920, 1080, 0, 0, true),
            new(1, @"\\.\DISPLAY2", 1920, 1080, 1920, 0, false),
            new(2, @"\\.\DISPLAY3", 1920, 1080, 1920, 0, false),
            new(3, @"\\.\DISPLAY4", 1920, 1080, 1920, 0, false),
        };

        string? unattached = Win32DisplayTopologyConfigurator.FindUnattachedVirtualDisplayDevice(previous);
        _ = unattached;
    }
}
