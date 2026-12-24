using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.FileProviders;
using SecondMonitor.Agent.Capture;
using SecondMonitor.Agent.Configuration;
using SecondMonitor.Agent.Diagnostics;
using SecondMonitor.Agent.Input;
using SecondMonitor.Agent.Networking;
using SecondMonitor.Agent.Session;
using System.Runtime.InteropServices;
using SecondMonitor.Agent.VirtualDisplay;

if (OperatingSystem.IsWindows())
{
    _ = SetProcessDpiAwarenessContext((nint)(-4)); // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2
}

// Saída em UTF-8: o painel (desktop-host) lê as linhas como UTF-8, e na página
// de código do console toda linha com acento era descartada — sumiam
// "Aceleração DXGI ... ATIVA", "Exceção em CaptureFrameAsync" etc.
// Cada linha leva a hora: sem ela, não dava para casar o log com as métricas.
try
{
    var utf8 = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    Console.SetOut(new TimestampedTextWriter(new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true }));
    Console.SetError(new TimestampedTextWriter(new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true }));
}
catch
{
    // Sem saída padrão: segue com o console padrão.
}

if (args.Contains("--minimized", StringComparer.OrdinalIgnoreCase))
{
    WindowVisibilityController.HideConsoleWindow();
}

if (args.Any(a => a.Equals("--autostart", StringComparison.OrdinalIgnoreCase)))
{
    var autoStartMgr = new WindowsRegistryAutoStartManager();
    int autoStartIdx = Array.FindIndex(args, a => a.Equals("--autostart", StringComparison.OrdinalIgnoreCase));
    string action = autoStartIdx + 1 < args.Length ? args[autoStartIdx + 1].ToLowerInvariant() : "status";
    string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "SecondMonitor.Agent.exe");

    switch (action)
    {
        case "enable":
            bool enabled = autoStartMgr.EnableAutoStart(exePath, "--minimized");
            Console.WriteLine(enabled
                ? $"[AutoStart] Sucesso: Inicializacao automatica habilitada para '{exePath}'."
                : "[AutoStart] Falha: Nao foi possivel acessar a chave de registro HKCU.");
            return;

        case "disable":
            bool disabled = autoStartMgr.DisableAutoStart();
            Console.WriteLine(disabled
                ? "[AutoStart] Sucesso: Inicializacao automatica desabilitada."
                : "[AutoStart] Falha ao desabilitar inicializacao automatica.");
            return;

        case "status":
        default:
            bool isEnabled = autoStartMgr.IsAutoStartEnabled();
            string? currentCmd = autoStartMgr.GetCurrentRegistrationCommand();
            Console.WriteLine($"[AutoStart] Status: {(isEnabled ? "Habilitado" : "Desabilitado")}");
            if (isEnabled && !string.IsNullOrWhiteSpace(currentCmd))
            {
                Console.WriteLine($"[AutoStart] Comando Registrado: {currentCmd}");
            }
            return;
    }
}

// O agente divide o PC com jogos. Em prioridade normal, uma cena pesada tomava
// o tempo de captura e encode e o stream caia para 18-36 FPS (metricas reais).
// AboveNormal vale tambem para as threads nativas do libvpx.
try
{
    using var currentProcess = System.Diagnostics.Process.GetCurrentProcess();
    currentProcess.PriorityClass = System.Diagnostics.ProcessPriorityClass.AboveNormal;
}
catch
{
    // sem permissao para mudar a prioridade: segue em Normal
}

var builder = WebApplication.CreateBuilder(args);

