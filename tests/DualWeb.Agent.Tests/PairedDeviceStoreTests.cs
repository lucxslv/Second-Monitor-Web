using DualWeb.Agent.Session;
using Xunit;

namespace DualWeb.Agent.Tests;

public sealed class PairedDeviceStoreTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _filePath;

    public PairedDeviceStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "DualWeb_Test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _filePath = Path.Combine(_tempDir, "paired_devices.json");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup errors
        }
    }

    [Fact]
    public async Task ImportLegacyFile_KeepsPairedDevices_AndNeverBringsBackRevokedOnes()
    {
        string legacyPath = Path.Combine(_tempDir, "antigo", "paired_devices.json");
        string newPath = Path.Combine(_tempDir, "novo", "paired_devices.json");
        string token = await new PairedDeviceStore(legacyPath).RegisterDeviceAsync("Chromebook");

        PairedDeviceStore.ImportLegacyFile(legacyPath, newPath);
        var store = new PairedDeviceStore(newPath);
        Assert.True(await store.ValidateDeviceTokenAsync(token));

        await store.RevokeAllDevicesAsync();
        PairedDeviceStore.ImportLegacyFile(legacyPath, newPath);
        Assert.False(await new PairedDeviceStore(newPath).ValidateDeviceTokenAsync(token));
    }

    [Fact]
    public async Task RegisterAndValidate_ValidToken_ReturnsTrue()
    {
        var store = new PairedDeviceStore(_filePath);

        string token = await store.RegisterDeviceAsync("Chromebook Lucas");
        Assert.False(string.IsNullOrWhiteSpace(token));

        bool isValid = await store.ValidateDeviceTokenAsync(token);
        Assert.True(isValid);

        var devices = await store.ListDevicesAsync();
        Assert.Single(devices);
        Assert.Equal("Chromebook Lucas", devices[0].DeviceName);
        // Raw token must never be stored in the record
        Assert.NotEqual(token, devices[0].TokenHash);
    }

    [Fact]
    public async Task Validate_InvalidOrTamperedToken_ReturnsFalse()
    {
        var store = new PairedDeviceStore(_filePath);
        await store.RegisterDeviceAsync("Chromebook Lucas");

        bool isValid = await store.ValidateDeviceTokenAsync("invalid-token-xyz-123");
        Assert.False(isValid);

        bool isNullValid = await store.ValidateDeviceTokenAsync(null!);
        Assert.False(isNullValid);
    }

    [Fact]
    public async Task RevokeDevice_RevokesSingleDevice()
    {
        var store = new PairedDeviceStore(_filePath);

        string token1 = await store.RegisterDeviceAsync("Chromebook 1");
        string token2 = await store.RegisterDeviceAsync("Chromebook 2");

        var devices = await store.ListDevicesAsync();
        Assert.Equal(2, devices.Count);

        bool revoked = await store.RevokeDeviceAsync(devices[0].DeviceId);
        Assert.True(revoked);

        Assert.False(await store.ValidateDeviceTokenAsync(token1));
        Assert.True(await store.ValidateDeviceTokenAsync(token2));
    }

    [Fact]
    public async Task RevokeAllDevices_InvalidatesAllTokens()
    {
        var store = new PairedDeviceStore(_filePath);

        string token1 = await store.RegisterDeviceAsync("Device 1");
        string token2 = await store.RegisterDeviceAsync("Device 2");

        await store.RevokeAllDevicesAsync();

        Assert.False(await store.ValidateDeviceTokenAsync(token1));
        Assert.False(await store.ValidateDeviceTokenAsync(token2));
        Assert.Empty(await store.ListDevicesAsync());
    }

    [Fact]
    public async Task Persistence_ReloadsFromDiskCleanly()
    {
        var store1 = new PairedDeviceStore(_filePath);
        string token = await store1.RegisterDeviceAsync("Persistent Chromebook");

        // Open second store instance pointing to same file
        var store2 = new PairedDeviceStore(_filePath);
        bool isValid = await store2.ValidateDeviceTokenAsync(token);
        Assert.True(isValid);

        var list = await store2.ListDevicesAsync();
        Assert.Single(list);
        Assert.Equal("Persistent Chromebook", list[0].DeviceName);
    }

    [Fact]
    public async Task CorruptedFile_HandledResilientlyWithoutCrashing()
    {
        await File.WriteAllTextAsync(_filePath, "{ corrupted invalid json content [[[");

        var store = new PairedDeviceStore(_filePath);
        var devices = await store.ListDevicesAsync();
        Assert.Empty(devices);

        // Can still register new device despite previous corruption
        string token = await store.RegisterDeviceAsync("Fresh Device");
        Assert.True(await store.ValidateDeviceTokenAsync(token));
    }
}
