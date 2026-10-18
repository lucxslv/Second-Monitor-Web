using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SecondMonitor.Agent.VirtualDisplay;

/// <summary>
/// Adaptador IOCTL nativo para o driver Parsec Virtual Display Adapter (UMDF2 IDD).
/// Identificador de classe de interface: {00b41627-04c4-429e-a26e-0265cf50c8fa}.
/// Códigos IOCTL documentados:
/// - 0x0022e004: IOCTL_VDD_ADD (plug monitor virtual e retorna slot 0..15)
/// - 0x0022e008: IOCTL_VDD_REMOVE (unplug monitor virtual pelo índice de slot)
/// - 0x0022e00c: IOCTL_VDD_UPDATE (watchdog ping para manter os monitores conectados)
/// </summary>
public sealed class ParsecVddDriverAdapter : IVirtualDisplayDriverAdapter
{
    private static readonly Guid VddAdapterInterfaceGuid = new("00b41627-04c4-429e-a26e-0265cf50c8fa");

    private const uint IoctlVddAdd = 0x0022e004;
    private const uint IoctlVddRemove = 0x0022a008;
    private const uint IoctlVddUpdate = 0x0022a00c;
    private const uint IoctlVddVersion = 0x0022e010;

    private const uint DigcfPresent = 0x00000002;
    private const uint DigcfDeviceInterface = 0x00000010;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;

    public string DriverName => "Parsec Virtual Display Adapter";

    private string? _cachedDevicePath;

    public VirtualDisplayDriverStatus Probe()
    {
        using SafeFileHandle? handle = TryOpenAdapterHandle(out string? devicePath);
        if (handle is not null && !handle.IsInvalid)
        {
            return new VirtualDisplayDriverStatus(
                true,
                DriverName,
                $"Adaptador IDD ativo em {devicePath}");
        }

        return new VirtualDisplayDriverStatus(
            false,
            DriverName,
            "Driver Parsec VDD não instalado ou dispositivo inativo.");
    }

    public Task<int?> PlugMonitorAsync(CancellationToken ct)
    {
        using SafeFileHandle? handle = TryOpenAdapterHandle(out _);
        if (handle is null || handle.IsInvalid)
        {
            return Task.FromResult<int?>(null);
        }

        byte[] inBuffer = new byte[32];
        byte[] outBuffer = new byte[4];
        bool ok = DeviceIoControl(
            handle,
            IoctlVddAdd,
            inBuffer,
            (uint)inBuffer.Length,
            outBuffer,
            (uint)outBuffer.Length,
            out uint bytesReturned,
            nint.Zero);

        int slotIndex = (ok && bytesReturned >= sizeof(int)) ? BitConverter.ToInt32(outBuffer, 0) : -1;

        // Se falhou ou os 16 slots estão saturados por sessões anteriores órfãs,
        // limpa todos os slots e tenta plugar novamente
        if (slotIndex < 0)
        {
            UnplugAllMonitorsInternal(handle);
            Array.Clear(inBuffer, 0, inBuffer.Length);
            Array.Clear(outBuffer, 0, outBuffer.Length);
            ok = DeviceIoControl(
                handle,
                IoctlVddAdd,
                inBuffer,
                (uint)inBuffer.Length,
                outBuffer,
                (uint)outBuffer.Length,
                out bytesReturned,
                nint.Zero);

            slotIndex = (ok && bytesReturned >= sizeof(int)) ? BitConverter.ToInt32(outBuffer, 0) : -1;
        }

        if (slotIndex < 0)
        {
            return Task.FromResult<int?>(null);
        }

        _ = PingWatchdogInternal(handle);
        return Task.FromResult<int?>(slotIndex);
    }

    public Task<bool> UnplugMonitorAsync(int slotIndex, CancellationToken ct)
    {
        using SafeFileHandle? handle = TryOpenAdapterHandle(out _);
        if (handle is null || handle.IsInvalid)
        {
            return Task.FromResult(false);
        }

        byte[] inBuffer = new byte[32];
        inBuffer[1] = (byte)Math.Clamp(slotIndex, 0, 15);

        bool ok = DeviceIoControl(
            handle,
            IoctlVddRemove,
            inBuffer,
            (uint)inBuffer.Length,
            null,
            0,
            out _,
            nint.Zero);

        _ = PingWatchdogInternal(handle);
        return Task.FromResult(ok);
    }

