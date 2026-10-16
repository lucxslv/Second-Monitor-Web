using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using SecondMonitor.Agent.Configuration;
using SecondMonitor.Agent.Networking;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public class IceServerConfigurationTests
{
    [Fact]
    public void BuildClientIceServers_WithTurnSharedSecret_ShouldGenerateHmacSha1EphemeralCredentials()
    {
        var options = new AgentOptions
        {
            TurnSharedSecret = "super-secret-coturn-key",
            TurnCredentialTtlSeconds = 3600,
            IceServers = new List<IceServerOption>
            {
                new() { Urls = new List<string> { "stun:stun.l.google.com:19302" } },
                new() { Urls = new List<string> { "turn:turn.example.com:3478?transport=udp" } }
            }
        };

        var service = new IceServerConfigurationService(options);
        var now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
        var servers = service.BuildClientIceServers("sess-42", now);

        Assert.Equal(2, servers.Count);
        Assert.Null(servers[0].Username);
        Assert.Null(servers[0].Credential);

        string expectedUsername = $"{1_700_000_000 + 3600}:sess-42";
        using var hmac = new HMACSHA1(Encoding.UTF8.GetBytes("super-secret-coturn-key"));
        string expectedCredential = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(expectedUsername)));

        Assert.Equal(expectedUsername, servers[1].Username);
        Assert.Equal(expectedCredential, servers[1].Credential);
    }
}