var agentOptions = builder.Configuration.GetSection(AgentOptions.SectionName).Get<AgentOptions>() ?? new AgentOptions();
builder.Services.AddSingleton(agentOptions);
builder.Services.AddSingleton<IAutoStartManager, WindowsRegistryAutoStartManager>();
builder.Services.AddSingleton<IPairedDeviceStore>(_ => new PairedDeviceStore(agentOptions.PairedDevicesFilePath));
builder.Services.AddSingleton(sp => new PairingPinManager(TimeSpan.FromMinutes(agentOptions.PinExpirationMinutes)));
builder.Services.AddSingleton<AuthRateLimiter>();
builder.Services.AddSingleton<SessionManager>();
builder.Services.AddSingleton<IceServerConfigurationService>();
builder.Services.AddSingleton<CompositeScreenCaptureFactory>();
builder.Services.AddSingleton<IScreenCaptureSource>(sp => sp.GetRequiredService<CompositeScreenCaptureFactory>().CreateCaptureSource());
builder.Services.AddSingleton<IVirtualDisplayDriverAdapter, CompositeVirtualDisplayAdapter>();
builder.Services.AddSingleton<IDisplayTopologyConfigurator, Win32DisplayTopologyConfigurator>();
builder.Services.AddSingleton<IPcMonitorPresence, Win32PcMonitorPresence>();
builder.Services.AddSingleton<IVirtualDisplayController, VirtualDisplayLifecycleManager>();
builder.Services.AddSingleton<PressedInputStateTracker>();
builder.Services.AddSingleton<ILowLevelInputSender, Win32LowLevelInputSender>();
builder.Services.AddSingleton<IInputCommandChannel, InputCommandChannel>();
builder.Services.AddSingleton<PerformanceMetricsCollector>();
builder.Services.AddSingleton(sp => new SessionEventLog(sp.GetRequiredService<PerformanceMetricsCollector>().LogDirectory));
builder.Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(agentOptions));
builder.Services.AddSingleton(_ => new HttpClient { Timeout = TimeSpan.FromSeconds(12) });
builder.Services.AddSingleton(sp => new SecondMonitor.Agent.Networking.CloudflareTurnService(
    agentOptions,
    sp.GetRequiredService<HttpClient>()));
builder.Services.AddSingleton<ITurnCredentialsProvider, TurnCredentialsProvider>();
builder.Services.AddSingleton<SecondMonitor.Agent.Streaming.IAdaptiveQualityController, SecondMonitor.Agent.Streaming.AdaptiveQualityController>();
builder.Services.AddSingleton<IIceRestartCoordinator, IceRestartCoordinator>();
builder.Services.AddSingleton<IVideoStreamSessionFactory, SipsorceryVideoStreamSessionFactory>();
builder.Services.AddSingleton<SignalingWebSocketHandler>();
builder.Services.AddSingleton<AgentConsoleCommandProcessor>();
builder.Services.AddSingleton<GracefulShutdownCoordinator>();
builder.Services.AddSingleton<AgentSetupDiagnostics>();

builder.WebHost.ConfigureKestrel(serverOptions =>
{
    if (builder.Environment.IsEnvironment("Testing"))
    {
        return;
    }

    serverOptions.Listen(IPAddress.Any, agentOptions.HttpPort, listenOptions =>
    {
        if (!string.IsNullOrWhiteSpace(agentOptions.TlsCertificatePath) && File.Exists(agentOptions.TlsCertificatePath))
        {
            listenOptions.UseHttps(agentOptions.TlsCertificatePath, agentOptions.TlsCertificatePassword);
        }
    });
});

var app = builder.Build();

if (args.Any(a => a.Equals("--check-setup", StringComparison.OrdinalIgnoreCase)))
{
    var diagnostics = app.Services.GetRequiredService<AgentSetupDiagnostics>();
    var report = diagnostics.RunDiagnosticsAsync().GetAwaiter().GetResult();
    Console.WriteLine(report.FormatConsoleReport());
    Environment.ExitCode = report.AllCriticalChecksPassed ? 0 : 1;
    return;
}

app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(5)
});

// Serve web-client static files when present (checks content root, base directory and walks upwards)
static (string? PublicDir, string? SrcDir) FindWebClientDirs(string[] searchRoots)
{
    foreach (var root in searchRoots)
    {
        var dir = new DirectoryInfo(root);
        while (dir != null && dir.Exists)
        {
            string candPublic = Path.Combine(dir.FullName, "web-client", "public");
            string candSrc = Path.Combine(dir.FullName, "web-client", "src");
            if (Directory.Exists(candPublic))
            {
                return (candPublic, Directory.Exists(candSrc) ? candSrc : null);
            }
            dir = dir.Parent;
        }
    }
    return (null, null);
}

var (webClientPublic, webClientSrc) = FindWebClientDirs(new[]
{
    app.Environment.ContentRootPath,
    AppContext.BaseDirectory
});

