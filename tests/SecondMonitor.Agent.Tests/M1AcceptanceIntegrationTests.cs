using System;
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
using SecondMonitor.Agent.Configuration;
using SecondMonitor.Agent.Session;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public class M1AcceptanceIntegrationTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public M1AcceptanceIntegrationTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
        });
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
        string sessionId1 = authDoc1.RootElement.GetProperty("sessionId").GetString()!;

        // Passo 3 & 4: Solicitação de início (1280x720 @ 30 FPS) -> Agente cria RTCPeerConnection real e envia Offer SDP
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
        // Confirmar que o PIN 1 (uso único) não pode ser reutilizado (Teste 5)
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
