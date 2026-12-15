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

    /// <summary>
    /// Monitor virtual anexado ao desktop, pelo adaptador que o criou. O
    /// Windows guarda o arranjo: se o usuário fez do virtual o principal, ele
    /// já volta como principal na sessão seguinte. Antes "virtual" queria dizer
    /// "não principal", e nesse caso o escolhido era o monitor FÍSICO: ele
    /// mudava para a resolução do Chromebook, era transmitido no lugar do
    /// virtual e era desanexado no fim da sessão. Um que acabou de aparecer tem
    /// preferência; sem nenhum virtual, null (nunca um físico qualquer).
    /// </summary>
    public static DisplayInfo? FindAttachedVirtualDisplay(
        IReadOnlyList<DisplayInfo> previousDisplays,
        IReadOnlyList<DisplayInfo> currentDisplays,
        Func<string, bool> isVirtual)
    {
        ArgumentNullException.ThrowIfNull(previousDisplays);
        ArgumentNullException.ThrowIfNull(currentDisplays);
        ArgumentNullException.ThrowIfNull(isVirtual);

        var virtualDisplays = currentDisplays.Where(d => isVirtual(d.Name)).ToList();
        return DetectNewlyAttachedDisplay(previousDisplays, virtualDisplays) ?? virtualDisplays.FirstOrDefault();
    }

    /// <summary>
    /// Posição do monitor virtual: ao lado do principal, conforme
    /// <paramref name="placement"/>. Se o próprio virtual é o principal ele
    /// fica onde está, na origem: calcular "ao lado do principal" o mandaria
    /// para o lado dele mesmo e desfaria a escolha do usuário.
    /// </summary>
    public static (int X, int Y) PlanPosition(
        IReadOnlyList<DisplayInfo> displays,
        string targetDeviceName,
        int width,
        int height,
        VirtualDisplayPlacement placement)
    {
        ArgumentNullException.ThrowIfNull(displays);

        DisplayInfo primary = displays.FirstOrDefault(d => d.IsPrimary)
                              ?? displays.FirstOrDefault()
                              ?? new DisplayInfo(0, @"\\.\DISPLAY1", 1920, 1080, 0, 0, true);
        if (primary.IsPrimary && DisplaySelection.SameDevice(primary.Name, targetDeviceName))
        {
            return (primary.BoundsX, primary.BoundsY);
        }

        return CalculateExtendedBounds(primary, width, height, placement);
    }

    /// <summary>
    /// Taxa de atualização do monitor virtual para transmitir a
    /// <paramref name="fps"/>: a menor taxa do driver que seja múltipla do fps
    /// e tenha pelo menos 60 Hz (cada quadro transmitido cai sempre no mesmo
    /// ponto da composição). Antes uma sessão de 30 fps punha o monitor em
    /// 30 Hz: como principal, janelas e mouse do PC inteiro andavam a 30 Hz.
    /// </summary>
    public static int ChooseRefreshRate(int fps, IEnumerable<int> supportedHz)
    {
        ArgumentNullException.ThrowIfNull(supportedHz);

        const int MinHz = 60;
        int wanted = Math.Clamp(fps, 1, 240);
        var rates = supportedHz.Where(hz => hz > 1).Distinct().OrderBy(hz => hz).ToList();
        if (rates.Count == 0)
        {
            return MinHz;
        }

        int multiple = rates.FirstOrDefault(hz => hz >= MinHz && hz % wanted == 0);
        if (multiple > 0)
        {
            return multiple;
        }

        int atLeast = rates.FirstOrDefault(hz => hz >= Math.Max(MinHz, wanted));
        return atLeast > 0 ? atLeast : rates[^1];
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

        // 0. Monitor virtual já anexado ao desktop: reutiliza, seja ou não o principal.
        attached = FindAttachedVirtualDisplay(previousDisplays, currentDisplays, IsVirtualDisplayDevice);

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

        var (targetX, targetY) = PlanPosition(
            currentDisplays.Count > 0 ? currentDisplays : previousDisplays,
            targetDeviceName,
            width,
            height,
            placement);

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

            refreshed = FindAttachedVirtualDisplay(previousDisplays, updatedDisplays, IsVirtualDisplayDevice);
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
        // Só o monitor virtual sai do desktop: um físico nunca é desligado daqui.
        // E só se sobrar outro: com o monitor do PC desligado ele é o único, e o
        // Windows refaz o arranjo sozinho quando ele é desplugado.
        if (IsVirtualDisplayDevice(deviceName) &&
            _captureSource.GetAvailableDisplays().Any(d => !DisplaySelection.SameDevice(d.Name, deviceName)))
        {
            DetachDisplay(deviceName);
        }

        return Task.CompletedTask;
    }

    public async Task<DisplayInfo> DropEmptyOutputsAsync(DisplayInfo display, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(display);

        // O Windows costuma largar a saída vazia sozinho quando aparece um
        // monitor. Enquanto ela for a principal, janelas, mouse e barra de
        // tarefas ficam num lugar que ninguém vê.
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (DisplayPaths.ReadTargets(activeOnly: true).All(t => t.IsConnected))
            {
                break;
            }

            int? result = DisplayPaths.KeepOnlyConnected(display.Name);
            Console.Error.WriteLine($"[monitor] saída sem monitor ainda na área de trabalho; deixando só {display.Name}: {(result is null ? "monitor virtual ainda não listado" : $"código {result}")}");
            await Task.Delay(200, ct).ConfigureAwait(false);
        }

        return _captureSource.GetAvailableDisplays()
                   .FirstOrDefault(d => DisplaySelection.SameDevice(d.Name, display.Name))
               ?? display;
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

    private static List<(int Width, int Height, int Hz)> ListModes(string win32DeviceName)
    {
        var modes = new List<(int Width, int Height, int Hz)>();
        var mode = new DEVMODEW { DmSize = (ushort)Marshal.SizeOf<DEVMODEW>() };
        for (int i = 0; i < 1024 && EnumDisplaySettingsExW(win32DeviceName, i, ref mode, 0); i++)
        {
            modes.Add(((int)mode.DmPelsWidth, (int)mode.DmPelsHeight, (int)mode.DmDisplayFrequency));
        }

        return modes;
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
                    devMode.DmDisplayFrequency = (uint)ChooseRefreshRate(
                        refreshRateHz,
                        ListModes(win32DeviceName)
                            .Where(m => m.Width == targetModeWidth && m.Height == targetModeHeight)
                            .Select(m => m.Hz));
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

                    // Se falhar (ex: o driver recusou a taxa de atualização):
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
                        var modes = ListModes(win32DeviceName).Select(m => (m.Width, m.Height));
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
