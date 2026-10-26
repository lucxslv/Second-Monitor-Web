using System.Net.Http;
using System.Text;
using System.Text.Json;
using SecondMonitor.Agent.Configuration;

namespace SecondMonitor.Agent.Networking;

/// <summary>
/// Minta credenciais efemeras do Cloudflare Realtime TURN para sessoes remotas
/// pela internet.
///
/// Contexto: o tunel cloudflared so proxya HTTP/WebSocket (sinalizacao, PIN e
/// metricas). A midia WebRTC e UDP ponto-a-ponto e NAO passa pelo tunel — em
/// NATs cruzados (Chromebook na internet -> host atras de roteador/VM NAT) o
/// hole-punching via STUN falha e a tela fica preta com o pareamento "funcionando".
/// TURN e o relay que resolve, e o Cloudflare Realtime oferece 1.000 GB/mes
/// gratuitos (cobrando $0,05/GB alem disso, egress edge->cliente).
///
/// Fluxo (https://developers.cloudflare.com/realtime/turn/generate-credentials/):
/// POST {ApiBaseUrl}/v1/turn/keys/{KeyId}/credentials/generate-ice-servers
/// Authorization: Bearer {ApiToken}, body {"ttl": CredentialTtlSeconds}
/// -> 201 com {"iceServers":[{urls, username, credential}...]} prontos para uso.
/// A resposta e repassada AS-IS (uma entrada STUN Cloudflare + uma TURN com as
/// portas 3478/443/80/5349, UDP e TCP).
///
/// Credenciais ficam em cache ate ~80% do TTL; em falha de API o cache valida
/// em 30s e o pareamento NUNCA quebra — apenas segue sem TURN (com aviso no
/// console, capturado pelo painel do host).
/// </summary>
public sealed class CloudflareTurnService
{
    private readonly AgentOptions _options;
    private readonly HttpClient _http;
    private readonly object _sync = new();
    private IReadOnlyList<IceServerOption>? _cached;
    private DateTimeOffset _cacheValidUntilUtc;
    private DateTimeOffset _cacheLastAttemptUtc;

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public CloudflareTurnService(AgentOptions options, HttpClient http)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _http = http ?? throw new ArgumentNullException(nameof(http));
    }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(_options.CloudflareTurn.KeyId)
        && !string.IsNullOrWhiteSpace(_options.CloudflareTurn.ApiToken);

    /// <summary>
    /// ICE servers do Cloudflare (STUN + TURN com credenciais efemeras) para a
    /// sessao. Vazio quando desconfigurado ou quando a API falhou — o chamador
    /// segue com a lista estatica, nunca sem ICE.
    /// </summary>
    public IReadOnlyList<IceServerOption> GetIceServersForSession()
    {
        if (!IsConfigured)
        {
            return Array.Empty<IceServerOption>();
        }

        lock (_sync)
        {
            if (_cached is not null && DateTimeOffset.UtcNow < _cacheValidUntilUtc)
            {
                return _cached;
            }

            // Backoff simples: sem martelar a API a cada pareamento em falha.
            if (DateTimeOffset.UtcNow - _cacheLastAttemptUtc < TimeSpan.FromSeconds(10))
            {
                return _cached ?? Array.Empty<IceServerOption>();
            }

            _cacheLastAttemptUtc = DateTimeOffset.UtcNow;
        }

        int ttlSeconds = _options.CloudflareTurn.CredentialTtlSeconds > 0
            ? _options.CloudflareTurn.CredentialTtlSeconds
            : 21600;
        IReadOnlyList<IceServerOption> fresh = MintCredentials(ttlSeconds);

        lock (_sync)
        {
            _cached = fresh;
            // Falha (lista vazia): retry rapido (30s). Sucesso: valida ate 80% do TTL.
            _cacheValidUntilUtc = fresh.Count > 0
                ? DateTimeOffset.UtcNow + TimeSpan.FromSeconds(Math.Max(60, ttlSeconds * 0.8))
                : DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
            return fresh;
        }
    }

    private IReadOnlyList<IceServerOption> MintCredentials(int ttlSeconds)
    {
        try
        {
            CloudflareTurnOptions cf = _options.CloudflareTurn;
            string url = $"{cf.ApiBaseUrl.TrimEnd('/')}/v1/turn/keys/{cf.KeyId!.Trim()}/credentials/generate-ice-servers";

            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
                "Bearer", cf.ApiToken!.Trim());
            request.Content = new StringContent(
                JsonSerializer.Serialize(new { ttl = ttlSeconds }, JsonOpts),
                Encoding.UTF8,
                "application/json");

            using HttpResponseMessage response = _http.SendAsync(request).GetAwaiter().GetResult();
            if (!response.IsSuccessStatusCode)
            {
                string body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                if (body.Length > 300)
                {
                    body = body.Substring(0, 300);
                }
                Console.Error.WriteLine($"[turn-cloudflare] API respondeu {(int)response.StatusCode}: {body}");
                return Array.Empty<IceServerOption>();
            }

            using var doc = JsonDocument.Parse(response.Content.ReadAsStream());
            var list = new List<IceServerOption>();
            foreach (JsonElement el in doc.RootElement.GetProperty("iceServers").EnumerateArray())
            {
                var server = new IceServerOption { Urls = new List<string>() };
                foreach (JsonElement u in el.GetProperty("urls").EnumerateArray())
                {
                    string? urlValue = u.GetString();
                    if (!string.IsNullOrWhiteSpace(urlValue))
                    {
                        server.Urls.Add(urlValue);
                    }
                }

                if (el.TryGetProperty("username", out JsonElement username) && username.ValueKind == JsonValueKind.String)
                {
                    server.Username = username.GetString();
                }
                if (el.TryGetProperty("credential", out JsonElement credential) && credential.ValueKind == JsonValueKind.String)
                {
                    server.Credential = credential.GetString();
                }

                if (server.Urls.Count > 0)
                {
                    list.Add(server);
                }
            }

            Console.Error.WriteLine($"[turn-cloudflare] credenciais TURN obtidas: {list.Count} ICE server(s), TTL {ttlSeconds}s");
            return list;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[turn-cloudflare] falha ao mintar credenciais TURN: {ex.Message}");
            return Array.Empty<IceServerOption>();
        }
    }
}
