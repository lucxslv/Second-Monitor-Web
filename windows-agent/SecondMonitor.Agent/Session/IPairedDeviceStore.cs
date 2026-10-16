namespace SecondMonitor.Agent.Session;

public sealed record PairedDeviceRecord(
    string DeviceId,
    string TokenHash,
    string DeviceName,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset LastUsedAtUtc);

public interface IPairedDeviceStore
{
    Task<string> RegisterDeviceAsync(string deviceName, CancellationToken ct = default);
    Task<bool> ValidateDeviceTokenAsync(string token, CancellationToken ct = default);
    Task<IReadOnlyList<PairedDeviceRecord>> ListDevicesAsync(CancellationToken ct = default);
    Task<bool> RevokeDeviceAsync(string deviceId, CancellationToken ct = default);
    Task RevokeAllDevicesAsync(CancellationToken ct = default);
}
