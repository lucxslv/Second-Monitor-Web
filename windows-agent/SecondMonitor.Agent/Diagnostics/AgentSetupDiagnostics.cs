using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using SecondMonitor.Agent.Capture;
using SecondMonitor.Agent.Configuration;
using SecondMonitor.Agent.VirtualDisplay;

namespace SecondMonitor.Agent.Diagnostics;

public sealed record SetupCheckResult(
    string Name,
    bool IsOk,
    string Details,
    string? Recommendation = null,
    bool IsCritical = true);

public sealed record SetupDiagnosticsReport(
    bool AllCriticalChecksPassed,
    IReadOnlyList<SetupCheckResult> Checks)
{
    public string FormatConsoleReport()
    {
        var sb = new StringBuilder();
        sb.AppendLine("==========================================================");
        sb.AppendLine(" Diagnóstico de Pré-Voo do SecondMonitor.Agent");
        sb.AppendLine("==========================================================");
        foreach (var check in Checks)
        {
            string tag = check.IsOk ? "[OK]" : (check.IsCritical ? "[FALHA]" : "[AVISO]");
            sb.AppendLine($"{tag,-8} {check.Name}: {check.Details}");
            if (!check.IsOk && !string.IsNullOrWhiteSpace(check.Recommendation))
            {
                sb.AppendLine($"         -> Recomendação: {check.Recommendation}");
            }
        }
        sb.AppendLine("==========================================================");
        sb.AppendLine(AllCriticalChecksPassed
            ? "Resultado: Todos os pré-requisitos essenciais foram atendidos."
            : "Resultado: FALHA nos pré-requisitos críticos. O agente pode não funcionar corretamente.");
        sb.AppendLine("==========================================================");
        return sb.ToString();
    }
}

public sealed class AgentSetupDiagnostics
{
    private readonly AgentOptions _options;
    private readonly IVirtualDisplayDriverAdapter? _driverAdapter;
    private readonly CompositeScreenCaptureFactory? _captureFactory;
    private readonly Func<int, bool> _portChecker;
    private readonly Func<int, bool> _firewallChecker;

    public AgentSetupDiagnostics(
        AgentOptions options,
        IVirtualDisplayDriverAdapter? driverAdapter = null,
        CompositeScreenCaptureFactory? captureFactory = null,
        Func<int, bool>? portChecker = null,
        Func<int, bool>? firewallChecker = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _driverAdapter = driverAdapter;
        _captureFactory = captureFactory;
        _portChecker = portChecker ?? DefaultCheckPortAvailable;
        _firewallChecker = firewallChecker ?? DefaultCheckFirewallRule;
    }

    public async Task<SetupDiagnosticsReport> RunDiagnosticsAsync(bool isAlreadyListening = false, CancellationToken ct = default)
    {
        var checks = new List<SetupCheckResult>();

        // 1. Checagem de Porta HTTP / WebSocket
        bool portOk = isAlreadyListening || _portChecker(_options.HttpPort);
        checks.Add(new SetupCheckResult(
            Name: $"Porta HTTP/WS ({_options.HttpPort})",
            IsOk: portOk,
            Details: isAlreadyListening
                ? $"Porta {_options.HttpPort} está em escuta ativa pelo Agente."
                : (portOk
                    ? $"Porta {_options.HttpPort} está livre para escuta local."
                    : $"Porta {_options.HttpPort} já está em uso ou inacessível."),
            Recommendation: portOk
                ? null
                : $"Feche a aplicação que está ocupando a porta {_options.HttpPort} ou inicie o agente com uma porta alternativa (ex: --port 5001).",
            IsCritical: true));

        // 2. Checagem de Regra de Firewall do Windows
        bool firewallOk = _firewallChecker(_options.HttpPort);
        checks.Add(new SetupCheckResult(
            Name: "Firewall do Windows",
            IsOk: firewallOk,
            Details: firewallOk
                ? $"Regra de entrada para conexões na porta {_options.HttpPort} está ativa."
                : $"Nenhuma regra explícita de firewall encontrada para SecondMonitorAgent na porta {_options.HttpPort}.",
            Recommendation: firewallOk
                ? null
                : $"Execute 'scripts\\setup.ps1' ou 'netsh advfirewall firewall add rule name=\"SecondMonitorAgent\" dir=in action=allow protocol=TCP localport={_options.HttpPort}' como Administrador para permitir acesso via Chromebook.",
            IsCritical: false));

        // 3. Checagem do Driver IDD de Monitor Virtual
        if (_driverAdapter is not null)
        {
            var driverStatus = _driverAdapter.Probe();
            checks.Add(new SetupCheckResult(
                Name: $"Driver Monitor Virtual ({driverStatus.DriverName})",
                IsOk: driverStatus.IsAvailable,
                Details: driverStatus.Details,
                Recommendation: driverStatus.IsAvailable
                    ? null
                    : "Instale o driver Parsec VDD executando 'virtual-display/install-driver.ps1' ou utilize modo de espelhamento.",
                IsCritical: false));
        }
        else
        {
            checks.Add(new SetupCheckResult(
                Name: "Driver Monitor Virtual (IDD)",
                IsOk: false,
                Details: "Adaptador de driver IDD não registrado no contêiner de serviços.",
                Recommendation: "Verifique o registro do serviço IVirtualDisplayDriverAdapter.",
                IsCritical: false));
        }

        // 4. Checagem de Captura Gráfica Primária
        bool captureOk = true;
        string captureDetails = "Captura de tela gráfica operacional.";
        string? captureRecommendation = null;

        if (_captureFactory is not null)
        {
            try
            {
                using var source = _captureFactory.CreateCaptureSource();
                var displays = source.GetAvailableDisplays();
                captureDetails = $"Fonte de captura ({source.GetType().Name}) operacional. Monitores detectados: {displays.Count}.";
            }
            catch (Exception ex)
            {
                captureOk = false;
                captureDetails = $"Falha ao inicializar fonte de captura: {ex.Message}";
                captureRecommendation = "Certifique-se de que o Desktop do Windows está desbloqueado e que há um monitor ativo.";
            }
        }

        checks.Add(new SetupCheckResult(
            Name: "Captura Gráfica Primária",
            IsOk: captureOk,
            Details: captureDetails,
            Recommendation: captureRecommendation,
            IsCritical: true));

        bool allCritical = checks.Where(c => c.IsCritical).All(c => c.IsOk);
        return await Task.FromResult(new SetupDiagnosticsReport(allCritical, checks));
    }

    private static bool DefaultCheckPortAvailable(int port)
    {
        try
        {
            var listener = new TcpListener(IPAddress.Any, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool DefaultCheckFirewallRule(int port)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return true;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "netsh",
                Arguments = "advfirewall firewall show rule name=\"SecondMonitorAgent\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc is null) return false;
            string stdout = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(1500);
            return proc.ExitCode == 0 && stdout.Contains("SecondMonitorAgent");
        }
        catch
        {
            return false;
        }
    }
}