if (!string.IsNullOrEmpty(webClientPublic) && Directory.Exists(webClientPublic))
{
    var publicProvider = new PhysicalFileProvider(webClientPublic);
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = publicProvider });
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = publicProvider,
        OnPrepareResponse = ctx =>
        {
            ctx.Context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
            ctx.Context.Response.Headers.Pragma = "no-cache";
            ctx.Context.Response.Headers.Expires = "0";
        }
    });
}

if (!string.IsNullOrEmpty(webClientSrc) && Directory.Exists(webClientSrc))
{
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = new PhysicalFileProvider(webClientSrc),
        RequestPath = "/src",
        OnPrepareResponse = ctx =>
        {
            ctx.Context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
            ctx.Context.Response.Headers.Pragma = "no-cache";
            ctx.Context.Response.Headers.Expires = "0";
        }
    });
}

app.MapGet("/api/health", (SessionManager sessionManager, IInputCommandChannel inputChannel, IVirtualDisplayController virtualDisplay) =>
{
    var driverStatus = virtualDisplay.GetDriverStatus();
    return Results.Ok(new
    {
        status = "ok",
        sessionState = sessionManager.CurrentState.ToString(),
        captureActive = sessionManager.IsCaptureAllowed,
        inputEnabled = inputChannel.IsEnabled,
        virtualDisplaySupported = driverStatus.IsAvailable,
        virtualDisplayDriverName = driverStatus.DriverName,
        virtualDisplayActive = virtualDisplay.IsVirtualDisplayActive,
        activeVirtualDisplayIndex = virtualDisplay.ActiveVirtualDisplayIndex
    });
});

app.MapGet("/api/setup-status", async (AgentSetupDiagnostics diagnostics) =>
{
    var report = await diagnostics.RunDiagnosticsAsync(isAlreadyListening: true);
    return Results.Ok(report);
});

app.MapGet("/api/pin", (PairingPinManager pinManager, HttpContext context) =>
{
    var remoteIp = context.Connection.RemoteIpAddress;
    if (remoteIp is not null && !IPAddress.IsLoopback(remoteIp))
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    var now = DateTimeOffset.UtcNow;
    string pin = pinManager.GetActivePin(now) ?? pinManager.GenerateNewPin(now);
    return Results.Ok(new
    {
        pin,
        expiresAtUtc = pinManager.GetActivePinExpiration(now)
    });
});

app.Map("/ws/signaling", async context =>
{
    var handler = context.RequestServices.GetRequiredService<SignalingWebSocketHandler>();
    string? origin = context.Request.Headers.Origin.FirstOrDefault();
    string host = context.Request.Headers.Host.ToString();

    if (!handler.IsOriginAllowed(origin, host))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsync("Forbidden Origin");
        return;
    }

    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsync("WebSocket connection required");
        return;
    }

    using var webSocket = await context.WebSockets.AcceptWebSocketAsync();
    await handler.HandleWebSocketConnectionAsync(context, webSocket, context.RequestAborted);
});

// Background timer to evaluate disconnect grace period, token expiration, anti-stuck keys idle watchdog, and IDD watchdog ping
var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
var sessionManager = app.Services.GetRequiredService<SessionManager>();
var pinManager = app.Services.GetRequiredService<PairingPinManager>();
var inputChannel = app.Services.GetRequiredService<IInputCommandChannel>();
var virtualDisplayController = app.Services.GetRequiredService<IVirtualDisplayController>();
var shutdownCoordinator = app.Services.GetRequiredService<GracefulShutdownCoordinator>();

lifetime.ApplicationStopping.Register(() =>
{
    shutdownCoordinator.InitiateShutdownAsync("ApplicationStopping").GetAwaiter().GetResult();
});

