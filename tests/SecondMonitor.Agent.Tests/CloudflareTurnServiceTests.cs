using System.Net;
using System.Text;
using Microsoft.Extensions.Options;
using SecondMonitor.Agent.Configuration;
using SecondMonitor.Agent.Networking;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public sealed class CloudflareTurnServiceTests
{
    private sealed class FakeHandler : HttpMessageHandler
    {
        public int Calls;
        private readonly HttpResponseMessage _response;

        public FakeHandler(HttpResponseMessage response)
        {
            _response = response;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            LastRequest = request;
            return Task.FromResult(_response);
        }

        public HttpRequestMessage? LastRequest { get; private set; }
    }

    private static AgentOptions OptionsWithTurn(string? keyId = "key-1", string? apiToken = "tok-1")
    {
        return new AgentOptions
        {
            CloudflareTurn = new CloudflareTurnOptions
            {
                KeyId = keyId,
                ApiToken = apiToken,
                ApiBaseUrl = "http://cf.test"
            }
        };
    }

    private static HttpResponseMessage OkResponse(string username = "u1", string credential = "c1")
    {
        const string body = """
            {"iceServers":[
              {"urls":["stun:stun.cloudflare.com:3478"]},
              {"urls":["turn:turn.cloudflare.com:3478?transport=udp","turn:turn.cloudflare.com:443?transport=tcp","turns:turn.cloudflare.com:5349?transport=tcp"],"username":"PLACEHOLDER_USER","credential":"PLACEHOLDER_CRED"}
            ]}
            """;
        string json = body
            .Replace("PLACEHOLDER_USER", username)
            .Replace("PLACEHOLDER_CRED", credential);
        return new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    [Fact]
    public void NotConfigured_ReturnsEmptyAndNeverCallsApi()
    {
        var handler = new FakeHandler(OkResponse());
        var service = new CloudflareTurnService(OptionsWithTurn(keyId: null, apiToken: null), new HttpClient(handler));

        Assert.False(service.IsConfigured);
        Assert.Empty(service.GetIceServersForSession());
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public void Configured_MintsParsesAndCachesCredentials()
    {
        var handler = new FakeHandler(OkResponse(username: "exp:123", credential: "sig456"));
        var service = new CloudflareTurnService(OptionsWithTurn(), new HttpClient(handler));

        IReadOnlyList<IceServerOption> servers = service.GetIceServersForSession();

        Assert.Equal(2, servers.Count);
        Assert.Contains("stun:stun.cloudflare.com:3478", servers[0].Urls);
        Assert.Null(servers[0].Username);

        Assert.Equal(3, servers[1].Urls.Count);
        Assert.Equal("exp:123", servers[1].Username);
        Assert.Equal("sig456", servers[1].Credential);
        Assert.Contains(servers[1].Urls, u => u.StartsWith("turns:", StringComparison.OrdinalIgnoreCase));

        // Chamada seguinte usa cache: API hit exatamente 1 vez.
        IReadOnlyList<IceServerOption> cached = service.GetIceServersForSession();
        Assert.Equal(servers.Count, cached.Count);
        Assert.Equal(1, handler.Calls);

        // Requisicao correta: Bearer + endpoint do key id.
        Assert.NotNull(handler.LastRequest);
        Assert.Equal(HttpMethod.Post, handler.LastRequest.Method);
        Assert.Equal("Bearer", handler.LastRequest.Headers.Authorization?.Scheme);
        Assert.Equal("tok-1", handler.LastRequest.Headers.Authorization?.Parameter);
        Assert.Contains("/v1/turn/keys/key-1/credentials/generate-ice-servers",
            handler.LastRequest.RequestUri?.ToString() ?? string.Empty);
    }

    [Fact]
    public void ApiError_ReturnsEmptyWithoutThrowing()
    {
        var handler = new FakeHandler(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("{\"error\":\"bad token\"}", Encoding.UTF8, "application/json")
        });
        var service = new CloudflareTurnService(OptionsWithTurn(), new HttpClient(handler));

        Assert.Empty(service.GetIceServersForSession());
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public void Provider_MergesCloudflareServersWithStaticList()
    {
        var options = new AgentOptions();
        options.IceServers.Add(new IceServerOption { Urls = new List<string> { "stun:stun.cloudflare.com:3478" } });
        var handler = new FakeHandler(OkResponse());
        var cfService = new CloudflareTurnService(OptionsWithTurn(), new HttpClient(handler));
        var provider = new TurnCredentialsProvider(Options.Create(options), cfService);

        IReadOnlyList<IceServerOption> merged = provider.GetIceServersForSession("sess-1");

        // STUN Google (default) + STUN Cloudflare (mintado) = no minimo 2 servidores.
        Assert.True(merged.Count >= 2);
        Assert.Contains(merged, s => s.Urls.Any(u => u.Contains("stun.l.google.com")));
        Assert.Contains(merged, s => s.Urls.Any(u => u.StartsWith("turn:", StringComparison.OrdinalIgnoreCase)));
    }
}
