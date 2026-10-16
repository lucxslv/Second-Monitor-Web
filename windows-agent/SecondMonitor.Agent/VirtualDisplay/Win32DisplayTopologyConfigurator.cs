using System.Runtime.InteropServices;
using SecondMonitor.Agent.Capture;

namespace SecondMonitor.Agent.VirtualDisplay;

public sealed class Win32DisplayTopologyConfigurator : IDisplayTopologyConfigurator
{
    private const int EnumCurrentSettings = -1;
    private const uint DmPosition = 0x00000020;
    private const uint DmPelsWidth = 0x00080000;
    private const uint DmPelsHeight = 0x00100000;
    private const uint DmDisplayFrequency = 0x00400000;
    private const uint CdsUpdateRegistry = 0x00000001;
    private const uint CdsNoReset = 0x10000000;
    private const int DispChangeSuccessful = 0;

    private readonly IScreenCaptureSource _captureSource;

    public Win32DisplayTopologyConfigurator(IScreenCaptureSource captureSource)
    {
        _captureSource = captureSource ?? throw new ArgumentNullException(nameof(captureSource));
    }

    public static (int BoundsX, int BoundsY) CalculateExtendedBounds(
        DisplayInfo primaryDisplay,
        int virtualWidth,
        int virtualHeight,
        VirtualDisplayPlacement placement)
    {
        ArgumentNullException.ThrowIfNull(primaryDisplay);
        int safeWidth = Math.Max(640, virtualWidth);
        _ = Math.Max(480, virtualHeight);

        return placement switch
        {
            VirtualDisplayPlacement.Left => (primaryDisplay.BoundsX - safeWidth, primaryDisplay.BoundsY),
            _ => (primaryDisplay.BoundsX + primaryDisplay.Width, primaryDisplay.BoundsY),
        };
    }

    public static DisplayInfo? DetectNewlyAttachedDisplay(
        IReadOnlyList<DisplayInfo> previousDisplays,
        IReadOnlyList<DisplayInfo> currentDisplays)
    {
        ArgumentNullException.ThrowIfNull(previousDisplays);
        ArgumentNullException.ThrowIfNull(currentDisplays);

        var previousNames = new HashSet<string>(
            previousDisplays.Select(d => d.Name),
            StringComparer.OrdinalIgnoreCase);

        foreach (DisplayInfo display in currentDisplays)
        {
            if (!previousNames.Contains(display.Name))
            {
                return display;
            }
        }

        return null;
    }

    public static string NormalizeDeviceName(string? deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName))
        {
            return string.Empty;
        }

        string trimmed = deviceName.Trim();
        return trimmed.StartsWith(@"\\.\", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : @"\\.\" + trimmed;
    }

    public async Task<DisplayInfo?> ConfigureAndLocateVirtualDisplayAsync(
        IReadOnlyList<DisplayInfo> previousDisplays,
        int width,
        int height,
        int refreshRateHz,
        VirtualDisplayPlacement placement,
        CancellationToken ct)
    {
        DisplayInfo? attached = null;
        IReadOnlyList<DisplayInfo> currentDisplays = [];

        // Poll up to 3.5s for PnP / DWM to surface the newly plugged virtual monitor
        for (int attempt = 0; attempt < 35 && !ct.IsCancellationRequested; attempt++)
        {
            currentDisplays = _captureSource.GetAvailableDisplays();
            attached = DetectNewlyAttachedDisplay(previousDisplays, currentDisplays);
            if (attached is not null)
            {
                break;
            }

            await Task.Delay(100, ct).ConfigureAwait(false);
        }

        if (attached is null)
        {
            return null;
        }

        DisplayInfo primary = currentDisplays.FirstOrDefault(d => d.IsPrimary) ?? currentDisplays[0];
        var (targetX, targetY) = CalculateExtendedBounds(primary, width, height, placement);

        TryApplyWin32DisplayMode(attached.Name, width, height, refreshRateHz, targetX, targetY);

        // Re-query displays after applying mode/position so BoundsX/BoundsY/Width/Height are fresh
        IReadOnlyList<DisplayInfo> updatedDisplays = _captureSource.GetAvailableDisplays();
        DisplayInfo? refreshed = updatedDisplays.FirstOrDefault(d =>
            string.Equals(d.Name, attached.Name, StringComparison.OrdinalIgnoreCase));

        return refreshed ?? attached with
        {
            Width = width,
            Height = height,
            BoundsX = targetX,
            BoundsY = targetY
        };
    }

    private static void TryApplyWin32DisplayMode(
        string deviceName,
        int width,
        int height,
        int refreshRateHz,
        int positionX,
        int positionY)
    {
        try
        {
            string win32DeviceName = NormalizeDeviceName(deviceName);
            var devMode = new DEVMODEW
            {
                DmSize = (ushort)Marshal.SizeOf<DEVMODEW>()
            };

            if (!EnumDisplaySettingsExW(win32DeviceName, EnumCurrentSettings, ref devMode, 0))
            {
                return;
            }

            devMode.DmPositionX = positionX;
            devMode.DmPositionY = positionY;
            devMode.DmPelsWidth = (uint)Math.Max(640, width);
            devMode.DmPelsHeight = (uint)Math.Max(480, height);
            devMode.DmDisplayFrequency = (uint)Math.Clamp(refreshRateHz, 25, 240);
            devMode.DmFields = DmPosition | DmPelsWidth | DmPelsHeight | DmDisplayFrequency;

            int staged = ChangeDisplaySettingsExW(
                win32DeviceName,
                ref devMode,
                nint.Zero,
                CdsUpdateRegistry,
                nint.Zero);

            if (staged == DispChangeSuccessful)
            {
                _ = ChangeDisplaySettingsExW((string?)null, ref devMode, nint.Zero, 0, nint.Zero);
            }
        }
        catch
        {
            // Falha não-fatal de topologia
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODEW
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DmDeviceName;
        public ushort DmSpecVersion;
        public ushort DmDriverVersion;
        public ushort DmSize;
        public ushort DmDriverExtra;
        public uint DmFields;
        public int DmPositionX;
        public int DmPositionY;
        public uint DmDisplayOrientation;
        public uint DmDisplayFixedOutput;
        public short DmColor;
        public short DmDuplex;
        public short DmYResolution;
        public short DmTTOption;
        public short DmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DmFormName;
        public ushort DmLogPixels;
        public uint DmBitsPerPel;
        public uint DmPelsWidth;
        public uint DmPelsHeight;
        public uint DmDisplayFlags;
        public uint DmDisplayFrequency;
        public uint DmICMMethod;
        public uint DmICMIntent;
        public uint DmMediaType;
        public uint DmDitherType;
        public uint DmReserved1;
        public uint DmReserved2;
        public uint DmPanningWidth;
        public uint DmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsExW(
        string lpszDeviceName,
        int iModeNum,
        ref DEVMODEW lpDevMode,
        uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsExW(
        string? lpszDeviceName,
        ref DEVMODEW lpDevMode,
        nint hwnd,
        uint dwflags,
        nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsExW(
        string? lpszDeviceName,
        nint lpDevMode,
        nint hwnd,
        uint dwflags,
        nint lParam);
}
