using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using SecondMonitor.Agent.Configuration;
using SecondMonitor.Agent.Networking;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public sealed class TurnCredentialsProviderTests
{
    [Fact]
    public void GetIceServersForSession_WithDefaultOptions_ReturnsStunServersUnchanged()
    {
        var options = new AgentOptions
        {
            IceServers = new List<IceServerOption>
            {
                new() { Urls = new List<string> { "stun:stun.l.google.com:19302" } }
            }
        };

        var provider = new TurnCredentialsProvider(Options.Create(options));
        var servers = provider.GetIceServersForSession("test-session");

        Assert.Single(servers);
        Assert.Equal("stun:stun.l.google.com:19302", servers[0].Urls[0]);
        Assert.Null(servers[0].Username);
        Assert.Null(servers[0].Credential);
    }

    [Fact]
    public void GetIceServersForSession_WithStaticTurnCredentials_PreservesCredentials()
    {
        var options = new AgentOptions
        {
            IceServers = new List<IceServerOption>
            {
                new() { Urls = new List<string> { "stun:stun.cloudflare.com:3478" } },
                new()
                {
                    Urls = new List<string> { "turn:turn.mycorp.com:3478" },
                    Username = "static-user",
                    Credential = "static-password"
                }
            }
        };

        var provider = new TurnCredentialsProvider(Options.Create(options));
        var servers = provider.GetIceServersForSession("test-session");

        Assert.Equal(2, servers.Count);
        Assert.Equal("static-user", servers[1].Username);
        Assert.Equal("static-password", servers[1].Credential);
    }

    [Fact]
    public void GetIceServersForSession_WithTurnSharedSecret_GeneratesValidRfc5766HmacCredentials()
    {
        string sharedSecret = "super-secret-key-42";
        var options = new AgentOptions
        {
            TurnSharedSecret = sharedSecret,
            TurnCredentialTtlSeconds = 3600,
            IceServers = new List<IceServerOption>
            {
                new() { Urls = new List<string> { "stun:stun.l.google.com:19302" } },
                new() { Urls = new List<string> { "turn:turn.example.com:3478?transport=udp" } }
            }
        };

        var provider = new TurnCredentialsProvider(Options.Create(options));
        var servers = provider.GetIceServersForSession("sess_abc123");

        Assert.Equal(2, servers.Count);
        var turnServer = servers[1];
        Assert.NotNull(turnServer.Username);
        Assert.NotNull(turnServer.Credential);

        // Username deve seguir o formato: "<expiryTimestamp>:<sessionTokenPrefix>"
        string[] parts = turnServer.Username.Split(':');
        Assert.Equal(2, parts.Length);
        Assert.True(long.TryParse(parts[0], out long expiry));
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Assert.True(expiry >= now + 3500 && expiry <= now + 3700);
        Assert.Equal("sess_abc123", parts[1]);

        // Credencial deve ser HMAC-SHA1 do username usando o sharedSecret codificado em Base64
        using var hmac = new HMACSHA1(Encoding.UTF8.GetBytes(sharedSecret));
        string expectedCredential = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(turnServer.Username)));
        Assert.Equal(expectedCredential, turnServer.Credential);
    }

    [Fact]
    public void GetIceServersForSession_WithSpecialCharactersInSessionToken_ComputesValidHmacWithoutThrowing()
    {
        // Review Focus #5: Geração de Credenciais HMAC-SHA1 com Caracteres Especiais
        string sharedSecret = "secret!@#$%^&*()_+=-`~[]{}|;:,.<>?";
        var options = new AgentOptions
        {
            TurnSharedSecret = sharedSecret,
            TurnCredentialTtlSeconds = 1800,
            IceServers = new List<IceServerOption>
            {
                new() { Urls = new List<string> { "turns:turn.example.com:5349?transport=tcp" } }
            }
        };

        var provider = new TurnCredentialsProvider(Options.Create(options));
        string specialToken = "user/session+42==special@domain";
        var servers = provider.GetIceServersForSession(specialToken);

        Assert.Single(servers);
        var turn = servers[0];
        Assert.Contains(specialToken, turn.Username!);
        Assert.NotNull(turn.Credential);

        using var hmac = new HMACSHA1(Encoding.UTF8.GetBytes(sharedSecret));
        string expected = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(turn.Username!)));
        Assert.Equal(expected, turn.Credential);
    }
}
