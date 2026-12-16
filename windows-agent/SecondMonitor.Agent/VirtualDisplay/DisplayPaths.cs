using System.Runtime.InteropServices;
using SecondMonitor.Agent.Capture;

namespace SecondMonitor.Agent.VirtualDisplay;

/// <summary>Uma saída de vídeo do PC como o Windows a vê agora.</summary>
internal readonly record struct DisplayTarget(
    string DeviceName,
    bool IsActive,
    bool IsAvailable,
    uint StatusFlags,
    bool IsVirtual)
{
    // DISPLAYCONFIG_TARGET_FORCED_AVAILABILITY_BOOT, _PATH e _SYSTEM.
    private const uint ForcedMask = 0x04 | 0x08 | 0x10;

    /// <summary>
    /// Há um monitor ligado nesta saída. Desligar a única tela do PC não a tira
    /// da área de trabalho: o Windows mantém a saída "forçada", sem monitor.
    /// </summary>
    public bool IsConnected => IsAvailable && (StatusFlags & ForcedMask) == 0;
}

/// <summary>
/// Caminhos de vídeo (placa → monitor) pela API CCD do Windows. Diferente do
/// EnumDisplayDevices, ela diz se existe mesmo um monitor ligado na saída.
/// </summary>
internal static class DisplayPaths
{
    internal const uint PathActive = 0x1;
    internal const uint InvalidModeIndex = 0xFFFFFFFF;
    internal const uint ModeTypeSource = 1;

    private const uint QdcAllPaths = 0x1;
    private const uint QdcOnlyActivePaths = 0x2;
    private const uint SdcUseSuppliedDisplayConfig = 0x20;
    private const uint SdcApply = 0x80;
    private const uint SdcAllowChanges = 0x400;
    private const int ErrorInsufficientBuffer = 122;
    private const uint GetSourceName = 1;

    /// <summary>
    /// Saídas em uso (<paramref name="activeOnly"/>, ~0,1 ms) ou também as que
    /// têm monitor ligado fora da área de trabalho (~0,3 ms). Vazio se o
    /// Windows não responder (tela de bloqueio, por exemplo).
    /// </summary>
    public static IReadOnlyList<DisplayTarget> ReadTargets(bool activeOnly)
    {
        if (!TryQuery(activeOnly ? QdcOnlyActivePaths : QdcAllPaths, out PathInfo[] paths, out _))
        {
            return [];
        }

        var targets = new List<DisplayTarget>();
        var seen = new HashSet<(Luid, uint)>();
        // A mesma saída aparece uma vez por fonte possível: vale a que está em uso.
        foreach (PathInfo path in paths.OrderByDescending(p => p.IsActive))
        {
            if ((!path.IsActive && !path.IsAvailable) || !seen.Add((path.TargetAdapter, path.TargetId)))
            {
                continue;
            }

            string name = SourceDeviceName(path);
            targets.Add(new DisplayTarget(
                name,
                path.IsActive,
                path.IsAvailable,
                path.TargetStatusFlags,
                Win32DisplayTopologyConfigurator.IsVirtualDisplayDevice(name)));
        }

        return targets;
    }

    /// <summary>
    /// Deixa na área de trabalho só as saídas com monitor ligado, com
    /// <paramref name="primaryDevice"/> como principal. O arranjo é aplicado
    /// sem gravar no banco do Windows: quando o monitor do PC voltar, vale o
    /// arranjo que o usuário tinha. Devolve o código do Windows (0 = aplicado)
    /// ou null se o monitor pedido ainda não apareceu.
    /// </summary>
    public static int? KeepOnlyConnected(string primaryDevice)
    {
        if (!TryQuery(QdcAllPaths, out PathInfo[] paths, out ModeInfo[] modes) ||
            PlanConnectedOnly(paths, modes, SourceDeviceName, primaryDevice) is not { } plan)
        {
            return null;
        }

        return SetDisplayConfig(
            (uint)plan.Paths.Length,
            plan.Paths,
            (uint)plan.Modes.Length,
            plan.Modes.Length == 0 ? null : plan.Modes,
            SdcApply | SdcUseSuppliedDisplayConfig | SdcAllowChanges);
    }

