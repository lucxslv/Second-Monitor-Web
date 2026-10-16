using System.Security.Cryptography;
using System.Text;
using SecondMonitor.Agent.Configuration;

namespace SecondMonitor.Agent.Networking;

public sealed class IceServerConfigurationService
{
    private readonly AgentOptions _options;

    public IceServerConfigurationService(AgentOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public IReadOnlyList<IceServerDto> BuildClientIceServers(string sessionId, DateTimeOffset nowUtc)
    {
        var result = new List<IceServerDto>(_options.IceServers.Count);
        string safeSessionId = string.IsNullOrWhiteSpace(sessionId) ? "anon" : sessionId.Trim();

        foreach (var server in _options.IceServers)
        {
            if (server.Urls is null || server.Urls.Count == 0)
            {
                continue;
            }

            bool isTurn = server.Urls.Any(u =>
                u.StartsWith("turn:", StringComparison.OrdinalIgnoreCase) ||
                u.StartsWith("turns:", StringComparison.OrdinalIgnoreCase));

            if (isTurn && !string.IsNullOrWhiteSpace(_options.TurnSharedSecret))
            {
                long expiryUnix = nowUtc.ToUnixTimeSeconds() + Math.Max(60, _options.TurnCredentialTtlSeconds);
                string ephemeralUsername = $"{expiryUnix}:{safeSessionId}";
                using var hmac = new HMACSHA1(Encoding.UTF8.GetBytes(_options.TurnSharedSecret));
                byte[] hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(ephemeralUsername));
                string ephemeralCredential = Convert.ToBase64String(hash);

                result.Add(new IceServerDto(server.Urls.ToArray(), ephemeralUsername, ephemeralCredential));
            }
            else
            {
                result.Add(new IceServerDto(server.Urls.ToArray(), server.Username, server.Credential));
            }
        }

        return result;
    }
}
