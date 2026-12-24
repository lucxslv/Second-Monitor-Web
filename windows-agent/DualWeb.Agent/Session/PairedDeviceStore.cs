using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DualWeb.Agent.Session;

public sealed class PairedDeviceStore : IPairedDeviceStore, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _filePath;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private List<PairedDeviceRecord>? _cachedDevices;

    public PairedDeviceStore(string? filePath = null)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            _filePath = Path.Combine(appData, "DualWebAgent", "paired_devices.json");
            ImportLegacyFile(Path.Combine(appData, "SecondMonitorAgent", "paired_devices.json"), _filePath);
        }
        else
        {
            _filePath = filePath;
        }
    }

    /// <summary>
    /// Traz os aparelhos pareados de quando o app se chamava SecondMonitor (até a
    /// 1.0.11), para ninguém precisar de PIN novo. Só vale enquanto o arquivo novo
    /// não existe: depois disso, aparelho revogado não volta pelo arquivo antigo.
    /// </summary>
    internal static void ImportLegacyFile(string legacyPath, string newPath)
    {
        try
        {
            if (File.Exists(newPath) || !File.Exists(legacyPath))
            {
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(newPath)!);
            File.Copy(legacyPath, newPath, overwrite: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[pareamento] não foi possível trazer os aparelhos de '{legacyPath}': {ex.Message}");
        }
    }

    public async Task<string> RegisterDeviceAsync(string deviceName, CancellationToken ct = default)
    {
        string safeName = string.IsNullOrWhiteSpace(deviceName) ? "Chromebook" : deviceName.Trim();
        string rawToken = GenerateSecureToken();
        string tokenHash = ComputeSha256Hash(rawToken);

        var record = new PairedDeviceRecord(
            DeviceId: Guid.NewGuid().ToString("N"),
            TokenHash: tokenHash,
            DeviceName: safeName,
            CreatedAtUtc: DateTimeOffset.UtcNow,
            LastUsedAtUtc: DateTimeOffset.UtcNow);

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var devices = await LoadDevicesInternalAsync(ct).ConfigureAwait(false);
            devices.Add(record);
            await SaveDevicesInternalAsync(devices, ct).ConfigureAwait(false);
            _cachedDevices = devices;
            return rawToken;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<bool> ValidateDeviceTokenAsync(string token, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        byte[] tokenHashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(token.Trim()));

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var devices = await LoadDevicesInternalAsync(ct).ConfigureAwait(false);
            int matchIndex = -1;
            for (int i = 0; i < devices.Count; i++)
            {
                try
                {
                    byte[] storedHashBytes = Convert.FromHexString(devices[i].TokenHash);
                    if (CryptographicOperations.FixedTimeEquals(storedHashBytes, tokenHashBytes))
                    {
                        matchIndex = i;
                        break;
                    }
                }
                catch
                {
                    // Ignore malformed hex in corrupted records
                }
            }

            if (matchIndex < 0)
            {
                return false;
            }

            var matched = devices[matchIndex];
            devices[matchIndex] = matched with { LastUsedAtUtc = DateTimeOffset.UtcNow };
            _cachedDevices = devices;
            try
            {
                await SaveDevicesInternalAsync(devices, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Só a data do último uso deixou de ser gravada: a chave é válida.
                Console.Error.WriteLine($"[pareamento] não gravei o último uso do aparelho: {ex.Message}");
            }

            return true;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<IReadOnlyList<PairedDeviceRecord>> ListDevicesAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var devices = await LoadDevicesInternalAsync(ct).ConfigureAwait(false);
            return devices.ToArray();
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<bool> RevokeDeviceAsync(string deviceId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return false;
        }

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var devices = await LoadDevicesInternalAsync(ct).ConfigureAwait(false);
            int removedCount = devices.RemoveAll(d => string.Equals(d.DeviceId, deviceId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (removedCount > 0)
            {
                await SaveDevicesInternalAsync(devices, ct).ConfigureAwait(false);
                _cachedDevices = devices;
                return true;
            }

            return false;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task RevokeAllDevicesAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var empty = new List<PairedDeviceRecord>();
            await SaveDevicesInternalAsync(empty, ct).ConfigureAwait(false);
            _cachedDevices = empty;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<List<PairedDeviceRecord>> LoadDevicesInternalAsync(CancellationToken ct)
    {
        if (_cachedDevices is not null)
        {
            return _cachedDevices;
        }

        if (!File.Exists(_filePath))
        {
            return new List<PairedDeviceRecord>();
        }

        // Arquivo em uso por um instante (antivírus, backup) não é arquivo vazio:
        // tratá-lo como vazio recusava uma chave válida, e o próximo pareamento
        // apagava as chaves dos outros aparelhos. Persistindo, o erro sobe.
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await using var stream = File.OpenRead(_filePath);
                var items = await JsonSerializer.DeserializeAsync<List<PairedDeviceRecord>>(stream, JsonOptions, ct).ConfigureAwait(false);
                return items ?? new List<PairedDeviceRecord>();
            }
            catch (JsonException)
            {
                // Resiliência a arquivo corrompido
                return new List<PairedDeviceRecord>();
            }
            catch (Exception ex) when (attempt < 5 && (ex is IOException or UnauthorizedAccessException))
            {
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task SaveDevicesInternalAsync(List<PairedDeviceRecord> devices, CancellationToken ct)
    {
        string? directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrWhiteSpace(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = $"{_filePath}.{Guid.NewGuid():N}.tmp";
        await using (var stream = File.Create(tempPath))
        {
            await JsonSerializer.SerializeAsync(stream, devices, JsonOptions, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        File.Move(tempPath, _filePath, overwrite: true);
    }

    public static string ComputeSha256Hash(string raw)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(raw);
        byte[] hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string GenerateSecureToken()
    {
        byte[] randomBytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToHexString(randomBytes).ToLowerInvariant();
    }

    public void Dispose()
    {
        _lock.Dispose();
    }
}
