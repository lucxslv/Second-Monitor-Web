using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using SecondMonitor.Agent.Configuration;

namespace SecondMonitor.Agent.Networking;

public sealed class TurnCredentialsProvider : ITurnCredentialsProvider
{
    private readonly AgentOptions _options;

    public TurnCredentialsProvider(IOptions<AgentOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value ?? throw new ArgumentException("Options value cannot be null", nameof(options));
    }

    public IReadOnlyList<IceServerOption> GetIceServersForSession(string sessionTokenPrefix)
    {
        string safePrefix = string.IsNullOrWhiteSpace(sessionTokenPrefix)
            ? "anon"
            : sessionTokenPrefix.Trim();

        var result = new List<IceServerOption>(_options.IceServers.Count);

        foreach (IceServerOption server in _options.IceServers)
        {
            var cloned = new IceServerOption
            {
                Urls = new List<string>(server.Urls),
                Username = server.Username,
                Credential = server.Credential
            };

            bool isTurn = server.Urls.Any(u =>
                u.StartsWith("turn:", StringComparison.OrdinalIgnoreCase) ||
                u.StartsWith("turns:", StringComparison.OrdinalIgnoreCase));

            if (isTurn && !string.IsNullOrWhiteSpace(_options.TurnSharedSecret))
            {
                if (string.IsNullOrWhiteSpace(cloned.Username) || string.IsNullOrWhiteSpace(cloned.Credential))
                {
                    long ttlSeconds = _options.TurnCredentialTtlSeconds > 0 ? _options.TurnCredentialTtlSeconds : 3600;
                    long expiry = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + ttlSeconds;
                    string generatedUsername = $"{expiry}:{safePrefix}";

                    using var hmac = new HMACSHA1(Encoding.UTF8.GetBytes(_options.TurnSharedSecret));
                    byte[] hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(generatedUsername));
                    string generatedCredential = Convert.ToBase64String(hash);

                    cloned.Username = generatedUsername;
                    cloned.Credential = generatedCredential;
                }
            }

            result.Add(cloned);
        }

        return result;
    }
}
