using System.Runtime.InteropServices;
using SecondMonitor.Agent.Capture;

namespace SecondMonitor.Agent.VirtualDisplay;

public sealed class Win32DisplayTopologyConfigurator : IDisplayTopologyConfigurator
{
    private const int EnumCurrentSettings = -1;
    private const int EnumRegistrySettings = -2;
    private const uint DmPosition = 0x00000020;
    private const uint DmBitsPerPel = 0x00040000;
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
        int safeHeight = Math.Max(480, virtualHeight);

        return placement switch
        {
            VirtualDisplayPlacement.Left => (primaryDisplay.BoundsX - safeWidth, primaryDisplay.BoundsY),
            VirtualDisplayPlacement.Above => (primaryDisplay.BoundsX, primaryDisplay.BoundsY - safeHeight),
            VirtualDisplayPlacement.Below => (primaryDisplay.BoundsX, primaryDisplay.BoundsY + primaryDisplay.Height),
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

    public static bool IsVirtualDisplayDevice(string? deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName))
        {
            return false;
        }

        string normTarget = NormalizeDeviceName(deviceName);
        uint devNum = 0;

        while (true)
        {
            var dev = new DISPLAY_DEVICEW { cb = Marshal.SizeOf<DISPLAY_DEVICEW>() };
            if (!EnumDisplayDevicesW(null, devNum, ref dev, 0))
            {
                break;
            }

            string normDev = NormalizeDeviceName(dev.DeviceName);
            if (string.Equals(normDev, normTarget, StringComparison.OrdinalIgnoreCase))
            {
                return dev.DeviceString.Contains("Parsec", StringComparison.OrdinalIgnoreCase) ||
                       dev.DeviceString.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                       dev.DeviceString.Contains("IDD", StringComparison.OrdinalIgnoreCase) ||
                       dev.DeviceString.Contains("SecondMonitor", StringComparison.OrdinalIgnoreCase);
            }

            devNum++;
        }