var eventLog = app.Services.GetRequiredService<SessionEventLog>();
sessionManager.OnStateChanged += (state, reason) => eventLog.Write($"[session] {state}: {reason}");
_ = Task.Run(async () =>
{
    int watchdogMs = Math.Clamp(agentOptions.VirtualDisplayWatchdogIntervalMs, 200, 1000);
    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(watchdogMs));
    long waitingSince = System.Diagnostics.Stopwatch.GetTimestamp();
    while (await timer.WaitForNextTickAsync(lifetime.ApplicationStopping))
    {
        // Um laço que devia acordar a cada 0,5 s e demorou segundos: o processo
        // inteiro parou (memória paginada, PC suspenso). É o que derruba a conexão.
        TimeSpan waited = System.Diagnostics.Stopwatch.GetElapsedTime(waitingSince);
        if (waited > TimeSpan.FromSeconds(2))
        {
            eventLog.Write($"[vigia] o agente ficou {waited.TotalSeconds:F1} s parado");
        }

        // Uma exceção aqui encerrava o laço em silêncio: sessão caída nunca mais
        // era limpa e o monitor virtual ficava sem o sinal que o mantém ligado.
        try
        {
            DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
            await sessionManager.EvaluateRecoveryDeadlineAsync(nowUtc);
            inputChannel.EvaluateIdleWatchdog(nowUtc);
            await virtualDisplayController.TickWatchdogAsync(lifetime.ApplicationStopping);
        }
        catch (Exception ex) when (!lifetime.ApplicationStopping.IsCancellationRequested)
        {
            eventLog.Write($"[vigia] falha: {ex.GetType().Name}: {ex.Message}");
        }

        waitingSince = System.Diagnostics.Stopwatch.GetTimestamp();
    }
});

// Monitor do PC desligado no meio da sessão. Laço próprio: plugar o monitor
// virtual leva segundos, e o de cima solta teclas presas e encerra sessões.
var signalingHandler = app.Services.GetRequiredService<SignalingWebSocketHandler>();
_ = Task.Run(async () =>
{
    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(VirtualDisplayLifecycleManager.PcMonitorCheckIntervalMs));
    while (await timer.WaitForNextTickAsync(lifetime.ApplicationStopping))
    {
        try
        {
            await signalingHandler.CheckPcMonitorAsync(lifetime.ApplicationStopping);
        }
        catch (Exception ex) when (!lifetime.ApplicationStopping.IsCancellationRequested)
        {
            Console.Error.WriteLine($"[monitor] falha ao conferir o monitor do PC: {ex.GetType().Name}: {ex.Message}");
        }
    }
});

// Generate initial one-time pairing PIN on startup
string initialPin = pinManager.GenerateNewPin(DateTimeOffset.UtcNow);
string scheme = !string.IsNullOrWhiteSpace(agentOptions.TlsCertificatePath) ? "https" : "http";
string localIps = string.Join(", ", Dns.GetHostEntry(Dns.GetHostName()).AddressList
    .Where(ip => ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip))
    .Select(ip => $"{scheme}://{ip}:{agentOptions.HttpPort}"));
var vddStartupStatus = virtualDisplayController.GetDriverStatus();

app.Logger.LogInformation("==========================================================");
app.Logger.LogInformation(" SecondMonitor.Agent (M1 + M2 + M3 + M4) Ready");
app.Logger.LogInformation(" URLs LAN : {Urls}", string.IsNullOrWhiteSpace(localIps) ? $"{scheme}://localhost:{agentOptions.HttpPort}" : localIps);
app.Logger.LogInformation(" PIN One-Time (expira em {Min} min): {Pin}", agentOptions.PinExpirationMinutes, initialPin);
app.Logger.LogInformation(" Monitor Virtual IDD: {Driver} (Disponível={Available})", vddStartupStatus.DriverName, vddStartupStatus.IsAvailable);
app.Logger.LogInformation(" Comandos Console: [P] Novo PIN | [R] Revogar Sessão | [I] Controle Remoto | [V] Monitor Virtual | [S] Status");
app.Logger.LogInformation("==========================================================");

if (!Console.IsInputRedirected)
{
    var cmdProcessor = app.Services.GetRequiredService<AgentConsoleCommandProcessor>();
    _ = Task.Run(async () =>
    {
        while (!lifetime.ApplicationStopping.IsCancellationRequested)
        {
            if (Console.KeyAvailable)
            {
                var key = Console.ReadKey(intercept: true);
                string output = await cmdProcessor.ExecuteCommandAsync(key.KeyChar);
                app.Logger.LogInformation("{Output}", output);
            }
            await Task.Delay(100, lifetime.ApplicationStopping);
        }
    });
}

app.Run();

public partial class Program
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetProcessDpiAwarenessContext(nint dpiContext);
}