    public Task<bool> PingWatchdogAsync(int slotIndex, CancellationToken ct)
    {
        using SafeFileHandle? handle = TryOpenAdapterHandle(out _);
        if (handle is null || handle.IsInvalid)
        {
            return Task.FromResult(false);
        }

        return Task.FromResult(PingWatchdogInternal(handle));
    }

    private static bool PingWatchdogInternal(SafeFileHandle handle)
    {
        byte[] inBuffer = new byte[32];
        return DeviceIoControl(
            handle,
            IoctlVddUpdate,
            inBuffer,
            (uint)inBuffer.Length,
            null,
            0,
            out _,
            nint.Zero);
    }

    private static void UnplugAllMonitorsInternal(SafeFileHandle handle)
    {
        for (int i = 0; i < 16; i++)
        {
            byte[] inBuffer = new byte[32];
            inBuffer[1] = (byte)i;
            _ = DeviceIoControl(
                handle,
                IoctlVddRemove,
                inBuffer,
                (uint)inBuffer.Length,
                null,
                0,
                out _,
                nint.Zero);
        }
        _ = PingWatchdogInternal(handle);
    }

    private SafeFileHandle? TryOpenAdapterHandle(out string? devicePath)
    {
        devicePath = _cachedDevicePath;
        if (!string.IsNullOrWhiteSpace(devicePath))
        {
            SafeFileHandle cachedHandle = CreateFileW(
                devicePath,
                GenericRead | GenericWrite,
                FileShareRead | FileShareWrite,
                nint.Zero,
                OpenExisting,
                0,
                nint.Zero);

            if (!cachedHandle.IsInvalid)
            {
                return cachedHandle;
            }

            cachedHandle.Dispose();
            _cachedDevicePath = null;
        }

        devicePath = null;
        Guid interfaceGuid = VddAdapterInterfaceGuid;
        nint devInfoSet = SetupDiGetClassDevsW(
            ref interfaceGuid,
            nint.Zero,
            nint.Zero,
            DigcfPresent | DigcfDeviceInterface);

        if (devInfoSet == nint.Zero || devInfoSet == -1)
        {
            return null;
        }

        try
        {
            var interfaceData = new SP_DEVICE_INTERFACE_DATA
            {
                CbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>()
            };

            if (!SetupDiEnumDeviceInterfaces(devInfoSet, nint.Zero, ref interfaceGuid, 0, ref interfaceData))
            {
                return null;
            }

            SetupDiGetDeviceInterfaceDetailW(devInfoSet, ref interfaceData, nint.Zero, 0, out uint requiredSize, nint.Zero);
            if (requiredSize == 0 || requiredSize > 4096)
            {
                return null;
            }

            nint detailBuffer = Marshal.AllocHGlobal((int)requiredSize);
            try
            {
                // cbSize of SP_DEVICE_INTERFACE_DETAIL_DATA_W is 8 on x64 and 6 on x86
                Marshal.WriteInt32(detailBuffer, nint.Size == 8 ? 8 : 6);
                if (!SetupDiGetDeviceInterfaceDetailW(
                        devInfoSet,
                        ref interfaceData,
                        detailBuffer,
                        requiredSize,
                        out _,
                        nint.Zero))
                {
                    return null;
                }

                nint pathPtr = detailBuffer + 4;
                devicePath = Marshal.PtrToStringUni(pathPtr);
                if (string.IsNullOrWhiteSpace(devicePath))
                {
                    return null;
                }

                SafeFileHandle handle = CreateFileW(
                    devicePath,
                    GenericRead | GenericWrite,
                    FileShareRead | FileShareWrite,
                    nint.Zero,
                    OpenExisting,
                    0,
                    nint.Zero);

                if (handle.IsInvalid)
                {
                    handle.Dispose();
                    return null;
                }

                return handle;
            }
            finally
            {
                Marshal.FreeHGlobal(detailBuffer);
            }
        }
        finally
        {
            _ = SetupDiDestroyDeviceInfoList(devInfoSet);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public uint CbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public nuint Reserved;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint SetupDiGetClassDevsW(
        ref Guid classGuid,
        nint enumerator,
        nint hwndParent,
        uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(
        nint deviceInfoSet,
        nint deviceInfoData,
        ref Guid interfaceClassGuid,
        uint memberIndex,
        ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(
        nint deviceInfoSet,
        ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData,
        nint deviceInterfaceDetailData,
        uint deviceInterfaceDetailDataSize,
        out uint requiredSize,
        nint deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(nint deviceInfoSet);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        nint lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        nint hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        [In] byte[]? lpInBuffer,
        uint nInBufferSize,
        [Out] byte[]? lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        nint lpOverlapped);
}