        return false;
    }

    public static string? FindUnattachedVirtualDisplayDevice(IReadOnlyList<DisplayInfo> previousDisplays)
    {
        ArgumentNullException.ThrowIfNull(previousDisplays);

        var previousNames = new HashSet<string>(
            previousDisplays.Select(d => NormalizeDeviceName(d.Name)),
            StringComparer.OrdinalIgnoreCase);

        string? fallbackVirtualWithMonitor = null;
        string? fallbackVirtualAny = null;
        string? fallbackUnattached = null;
        uint devNum = 0;

        while (true)
        {
            var dev = new DISPLAY_DEVICEW { cb = Marshal.SizeOf<DISPLAY_DEVICEW>() };
            if (!EnumDisplayDevicesW(null, devNum, ref dev, 0))
            {
                break;
            }

            string normName = NormalizeDeviceName(dev.DeviceName);
            bool isAttached = (dev.StateFlags & 0x00000001) != 0; // DISPLAY_DEVICE_ATTACHED_TO_DESKTOP

            bool isVirtualMarker =
                dev.DeviceString.Contains("Parsec", StringComparison.OrdinalIgnoreCase) ||
                dev.DeviceString.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                dev.DeviceString.Contains("IDD", StringComparison.OrdinalIgnoreCase) ||
                dev.DeviceString.Contains("SecondMonitor", StringComparison.OrdinalIgnoreCase);

            var mon = new DISPLAY_DEVICEW { cb = Marshal.SizeOf<DISPLAY_DEVICEW>() };
            bool hasMonitor = EnumDisplayDevicesW(dev.DeviceName, 0, ref mon, 0) &&
                              !string.IsNullOrWhiteSpace(mon.DeviceString);

            if (!previousNames.Contains(normName))
            {
                if (isVirtualMarker && hasMonitor)
                {
                    return normName;
                }

                if (isVirtualMarker && fallbackVirtualAny is null)
                {
                    fallbackVirtualAny = normName;
                }

                if (fallbackUnattached is null && !isAttached)
                {
                    fallbackUnattached = normName;
                }
            }
            else if (isVirtualMarker && hasMonitor && !isAttached && fallbackVirtualWithMonitor is null)
            {
                fallbackVirtualWithMonitor = normName;
            }

            devNum++;
        }

        return fallbackVirtualWithMonitor ?? fallbackVirtualAny ?? fallbackUnattached;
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
        IReadOnlyList<DisplayInfo> currentDisplays = _captureSource.GetAvailableDisplays();

        // 0. Se já existir um monitor virtual ou secundário anexado ao desktop, reutilizá-lo diretamente
        DisplayInfo? existingAttached = currentDisplays.FirstOrDefault(d => !d.IsPrimary && IsVirtualDisplayDevice(d.Name))
                                       ?? currentDisplays.FirstOrDefault(d => !d.IsPrimary);
        if (existingAttached is not null)
        {
            attached = existingAttached;
        }

        // 1. Verificação se o Windows já anexou automaticamente
        if (attached is null)
        {
            for (int attempt = 0; attempt < 5 && !ct.IsCancellationRequested; attempt++)
            {
                currentDisplays = _captureSource.GetAvailableDisplays();
                attached = DetectNewlyAttachedDisplay(previousDisplays, currentDisplays);
                if (attached is not null)
                {
                    break;
                }

                await Task.Delay(100, ct).ConfigureAwait(false);
            }
        }

        string? targetDeviceName = attached?.Name;

        // 2. Se não detectado como anexado, localizar o dispositivo IDD virtual desanexado via EnumDisplayDevices
        if (attached is null)
        {
            for (int attempt = 0; attempt < 35 && !ct.IsCancellationRequested; attempt++)
            {
                string? unattachedName = FindUnattachedVirtualDisplayDevice(previousDisplays);
                if (!string.IsNullOrEmpty(unattachedName))
                {
                    targetDeviceName = unattachedName;
                    break;
                }

                currentDisplays = _captureSource.GetAvailableDisplays();
                attached = DetectNewlyAttachedDisplay(previousDisplays, currentDisplays);
                if (attached is not null)
                {
                    targetDeviceName = attached.Name;
                    break;
                }

                await Task.Delay(100, ct).ConfigureAwait(false);
            }
        }

        if (string.IsNullOrEmpty(targetDeviceName))
        {
            return null;
        }

        DisplayInfo primary = currentDisplays.FirstOrDefault(d => d.IsPrimary)
                              ?? currentDisplays.FirstOrDefault()
                              ?? (previousDisplays.Count > 0 ? previousDisplays[0] : new DisplayInfo(0, @"\\.\DISPLAY1", 1920, 1080, 0, 0, true));
        var (targetX, targetY) = CalculateExtendedBounds(primary, width, height, placement);

        // 3. Aplica modo de exibição Win32 e anexa ao desktop interativo
        TryApplyWin32DisplayMode(targetDeviceName, width, height, refreshRateHz, targetX, targetY);

        // 4. Aguarda e consulta _captureSource para retornar a DisplayInfo oficial anexada
        for (int attempt = 0; attempt < 25 && !ct.IsCancellationRequested; attempt++)
        {
            await Task.Delay(100, ct).ConfigureAwait(false);
            IReadOnlyList<DisplayInfo> updatedDisplays = _captureSource.GetAvailableDisplays();

            DisplayInfo? refreshed = updatedDisplays.FirstOrDefault(d =>
                string.Equals(NormalizeDeviceName(d.Name), NormalizeDeviceName(targetDeviceName), StringComparison.OrdinalIgnoreCase));

            if (refreshed is not null)
            {
                return refreshed;
            }

            refreshed = DetectNewlyAttachedDisplay(previousDisplays, updatedDisplays);
            if (refreshed is not null)
            {
                return refreshed;
            }

            refreshed = updatedDisplays.FirstOrDefault(d => !d.IsPrimary);
            if (refreshed is not null)
            {
                return refreshed;
            }
        }

        return new DisplayInfo(
            Index: currentDisplays.Count > 0 ? currentDisplays.Max(d => d.Index) + 1 : 1,
            Name: targetDeviceName,
            Width: width,
            Height: height,
            BoundsX: targetX,
            BoundsY: targetY,
            IsPrimary: false);
    }

    public Task DetachDisplayAsync(string deviceName, CancellationToken ct = default)
    {
        DetachDisplay(deviceName);
        return Task.CompletedTask;
    }

    public static void DetachDisplay(string deviceName)
    {
        try
        {
            var thread = new Thread(() =>
            {
                IntPtr hDesktop = IntPtr.Zero;
                try
                {
                    hDesktop = OpenDesktopW("Default", 0, false, 0x01FF);
                    if (hDesktop != IntPtr.Zero)
                    {
                        SetThreadDesktop(hDesktop);
                    }

                    string win32DeviceName = NormalizeDeviceName(deviceName);
                    var devMode = new DEVMODEW
                    {
                        DmSize = (ushort)Marshal.SizeOf<DEVMODEW>()
                    };

                    devMode.DmFields = DmPosition | DmPelsWidth | DmPelsHeight;
                    devMode.DmPelsWidth = 0;
                    devMode.DmPelsHeight = 0;

                    int staged = ChangeDisplaySettingsExW(
                        win32DeviceName,
                        ref devMode,
                        nint.Zero,
                        CdsUpdateRegistry | CdsNoReset,
                        nint.Zero);

                    if (staged == DispChangeSuccessful)
                    {
                        _ = ChangeDisplaySettingsExW((string?)null, nint.Zero, nint.Zero, 0, nint.Zero);
                    }
                }
                finally
                {
                    if (hDesktop != IntPtr.Zero)
                    {
                        CloseDesktop(hDesktop);
                    }
                }
            })
            {
                IsBackground = true,
                Name = "SecondMonitor-TopologyDetach"
            };

            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
            thread.Join(TimeSpan.FromSeconds(3));
        }
        catch
        {
            // Falha não-fatal de detach
        }
    }

    /// <summary>
    /// Modo do driver que melhor mostra uma tela de <paramref name="width"/> x
    /// <paramref name="height"/>: primeiro a proporção mais próxima (faixas
    /// pretas menores), depois o maior que não passa do tamanho pedido (mais
    /// nítido sem gastar banda à toa); se todos passam, o menor deles.
    /// </summary>
    public static (int Width, int Height)? ChooseClosestMode(int width, int height, IEnumerable<(int Width, int Height)> modes)
    {
        if (width <= 0 || height <= 0)
        {
            return null;
        }

        double wanted = (double)width / height;
        long wantedArea = (long)width * height;

        return modes
            .Where(m => m.Width >= 640 && m.Height >= 480)
            .Distinct()
            .OrderBy(m => Math.Round(Math.Abs(Math.Log((double)m.Width / m.Height / wanted)), 2))
            .ThenBy(m => (long)m.Width * m.Height <= wantedArea ? 0 : 1)
            .ThenBy(m => (long)m.Width * m.Height <= wantedArea ? -(long)m.Width * m.Height : (long)m.Width * m.Height)
            .Select(m => ((int Width, int Height)?)m)
            .FirstOrDefault();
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
            var thread = new Thread(() =>
            {
                IntPtr hDesktop = IntPtr.Zero;
                try
                {
                    hDesktop = OpenDesktopW("Default", 0, false, 0x01FF);
                    if (hDesktop != IntPtr.Zero)
                    {
                        SetThreadDesktop(hDesktop);
                    }

                    string win32DeviceName = NormalizeDeviceName(deviceName);
                    var devMode = new DEVMODEW
                    {
                        DmSize = (ushort)Marshal.SizeOf<DEVMODEW>()
                    };

                    bool modeFound = EnumDisplaySettingsExW(win32DeviceName, EnumCurrentSettings, ref devMode, 0)
                                  || EnumDisplaySettingsExW(win32DeviceName, EnumRegistrySettings, ref devMode, 0)
                                  || EnumDisplaySettingsExW(win32DeviceName, 0, ref devMode, 0);

                    if (!modeFound)
                    {
                        devMode.DmSize = (ushort)Marshal.SizeOf<DEVMODEW>();
                        devMode.DmBitsPerPel = 32;
                    }

                    // Mapeia 1360x768 para 1366x768 (resolução física padrão do EDID de Chromebooks)
                    int targetModeWidth = (width == 1360 && height == 768) ? 1366 : Math.Max(640, width);
                    int targetModeHeight = Math.Max(480, height);

                    devMode.DmPositionX = positionX;
                    devMode.DmPositionY = positionY;
                    devMode.DmPelsWidth = (uint)targetModeWidth;
                    devMode.DmPelsHeight = (uint)targetModeHeight;
                    devMode.DmDisplayFrequency = (uint)Math.Clamp(refreshRateHz, 25, 240);
                    if (devMode.DmBitsPerPel == 0)
                    {
                        devMode.DmBitsPerPel = 32;
                    }

                    devMode.DmFields = DmPosition | DmPelsWidth | DmPelsHeight | DmDisplayFrequency | DmBitsPerPel;

                    int staged = ChangeDisplaySettingsExW(
                        win32DeviceName,
                        ref devMode,
                        nint.Zero,
                        CdsUpdateRegistry | CdsNoReset,
                        nint.Zero);

                    // Se falhar (ex: driver só aceita 60 Hz e foi solicitado 30 FPS):
                    if (staged != DispChangeSuccessful)
                    {
                        // 1ª tentativa: remove DmDisplayFrequency para que o driver use seu default nativo
                        devMode.DmFields = DmPosition | DmPelsWidth | DmPelsHeight | DmBitsPerPel;
                        staged = ChangeDisplaySettingsExW(
                            win32DeviceName,
                            ref devMode,
                            nint.Zero,
                            CdsUpdateRegistry | CdsNoReset,
                            nint.Zero);
                    }

                    // 2ª tentativa: o driver não tem o tamanho exato da tela do
                    // cliente (ex.: Chromebook 3:2 2256x1504). Usa o modo do
                    // driver com a proporção mais próxima — o vídeo segue a
                    // proporção do monitor virtual, então isto decide quanto
                    // de faixa preta sobra. Antes caía no modo 0 do driver,
                    // que costuma ser o menor da lista.
                    if (staged != DispChangeSuccessful)
                    {
                        var modes = new List<(int Width, int Height)>();
                        var probe = new DEVMODEW { DmSize = (ushort)Marshal.SizeOf<DEVMODEW>() };
                        for (int i = 0; i < 512 && EnumDisplaySettingsExW(win32DeviceName, i, ref probe, 0); i++)
                        {
                            modes.Add(((int)probe.DmPelsWidth, (int)probe.DmPelsHeight));
                        }

                        var best = ChooseClosestMode(targetModeWidth, targetModeHeight, modes);
                        if (best is { } mode)
                        {
                            devMode.DmPositionX = positionX;
                            devMode.DmPositionY = positionY;
                            devMode.DmPelsWidth = (uint)mode.Width;
                            devMode.DmPelsHeight = (uint)mode.Height;
                            devMode.DmFields = DmPosition | DmPelsWidth | DmPelsHeight | DmBitsPerPel;
                            staged = ChangeDisplaySettingsExW(
                                win32DeviceName,
                                ref devMode,
                                nint.Zero,
                                CdsUpdateRegistry | CdsNoReset,
                                nint.Zero);
                        }
                    }

                    if (staged != DispChangeSuccessful)
                    {
                        // 3ª tentativa: aplica somente DmPosition
                        devMode.DmPositionX = positionX;
                        devMode.DmPositionY = positionY;
                        devMode.DmFields = DmPosition;
                        staged = ChangeDisplaySettingsExW(
                            win32DeviceName,
                            ref devMode,
                            nint.Zero,
                            CdsUpdateRegistry | CdsNoReset,
                            nint.Zero);
                    }

                    if (staged == DispChangeSuccessful)
                    {
                        _ = ChangeDisplaySettingsExW((string?)null, nint.Zero, nint.Zero, 0, nint.Zero);
                    }
                }
                finally
                {
                    if (hDesktop != IntPtr.Zero)
                    {
                        CloseDesktop(hDesktop);
                    }
                }
            })
            {
                IsBackground = true,
                Name = "SecondMonitor-TopologyConfig"
            };

            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
            thread.Join(TimeSpan.FromSeconds(5));
        }
        catch
        {
            // Falha não-fatal de topologia
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DISPLAY_DEVICEW
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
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
    private static extern bool EnumDisplayDevicesW(
        string? lpDevice,
        uint iDevNum,
        ref DISPLAY_DEVICEW lpDisplayDevice,
        uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenDesktopW(string lpszDesktop, int dwFlags, bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(IntPtr hDesktop);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr hDesktop);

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
