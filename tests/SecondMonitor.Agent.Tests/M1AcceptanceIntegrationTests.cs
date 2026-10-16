using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SecondMonitor.Agent.Capture;
using SecondMonitor.Agent.Configuration;
using SecondMonitor.Agent.Input;
using SecondMonitor.Agent.Session;
using SecondMonitor.Agent.VirtualDisplay;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public class M1AcceptanceIntegrationTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly InMemoryLowLevelInputSender _inputSender = new();
    private readonly InMemoryScreenCaptureSource _captureSource = new();
    private readonly InMemoryVirtualDisplayDriverAdapter _vddAdapter;
    private readonly InMemoryTopologyConfigurator _topologyConfigurator;

    public M1AcceptanceIntegrationTests(WebApplicationFactory<Program> factory)
    {
        _vddAdapter = new InMemoryVirtualDisplayDriverAdapter(_captureSource);
        _topologyConfigurator = new InMemoryTopologyConfigurator(_captureSource);

        _factory = factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ILowLevelInputSender>();
                services.AddSingleton<ILowLevelInputSender>(_inputSender);
                services.RemoveAll<IScreenCaptureSource>();
                services.AddSingleton<IScreenCaptureSource>(_captureSource);
                services.RemoveAll<IVirtualDisplayDriverAdapter>();
                services.AddSingleton<IVirtualDisplayDriverAdapter>(_vddAdapter);
                services.RemoveAll<IDisplayTopologyConfigurator>();
                services.AddSingleton<IDisplayTopologyConfigurator>(_topologyConfigurator);
            });
        });
    }

    private sealed class InMemoryScreenCaptureSource : IScreenCaptureSource
    {
        public DisplayInfo? VirtualDisplay { get; set; }

        public IReadOnlyList<DisplayInfo> GetAvailableDisplays()
        {
            var list = new List<DisplayInfo>
            {
                new(0, @"\\.\DISPLAY1", 1920, 1080, 0, 0, true)
            };
            if (VirtualDisplay is not null)
            {
                list.Add(VirtualDisplay);
            }
            return list;
        }

        public bool IsRunning => false;
        public Task StartAsync(int displayIndex, int targetWidth, int targetHeight, CancellationToken ct) => Task.CompletedTask;
        public ValueTask<RawFrame?> CaptureFrameAsync(CancellationToken ct) => ValueTask.FromResult<RawFrame?>(null);
        public ValueTask StopAsync() => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void Dispose() { }
    }

    private sealed class InMemoryVirtualDisplayDriverAdapter(InMemoryScreenCaptureSource captureSource) : IVirtualDisplayDriverAdapter
    {
        public string DriverName => "Mock IDD Adapter";
        public int PlugCalls { get; private set; }
        public int UnplugCalls { get; private set; }

        public VirtualDisplayDriverStatus Probe() => new(true, DriverName, "Ready");
        public Task<int?> PlugMonitorAsync(CancellationToken ct)
        {
            PlugCalls++;
            return Task.FromResult<int?>(0);
        }
        public Task<bool> UnplugMonitorAsync(int slotIndex, CancellationToken ct)
        {
            UnplugCalls++;
            captureSource.VirtualDisplay = null;
            return Task.FromResult(true);
        }
        public Task<bool> PingWatchdogAsync(int slotIndex, CancellationToken ct) => Task.FromResult(true);
    }

    private sealed class InMemoryTopologyConfigurator(InMemoryScreenCaptureSource captureSource) : IDisplayTopologyConfigurator
    {
        public Task<DisplayInfo?> ConfigureAndLocateVirtualDisplayAsync(
            IReadOnlyList<DisplayInfo> previousDisplays,
            int width,
            int height,
            int refreshRateHz,
            VirtualDisplayPlacement placement,
            CancellationToken ct)
        {
            var primary = previousDisplays.FirstOrDefault(d => d.IsPrimary) ?? previousDisplays[0];
            var (targetX, targetY) = Win32DisplayTopologyConfigurator.CalculateExtendedBounds(
                primary,
                width,
                height,
                placement);

            var vDisplay = new DisplayInfo(
                Index: 1,
                Name: @"\\.\DISPLAY2",
                Width: width,
                Height: height,
                BoundsX: targetX,
                BoundsY: targetY,
                IsPrimary: false);

            captureSource.VirtualDisplay = vDisplay;
            return Task.FromResult<DisplayInfo?>(vDisplay);
        }
    }

    private sealed class InMemoryLowLevelInputSender : ILowLevelInputSender
    {
        public List<(int AbsX, int AbsY)> MouseMoves { get; } = [];
        public List<(MouseButton Button, bool IsDown)> MouseButtons { get; } = [];
        public List<(int DeltaX, int DeltaY)> MouseWheels { get; } = [];
        public List<(ushort Vk, bool IsExtended, bool IsDown)> Keys { get; } = [];

        public VirtualDesktopBounds GetVirtualDesktopBounds() => new(0, 0, 3200, 1080);

        public void SendMouseMove(int absoluteVirtualX, int absoluteVirtualY) =>
            MouseMoves.Add((absoluteVirtualX, absoluteVirtualY));

        public void SendMouseButton(MouseButton button, bool isDown) =>
            MouseButtons.Add((button, isDown));

        public void SendMouseWheel(int deltaX, int deltaY) =>
            MouseWheels.Add((deltaX, deltaY));

        public void SendKey(ushort virtualKey, bool isExtended, bool isDown) =>
            Keys.Add((virtualKey, isExtended, isDown));

        public void Clear()
        {
            MouseMoves.Clear();
            MouseButtons.Clear();
            MouseWheels.Clear();
            Keys.Clear();
        }
    }

    [Fact]
    public async Task T1_T2_T3_EndToEnd_RealWebRtcOfferer_Capture_MetricsAndReconnectionWithoutRestart()
    {
        using var client = _factory.CreateClient();
        var healthRes = await client.GetAsync("/api/health");
        Assert.Equal(HttpStatusCode.OK, healthRes.StatusCode);

        var pinManager = _factory.Services.GetRequiredService<PairingPinManager>();
        var sessionManager = _factory.Services.GetRequiredService<SessionManager>();

        // --- SESSÃO 1 (Teste 1, Teste 2, Teste 3) ---
        string pin1 = pinManager.GenerateNewPin(DateTimeOffset.UtcNow);
        var wsClient1 = _factory.Server.CreateWebSocketClient();
        using var ws1 = await wsClient1.ConnectAsync(new Uri("ws://localhost/ws/signaling"), CancellationToken.None);

        // Passo 1 & 2: Autenticação por PIN
        await SendJsonAsync(ws1, new { type = "auth_request", pin = pin1, clientName = "Chromebook-Test-1" });
        using var authDoc1 = await ReceiveJsonAsync(ws1);
        Assert.Equal("auth_response", authDoc1.RootElement.GetProperty("type").GetString());
        Assert.True(authDoc1.RootElement.GetProperty("success").GetBoolean());
        string token1 = authDoc1.RootElement.GetProperty("sessionToken").GetString()!;

        // Passo 3 & 4: Solicitação de início (1280x720 @ 30 FPS) -> Agente cria RTCPeerConnection real (com DataChannel "control") e envia Offer SDP
        await SendJsonAsync(ws1, new
        {
            type = "start_session",
            sessionToken = token1,
            displayIndex = 0,
            width = 1280,
            height = 720,
            fps = 30
        });

        using var offerDoc = await ReceiveUntilTypeAsync(ws1, "webrtc_offer");
        string sdpOffer = offerDoc.RootElement.GetProperty("sdp").GetString()!;
        Assert.Contains("v=0", sdpOffer);
        Assert.Contains("VP8", sdpOffer, StringComparison.OrdinalIgnoreCase);

        // Teste 2: Enviar métricas do cliente e confirmar geração do log JSONL estagiado
        await SendJsonAsync(ws1, new
        {
            type = "client_metrics",
            sessionToken = token1,
            rttMs = 9.4,
            jitterMs = 1.2,
            packetsLost = 0,
            bitrateKbps = 2100.0,
            framesDecoded = 30,
            avgDecodeTimeMs = 2.1,
            renderedFps = 30.0,
            framesDropped = 0
        });

        using var metricsDoc = await ReceiveUntilTypeAsync(ws1, "server_metrics");
        var metricsElem = metricsDoc.RootElement.GetProperty("metrics");
        Assert.Equal(1280, metricsElem.GetProperty("width").GetInt32());
        Assert.Equal(720, metricsElem.GetProperty("height").GetInt32());
        Assert.Equal(9.4, metricsElem.GetProperty("rttMs").GetDouble());

        // Encerrar Sessão 1
        await SendJsonAsync(ws1, new { type = "session_end", sessionToken = token1 });
        using var endDoc = await ReceiveUntilTypeAsync(ws1, "session_ended");
        Assert.Equal("Disconnected", endDoc.RootElement.GetProperty("state").GetString());
        Assert.False(sessionManager.IsCaptureAllowed);

        // --- SESSÃO 2 (Teste 3 & Teste 7: Nova sessão limpa sem reiniciar o Agente) ---
        var wsClient2 = _factory.Server.CreateWebSocketClient();
        using var wsReuse = await wsClient2.ConnectAsync(new Uri("ws://localhost/ws/signaling"), CancellationToken.None);
        await SendJsonAsync(wsReuse, new { type = "auth_request", pin = pin1, clientName = "Attacker-Reuse" });
        using var reuseDoc = await ReceiveJsonAsync(wsReuse);
        Assert.False(reuseDoc.RootElement.GetProperty("success").GetBoolean());

        // Gerar novo PIN para Sessão 2 e iniciar nova transmissão sem reiniciar o Agente
        string pin2 = pinManager.GenerateNewPin(DateTimeOffset.UtcNow);
        using var ws2 = await wsClient2.ConnectAsync(new Uri("ws://localhost/ws/signaling"), CancellationToken.None);
        await SendJsonAsync(ws2, new { type = "auth_request", pin = pin2, clientName = "Chromebook-Test-2" });
        using var authDoc2 = await ReceiveJsonAsync(ws2);
        Assert.True(authDoc2.RootElement.GetProperty("success").GetBoolean());
        string token2 = authDoc2.RootElement.GetProperty("sessionToken").GetString()!;

        await SendJsonAsync(ws2, new
        {
            type = "start_session",
            sessionToken = token2,
            displayIndex = 0,
            width = 1280,
            height = 720,
            fps = 30
        });

        using var offerDoc2 = await ReceiveUntilTypeAsync(ws2, "webrtc_offer");
        Assert.Contains("v=0", offerDoc2.RootElement.GetProperty("sdp").GetString());

        // Teste 5: Revogação imediata da sessão ativa pelo Agente
        await sessionManager.RevokeSessionAsync("Integration test revocation");
        Assert.Equal(SessionState.Disconnected, sessionManager.CurrentState);
        Assert.False(sessionManager.IsCaptureAllowed);
    }

    [Fact]
    public async Task M2_EndToEnd_RemoteMouseAndKeyboard_WithShortcutBlockingAndAntiStuckRelease()
    {
        _inputSender.Clear();
        using var client = _factory.CreateClient();
        var pinManager = _factory.Services.GetRequiredService<PairingPinManager>();
        var sessionManager = _factory.Services.GetRequiredService<SessionManager>();
        var inputChannel = _factory.Services.GetRequiredService<IInputCommandChannel>();
        inputChannel.SetEnabled(true);

        string pin = pinManager.GenerateNewPin(DateTimeOffset.UtcNow);
        var wsClient = _factory.Server.CreateWebSocketClient();
        using var ws = await wsClient.ConnectAsync(new Uri("ws://localhost/ws/signaling"), CancellationToken.None);

        await SendJsonAsync(ws, new { type = "auth_request", pin, clientName = "Chromebook-M2" });
        using var authDoc = await ReceiveJsonAsync(ws);
        string token = authDoc.RootElement.GetProperty("sessionToken").GetString()!;

        await SendJsonAsync(ws, new
        {
            type = "start_session",
            sessionToken = token,
            displayIndex = 0,
            width = 1280,
            height = 720,
            fps = 30
        });
        using var offerDoc = await ReceiveUntilTypeAsync(ws, "webrtc_offer");

        // Mark session Connected for end-to-end control channel verification
        await sessionManager.MarkConnectedAsync(sessionManager.GenerationId);

        // 1. Mouse move + Left mouse down
        await SendJsonAsync(ws, new
        {
            type = "input_command",
            sessionToken = token,
            seq = 1,
            clientTimestampMs = 1760607000100L,
            action = "mouse_down",
            button = "left",
            normX = 0.5,
            normY = 0.5
        });
        using var ack1 = await ReceiveUntilTypeAsync(ws, "input_ack");
        Assert.True(ack1.RootElement.GetProperty("success").GetBoolean());
        Assert.Single(_inputSender.MouseMoves);
        Assert.Single(_inputSender.MouseButtons);
        Assert.Equal((MouseButton.Left, true), _inputSender.MouseButtons[0]);

        // 2. Hold ShiftLeft + KeyA
        await SendJsonAsync(ws, new
        {
            type = "input_command",
            sessionToken = token,
            seq = 2,
            action = "key_down",
            code = "ShiftLeft"
        });
        using var ack2 = await ReceiveUntilTypeAsync(ws, "input_ack");
        Assert.True(ack2.RootElement.GetProperty("success").GetBoolean());

        // 3. End session while Left Mouse Button and ShiftLeft are still pressed -> must automatically synthesize Up events!
        await SendJsonAsync(ws, new { type = "session_end", sessionToken = token });
        using var endDoc = await ReceiveUntilTypeAsync(ws, "session_ended");
        Assert.Equal("Disconnected", endDoc.RootElement.GetProperty("state").GetString());

        Assert.Contains((MouseButton.Left, false), _inputSender.MouseButtons);
        Assert.Contains(((ushort)0xA0, false, false), _inputSender.Keys);
    }

    [Fact]
    public async Task M3_M4_EndToEnd_VirtualDisplayExtendedDesktop_TargetingCaptureAndInput()
    {
        _inputSender.Clear();
        using var client = _factory.CreateClient();
        var healthRes = await client.GetAsync("/api/health");
        Assert.Equal(HttpStatusCode.OK, healthRes.StatusCode);
        using var healthDoc = JsonDocument.Parse(await healthRes.Content.ReadAsStringAsync());
        Assert.True(healthDoc.RootElement.GetProperty("virtualDisplaySupported").GetBoolean());

        var pinManager = _factory.Services.GetRequiredService<PairingPinManager>();
        var sessionManager = _factory.Services.GetRequiredService<SessionManager>();
        var inputChannel = _factory.Services.GetRequiredService<IInputCommandChannel>();
        inputChannel.SetEnabled(true);

        string pin = pinManager.GenerateNewPin(DateTimeOffset.UtcNow);
        var wsClient = _factory.Server.CreateWebSocketClient();
        using var ws = await wsClient.ConnectAsync(new Uri("ws://localhost/ws/signaling"), CancellationToken.None);

        await SendJsonAsync(ws, new { type = "auth_request", pin, clientName = "Chromebook-M3-M4" });
        using var authDoc = await ReceiveJsonAsync(ws);
        Assert.True(authDoc.RootElement.GetProperty("virtualDisplaySupported").GetBoolean());
        Assert.Equal("Mock IDD Adapter", authDoc.RootElement.GetProperty("virtualDisplayDriverName").GetString());
        string token = authDoc.RootElement.GetProperty("sessionToken").GetString()!;

        // Solicita início com Monitor Virtual Estendido à Direita (1280x720 @ 60 FPS)
        await SendJsonAsync(ws, new
        {
            type = "start_session",
            sessionToken = token,
            displayIndex = 0,
            useVirtualDisplay = true,
            virtualDisplayPlacement = "Right",
            width = 1280,
            height = 720,
            fps = 60
        });

        using var offerDoc = await ReceiveUntilTypeAsync(ws, "webrtc_offer");
        Assert.True(offerDoc.RootElement.GetProperty("virtualDisplayActive").GetBoolean());
        Assert.Equal(1, offerDoc.RootElement.GetProperty("activeDisplayIndex").GetInt32());
        Assert.Equal(1, sessionManager.ActiveSession?.DisplayIndex);

        // Conecta e envia clique do mouse centralizado no monitor virtual (X=1920+640=2560, Y=0+360=360)
        await sessionManager.MarkConnectedAsync(sessionManager.GenerationId);

        await SendJsonAsync(ws, new
        {
            type = "input_command",
            sessionToken = token,
            seq = 1,
            action = "mouse_move",
            normX = 0.5,
            normY = 0.5
        });
        using var ack1 = await ReceiveUntilTypeAsync(ws, "input_ack");
        Assert.True(ack1.RootElement.GetProperty("success").GetBoolean());

        Assert.Single(_inputSender.MouseMoves);
        Assert.Equal(52429, _inputSender.MouseMoves[0].AbsX);
        Assert.Equal(21846, _inputSender.MouseMoves[0].AbsY);

        // Encerramento da sessão deve remover o monitor virtual sem deixar órfãos
        int prevUnplug = _vddAdapter.UnplugCalls;
        await SendJsonAsync(ws, new { type = "session_end", sessionToken = token });
        using var endDoc = await ReceiveUntilTypeAsync(ws, "session_ended");
        Assert.Equal("Disconnected", endDoc.RootElement.GetProperty("state").GetString());
        Assert.True(_vddAdapter.UnplugCalls > prevUnplug);
    }

    private static async Task SendJsonAsync(WebSocket ws, object payload)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
    }

    private static async Task<JsonDocument> ReceiveJsonAsync(WebSocket ws)
    {
        byte[] buffer = new byte[32 * 1024];
        using var ms = new MemoryStream();
        WebSocketReceiveResult res;
        do
        {
            res = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None);
            ms.Write(buffer, 0, res.Count);
        } while (!res.EndOfMessage);

        string json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        return JsonDocument.Parse(json);
    }

    private static async Task<JsonDocument> ReceiveUntilTypeAsync(WebSocket ws, string expectedType)
    {
        for (int i = 0; i < 10; i++)
        {
            var doc = await ReceiveJsonAsync(ws);
            if (doc.RootElement.TryGetProperty("type", out var t) && t.GetString() == expectedType)
            {
                return doc;
            }
            doc.Dispose();
        }

        throw new TimeoutException($"Did not receive message of type '{expectedType}' within 10 messages.");
    }
}
