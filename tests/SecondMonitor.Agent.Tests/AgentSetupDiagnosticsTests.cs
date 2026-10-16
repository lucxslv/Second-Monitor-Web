using SecondMonitor.Agent.Capture;
using SecondMonitor.Agent.Configuration;
using SecondMonitor.Agent.Diagnostics;
using SecondMonitor.Agent.VirtualDisplay;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public sealed class AgentSetupDiagnosticsTests
{
    private sealed class MockVirtualDisplayDriverAdapter : IVirtualDisplayDriverAdapter
    {
        private readonly bool _available;

        public MockVirtualDisplayDriverAdapter(bool available, string driverName = "Mock VDD")
        {
            _available = available;
            DriverName = driverName;
        }

        public string DriverName { get; }

        public VirtualDisplayDriverStatus Probe() =>
            new(_available, DriverName, _available ? "Driver operacional." : "Driver não instalado.");

        public Task<int?> PlugMonitorAsync(CancellationToken ct) => Task.FromResult<int?>(null);

        public Task<bool> UnplugMonitorAsync(int slotIndex, CancellationToken ct) => Task.FromResult(true);

        public Task<bool> PingWatchdogAsync(int slotIndex, CancellationToken ct) => Task.FromResult(true);
    }

    [Fact]
    public async Task RunDiagnosticsAsync_WhenAllComponentsOk_ReturnsHealthyReport()
    {
        var options = new AgentOptions { HttpPort = 5000 };
        var driver = new MockVirtualDisplayDriverAdapter(available: true, "Parsec VDD");

        var diagnostics = new AgentSetupDiagnostics(
            options,
            driverAdapter: driver,
            captureFactory: null,
            portChecker: _ => true,
            firewallChecker: _ => true);

        var report = await diagnostics.RunDiagnosticsAsync();

        Assert.True(report.AllCriticalChecksPassed);
        Assert.Equal(4, report.Checks.Count);

        var portCheck = report.Checks.First(c => c.Name.Contains("Porta"));
        Assert.True(portCheck.IsOk);

        var firewallCheck = report.Checks.First(c => c.Name.Contains("Firewall"));
        Assert.True(firewallCheck.IsOk);

        var driverCheck = report.Checks.First(c => c.Name.Contains("Driver"));
        Assert.True(driverCheck.IsOk);

        var captureCheck = report.Checks.First(c => c.Name.Contains("Captura"));
        Assert.True(captureCheck.IsOk);
    }

    [Fact]
    public async Task RunDiagnosticsAsync_WhenPortOccupied_ReturnsCriticalFailure()
    {
        var options = new AgentOptions { HttpPort = 5000 };
        var driver = new MockVirtualDisplayDriverAdapter(available: true);

        var diagnostics = new AgentSetupDiagnostics(
            options,
            driverAdapter: driver,
            captureFactory: null,
            portChecker: _ => false,
            firewallChecker: _ => true);

        var report = await diagnostics.RunDiagnosticsAsync();

        Assert.False(report.AllCriticalChecksPassed);
        var portCheck = report.Checks.First(c => c.Name.Contains("Porta"));
        Assert.False(portCheck.IsOk);
        Assert.NotNull(portCheck.Recommendation);
    }

    [Fact]
    public async Task RunDiagnosticsAsync_WhenDriverNotInstalled_CriticalStillPassesWithWarning()
    {
        var options = new AgentOptions { HttpPort = 5000 };
        var driver = new MockVirtualDisplayDriverAdapter(available: false, "Nenhum");

        var diagnostics = new AgentSetupDiagnostics(
            options,
            driverAdapter: driver,
            captureFactory: null,
            portChecker: _ => true,
            firewallChecker: _ => false);

        var report = await diagnostics.RunDiagnosticsAsync();

        Assert.True(report.AllCriticalChecksPassed);
        var driverCheck = report.Checks.First(c => c.Name.Contains("Driver"));
        Assert.False(driverCheck.IsOk);

        var firewallCheck = report.Checks.First(c => c.Name.Contains("Firewall"));
        Assert.False(firewallCheck.IsOk);
    }

    [Fact]
    public void FormatConsoleReport_ProducesReadableOutputWithStatusSymbols()
    {
        var checks = new List<SetupCheckResult>
        {
            new("Porta HTTP", true, "Livre", null, IsCritical: true),
            new("Driver IDD", false, "Não instalado", "Instale o driver", IsCritical: false)
        };
        var report = new SetupDiagnosticsReport(true, checks);

        string output = report.FormatConsoleReport();

        Assert.Contains("[OK]", output);
        Assert.Contains("[AVISO]", output);
        Assert.Contains("Instale o driver", output);
    }

    [Fact]
    public async Task RunDiagnosticsAsync_WhenAlreadyListening_ReportsPortOk()
    {
        var options = new AgentOptions { HttpPort = 5000 };
        var driver = new MockVirtualDisplayDriverAdapter(available: true);

        // portChecker returns false (meaning port cannot be bound because Kestrel is using it)
        var diagnostics = new AgentSetupDiagnostics(
            options,
            driverAdapter: driver,
            captureFactory: null,
            portChecker: _ => false,
            firewallChecker: _ => true);

        var report = await diagnostics.RunDiagnosticsAsync(isAlreadyListening: true);

        Assert.True(report.AllCriticalChecksPassed);
        var portCheck = report.Checks.First(c => c.Name.Contains("Porta"));
        Assert.True(portCheck.IsOk);
        Assert.Contains("em escuta ativa", portCheck.Details);
    }
}
