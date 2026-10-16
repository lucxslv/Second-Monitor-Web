using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.FileProviders;
using SecondMonitor.Agent.Capture;
using SecondMonitor.Agent.Configuration;
using SecondMonitor.Agent.Input;
using SecondMonitor.Agent.Networking;
using SecondMonitor.Agent.Session;

var builder = WebApplication.CreateBuilder(args);

var agentOptions = builder.Configuration.GetSection(AgentOptions.SectionName).Get<AgentOptions>() ?? new AgentOptions();
builder.Services.AddSingleton(agentOptions);
builder.Services.AddSingleton(sp => new PairingPinManager(TimeSpan.FromMinutes(agentOptions.PinExpirationMinutes)));
builder.Services.AddSingleton<AuthRateLimiter>();
builder.Services.AddSingleton<SessionManager>();
builder.Services.AddSingleton<IceServerConfigurationService>();
builder.Services.AddSingleton<CompositeScreenCaptureFactory>();
builder.Services.AddSingleton<IScreenCaptureSource>(sp => sp.GetRequiredService<CompositeScreenCaptureFactory>().CreateCaptureSource());
builder.Services.AddSingleton<PressedInputStateTracker>();
builder.Services.AddSingleton<ILowLevelInputSender, Win32LowLevelInputSender>();
builder.Services.AddSingleton<IInputCommandChannel, InputCommandChannel>();
builder.Services.AddSingleton<PerformanceMetricsCollector>();
builder.Services.AddSingleton<IVideoStreamSessionFactory, SipsorceryVideoStreamSessionFactory>();
builder.Services.AddSingleton<SignalingWebSocketHandler>();
builder.Services.AddSingleton<AgentConsoleCommandProcessor>();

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

app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(5)
});

// Serve web-client static files when present
string repoRoot = Path.GetFullPath(Path.Combine(app.Environment.ContentRootPath, "..", ".."));
string webClientPublic = Path.Combine(repoRoot, "web-client", "public");
string webClientSrc = Path.Combine(repoRoot, "web-client", "src");

if (Directory.Exists(webClientPublic))
{
    var publicProvider = new PhysicalFileProvider(webClientPublic);
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = publicProvider });
    app.UseStaticFiles(new StaticFileOptions { FileProvider = publicProvider });
}

if (Directory.Exists(webClientSrc))
{
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = new PhysicalFileProvider(webClientSrc),
        RequestPath = "/src"
    });
}

app.MapGet("/api/health", (SessionManager sessionManager, IInputCommandChannel inputChannel) =>
    Results.Ok(new
    {
        status = "ok",
        sessionState = sessionManager.CurrentState.ToString(),
        captureActive = sessionManager.IsCaptureAllowed,
        inputEnabled = inputChannel.IsEnabled
    }));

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

// Background timer to evaluate disconnect grace period, token expiration and anti-stuck keys idle watchdog
var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
var sessionManager = app.Services.GetRequiredService<SessionManager>();
var pinManager = app.Services.GetRequiredService<PairingPinManager>();
var inputChannel = app.Services.GetRequiredService<IInputCommandChannel>();

_ = Task.Run(async () =>
{
    using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
    while (await timer.WaitForNextTickAsync(lifetime.ApplicationStopping))
    {
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        await sessionManager.EvaluateRecoveryDeadlineAsync(nowUtc);
        inputChannel.EvaluateIdleWatchdog(nowUtc);
    }
});

// Generate initial one-time pairing PIN on startup
string initialPin = pinManager.GenerateNewPin(DateTimeOffset.UtcNow);
string scheme = !string.IsNullOrWhiteSpace(agentOptions.TlsCertificatePath) ? "https" : "http";
string localIps = string.Join(", ", Dns.GetHostEntry(Dns.GetHostName()).AddressList
    .Where(ip => ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip))
    .Select(ip => $"{scheme}://{ip}:{agentOptions.HttpPort}"));

app.Logger.LogInformation("==========================================================");
app.Logger.LogInformation(" SecondMonitor.Agent (M1 + M2) Ready");
app.Logger.LogInformation(" URLs LAN : {Urls}", string.IsNullOrWhiteSpace(localIps) ? $"{scheme}://localhost:{agentOptions.HttpPort}" : localIps);
app.Logger.LogInformation(" PIN One-Time (expira em {Min} min): {Pin}", agentOptions.PinExpirationMinutes, initialPin);
app.Logger.LogInformation(" Comandos Console: [P] Novo PIN | [R] Revogar Sessão | [I] Controle Remoto | [S] Status");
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

public partial class Program { }