    /// <summary>
    /// Arranjo com um caminho por monitor ligado. Quem já está em uso mantém a
    /// resolução, deslocado para <paramref name="primaryDevice"/> cair na origem
    /// (o Windows chama de principal o monitor que está nela); quem está fora da
    /// área de trabalho entra com o modo que o Windows escolher.
    /// </summary>
    internal static (PathInfo[] Paths, ModeInfo[] Modes)? PlanConnectedOnly(
        IReadOnlyList<PathInfo> paths,
        IReadOnlyList<ModeInfo> modes,
        Func<PathInfo, string> sourceName,
        string primaryDevice)
    {
        var chosen = new List<PathInfo>();
        var usedSources = new HashSet<(Luid, uint)>();
        bool hasPrimary = false;
        var connected = paths
            .Where(p => new DisplayTarget(string.Empty, p.IsActive, p.IsAvailable, p.TargetStatusFlags, false).IsConnected)
            .GroupBy(p => (p.TargetAdapter, p.TargetId));
        foreach (var target in connected)
        {
            foreach (PathInfo path in target
                         .OrderByDescending(p => p.IsActive)
                         .ThenByDescending(p => DisplaySelection.SameDevice(sourceName(p), primaryDevice)))
            {
                if (!usedSources.Add((path.SourceAdapter, path.SourceId)))
                {
                    continue;
                }

                bool isPrimary = DisplaySelection.SameDevice(sourceName(path), primaryDevice);
                hasPrimary |= isPrimary;
                chosen.Insert(isPrimary ? 0 : chosen.Count, path);
                break;
            }
        }

        if (!hasPrimary)
        {
            return null;
        }

        ModeInfo? primaryMode = SourceMode(chosen[0], modes);
        int originX = primaryMode?.PositionX ?? 0;
        int originY = primaryMode?.PositionY ?? 0;

        var planPaths = new PathInfo[chosen.Count];
        var planModes = new List<ModeInfo>();
        for (int i = 0; i < chosen.Count; i++)
        {
            PathInfo path = chosen[i];
            ModeInfo? source = SourceMode(path, modes);
            bool keepModes = path.IsActive && source is not null && path.TargetModeIndex < modes.Count;
            path.SourceModeIndex = InvalidModeIndex;
            path.SourceStatusFlags = 0;
            if (keepModes)
            {
                ModeInfo moved = source!.Value;
                moved.PositionX -= originX;
                moved.PositionY -= originY;
                path.SourceModeIndex = (uint)planModes.Count;
                planModes.Add(moved);
                ModeInfo targetMode = modes[(int)path.TargetModeIndex];
                path.TargetModeIndex = (uint)planModes.Count;
                planModes.Add(targetMode);
            }
            else
            {
                path.TargetModeIndex = InvalidModeIndex;
            }

            path.Flags |= PathActive;
            planPaths[i] = path;
        }

        return (planPaths, planModes.ToArray());
    }

    private static ModeInfo? SourceMode(PathInfo path, IReadOnlyList<ModeInfo> modes) =>
        path.IsActive && path.SourceModeIndex < modes.Count && modes[(int)path.SourceModeIndex].InfoType == ModeTypeSource
            ? modes[(int)path.SourceModeIndex]
            : null;

    private static string SourceDeviceName(PathInfo path)
    {
        var name = new SourceDeviceNameInfo
        {
            Type = GetSourceName,
            Size = (uint)Marshal.SizeOf<SourceDeviceNameInfo>(),
            Adapter = path.SourceAdapter,
            Id = path.SourceId,
        };
        return DisplayConfigGetDeviceInfo(ref name) == 0 ? name.ViewGdiDeviceName : string.Empty;
    }

    private static bool TryQuery(uint flags, out PathInfo[] paths, out ModeInfo[] modes)
    {
        paths = [];
        modes = [];
        // O arranjo pode mudar entre as duas chamadas: com mais monitores que o
        // espaço reservado, pergunta o tamanho de novo.
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (GetDisplayConfigBufferSizes(flags, out uint pathCount, out uint modeCount) != 0)
            {
                return false;
            }

            paths = new PathInfo[pathCount];
            modes = new ModeInfo[modeCount];
            int result = QueryDisplayConfig(flags, ref pathCount, paths, ref modeCount, modes, nint.Zero);
            if (result == 0)
            {
                Array.Resize(ref paths, (int)pathCount);
                Array.Resize(ref modes, (int)modeCount);
                return true;
            }

            if (result != ErrorInsufficientBuffer)
            {
                return false;
            }
        }

        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Luid(uint Low, int High);

    /// <summary>DISPLAYCONFIG_PATH_INFO (72 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct PathInfo
    {
        public Luid SourceAdapter;
        public uint SourceId;
        public uint SourceModeIndex;
        public uint SourceStatusFlags;
        public Luid TargetAdapter;
        public uint TargetId;
        public uint TargetModeIndex;
        public uint OutputTechnology;
        public uint Rotation;
        public uint Scaling;
        public uint RefreshNumerator;
        public uint RefreshDenominator;
        public uint ScanLineOrdering;
        public int TargetAvailable;
        public uint TargetStatusFlags;
        public uint Flags;

        public readonly bool IsActive => (Flags & PathActive) != 0;
        public readonly bool IsAvailable => TargetAvailable != 0;
    }

    /// <summary>
    /// DISPLAYCONFIG_MODE_INFO (64 bytes), com os campos do modo de fonte. Num
    /// modo de alvo os mesmos bytes são o sinal de vídeo: só copiados, nunca lidos.
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Size = 64)]
    internal unsafe struct ModeInfo
    {
        public uint InfoType;
        public uint Id;
        public Luid Adapter;
        public uint Width;
        public uint Height;
        public uint PixelFormat;
        public int PositionX;
        public int PositionY;
        private fixed byte _rest[28];
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SourceDeviceNameInfo
    {
        public uint Type;
        public uint Size;
        public Luid Adapter;
        public uint Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string ViewGdiDeviceName;
    }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint pathCount, out uint modeCount);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(
        uint flags,
        ref uint pathCount,
        [In, Out] PathInfo[] paths,
        ref uint modeCount,
        [In, Out] ModeInfo[] modes,
        nint currentTopologyId);

    [DllImport("user32.dll")]
    private static extern int SetDisplayConfig(
        uint pathCount,
        [In] PathInfo[] paths,
        uint modeCount,
        [In] ModeInfo[]? modes,
        uint flags);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref SourceDeviceNameInfo info);
}
