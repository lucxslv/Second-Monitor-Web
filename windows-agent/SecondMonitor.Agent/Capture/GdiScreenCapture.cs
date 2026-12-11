using System.Buffers;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace SecondMonitor.Agent.Capture;

public sealed class GdiScreenCapture : IScreenCaptureSource
{
    private const int ENUM_CURRENT_SETTINGS = -1;
    private const int DISPLAY_DEVICE_ATTACHED_TO_DESKTOP = 0x00000001;
    private const int DISPLAY_DEVICE_PRIMARY_DEVICE = 0x00000004;
    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;
    private const int CURSOR_SHOWING = 0x00000001;
    private const int DI_NORMAL = 0x0003;
    private const uint DESKTOP_ALL_ACCESS = 0x01FF;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICEW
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
        public string dmDeviceName;
        public short dmSpecVersion;
        public short dmDriverVersion;
        public short dmSize;
        public short dmDriverExtra;
        public int dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public int dmDisplayOrientation;
        public int dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel;
        public int dmPelsWidth;
        public int dmPelsHeight;
        public int dmDisplayFlags;
        public int dmDisplayFrequency;
        public int dmICMMethod;
        public int dmICMIntent;
        public int dmMediaType;
        public int dmDitherType;
        public int dmReserved1;
        public int dmReserved2;
        public int dmPanningWidth;
        public int dmPanningHeight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hCursor;
        public POINT ptScreenPos;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevicesW(string? lpDevice, uint iDevNum, ref DISPLAY_DEVICEW lpDisplayDevice, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsExW(string lpszDeviceName, int iModeNum, ref DEVMODEW lpDevMode, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern bool GetCursorInfo(ref CURSORINFO pci);

    [DllImport("user32.dll")]
    private static extern bool DrawIconEx(IntPtr hdc, int xLeft, int yTop, IntPtr hIcon, int cxWidth, int cyHeight, int istepIfAniCur, IntPtr hbrFlickerFreeDraw, int diFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenDesktopW(string lpszDesktop, int dwFlags, bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(IntPtr hDesktop);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr hDesktop);

    private const int SRCCOPY = 0x00CC0020;
    private const int COLORONCOLOR = 3;
    private const int HALFTONE = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [DllImport("user32.dll")]
    private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);

    [DllImport("gdi32.dll")]
    private static extern bool SetBrushOrgEx(IntPtr hdc, int x, int y, IntPtr lppt);

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize;
        public int biWidth;
        public int biHeight;
        public short biPlanes;
        public short biBitCount;
        public int biCompression;
        public int biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public int biClrUsed;
        public int biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool BitBlt(IntPtr hdcDest, int nXDest, int nYDest, int nWidth, int nHeight, IntPtr hdcSrc, int nXSrc, int nYSrc, int dwRop);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool StretchBlt(IntPtr hdcDest, int nXOriginDest, int nYOriginDest, int nWidthDest, int nHeightDest,
        IntPtr hdcSrc, int nXOriginSrc, int nYOriginSrc, int nWidthSrc, int nHeightSrc, int dwRop);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(IntPtr hdc, int iStretchMode);

    [DllImport("gdi32.dll")]
    private static extern bool GdiFlush();

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, [In] ref BITMAPINFO pbmi, uint iUsage, out IntPtr ppvBits, IntPtr hSection, uint dwOffset);

    private readonly object _sync = new();
    private readonly object _bufferLock = new();
    private volatile bool _isRunning;
    private DisplayInfo? _selectedDisplay;
    private int _targetWidth = 1280;
    private int _targetHeight = 720;
    private int _packedStride;
    private int _totalBytes;

    private byte[]? _cleanDesktopBuffer;
    private volatile bool _hasInitialFrame;
    private readonly ManualResetEventSlim _frameReadyEvent = new(false);

    private Thread? _captureThread;
    private CancellationTokenSource? _workerCts;

    // Cursor overlay resources
    private IntPtr _cursorHdc;
    private IntPtr _cursorBitmap;
    private IntPtr _cursorOldBitmap;
    private IntPtr _cursorBits;
    private const int CursorSize = 64;
    private IntPtr _lastCachedCursorHandle;
    private int _cachedHotX;
    private int _cachedHotY;

    public bool IsRunning => _isRunning;

    public IReadOnlyList<DisplayInfo> GetAvailableDisplays()
    {
        var list = new List<DisplayInfo>();
        uint devIndex = 0;

        while (true)
        {
            var dev = new DISPLAY_DEVICEW { cb = Marshal.SizeOf<DISPLAY_DEVICEW>() };
            if (!EnumDisplayDevicesW(null, devIndex, ref dev, 0))
            {
                break;
            }

            if ((dev.StateFlags & DISPLAY_DEVICE_ATTACHED_TO_DESKTOP) != 0)
            {
                var mode = new DEVMODEW { dmSize = (short)Marshal.SizeOf<DEVMODEW>() };
                if (EnumDisplaySettingsExW(dev.DeviceName, ENUM_CURRENT_SETTINGS, ref mode, 0) &&
                    mode.dmPelsWidth > 0 && mode.dmPelsHeight > 0)
                {
                    bool isPrimary = (dev.StateFlags & DISPLAY_DEVICE_PRIMARY_DEVICE) != 0;
                    string cleanName = string.IsNullOrWhiteSpace(dev.DeviceName)
                        ? $"DISPLAY{list.Count + 1}"
                        : dev.DeviceName.Replace(@"\\.\  ", "").Replace(@"\\.\", "").Trim();

                    list.Add(new DisplayInfo(
                        list.Count,
                        cleanName,
                        mode.dmPelsWidth,
                        mode.dmPelsHeight,
                        mode.dmPositionX,
                        mode.dmPositionY,
                        isPrimary));
                }
            }

            devIndex++;
        }

        if (list.Count == 0)
        {
            int fallbackW = Math.Max(1280, GetSystemMetrics(SM_CXSCREEN));
            int fallbackH = Math.Max(720, GetSystemMetrics(SM_CYSCREEN));
            list.Add(new DisplayInfo(0, "DISPLAY1", fallbackW, fallbackH, 0, 0, true));
        }

        return list;
    }

    public Task StartAsync(int displayIndex, int targetWidth, int targetHeight, CancellationToken ct)
    {
        var displays = GetAvailableDisplays();
        var chosen = displays.FirstOrDefault(d => d.Index == displayIndex)
                     ?? (displayIndex != 0
                         ? displays.FirstOrDefault(d => !d.IsPrimary && SecondMonitor.Agent.VirtualDisplay.Win32DisplayTopologyConfigurator.IsVirtualDisplayDevice(d.Name))
                           ?? displays.FirstOrDefault(d => !d.IsPrimary)
                         : null)
                     ?? displays.FirstOrDefault(d => d.IsPrimary)
                     ?? displays[0];

        lock (_sync)
        {
            StopInternal();

            _selectedDisplay = chosen;
            _targetWidth = targetWidth > 0 ? targetWidth : 1280;
            _targetHeight = targetHeight > 0 ? targetHeight : 720;
            _packedStride = _targetWidth * 4;
            _totalBytes = _packedStride * _targetHeight;

            lock (_bufferLock)
            {
                _cleanDesktopBuffer = new byte[_totalBytes];
                _hasInitialFrame = false;
            }
            _frameReadyEvent.Reset();

            InitCursorResources();

            _workerCts = new CancellationTokenSource();
            using var readyEvent = new ManualResetEventSlim(false);
            Exception? startupEx = null;

            _captureThread = new Thread(() =>
            {
                CaptureWorkerLoop(chosen, _targetWidth, _targetHeight, _totalBytes, _workerCts.Token, readyEvent, ref startupEx);
            })
            {
                IsBackground = true,
                Name = "SecondMonitor-ScreenCapture"
            };

            _captureThread.SetApartmentState(ApartmentState.MTA);
            _captureThread.Start();

            readyEvent.Wait(ct);

            if (startupEx is not null)
            {
                throw new InvalidOperationException($"Falha ao iniciar thread de captura de tela: {startupEx.Message}", startupEx);
            }

            _isRunning = true;
        }

        return Task.CompletedTask;
    }

    public ValueTask<RawFrame?> CaptureFrameAsync(CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !_isRunning)
        {
            return ValueTask.FromResult<RawFrame?>(null);
        }

        if (!_hasInitialFrame)
        {
            try
            {
                if (!_frameReadyEvent.Wait(1000, ct))
                {
                    return ValueTask.FromResult<RawFrame?>(null);
                }
            }
            catch (OperationCanceledException)
            {
                return ValueTask.FromResult<RawFrame?>(null);
            }
        }

        long startTimestamp = Stopwatch.GetTimestamp();
        int totalBytes = _totalBytes;
        int targetWidth = _targetWidth;
        int targetHeight = _targetHeight;
        int packedStride = _packedStride;
        DisplayInfo? display = _selectedDisplay;

        if (display is null || totalBytes <= 0)
        {
            return ValueTask.FromResult<RawFrame?>(null);
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(totalBytes);
        lock (_bufferLock)
        {
            if (_cleanDesktopBuffer is not null)
            {
                Buffer.BlockCopy(_cleanDesktopBuffer, 0, buffer, 0, totalBytes);
            }
            else
            {
                Array.Clear(buffer, 0, totalBytes);
            }
        }

        DrawCursorOnBgra(buffer, targetWidth, targetHeight, packedStride, display);

        double durationMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
        return ValueTask.FromResult<RawFrame?>(new RawFrame(
            buffer,
            totalBytes,
            targetWidth,
            targetHeight,
            packedStride,
            durationMs,
            Stopwatch.GetTimestamp()));
    }

    private void CaptureWorkerLoop(
        DisplayInfo display,
        int targetWidth,
        int targetHeight,
        int totalBytes,
        CancellationToken workerCt,
        ManualResetEventSlim readyEvent,
        ref Exception? startupEx)
    {
        IntPtr hInputDesk = IntPtr.Zero;
        IntPtr hdcScreen = IntPtr.Zero;
        IntPtr hdcMem = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr hOldBitmap = IntPtr.Zero;
        IntPtr pBits = IntPtr.Zero;

        try
        {
            try
            {
                hInputDesk = OpenInputDesktop(0, false, 0x01FF);
                if (hInputDesk == IntPtr.Zero)
                {
                    hInputDesk = OpenDesktopW("Default", 0, false, 0x01FF);
                }

                if (hInputDesk != IntPtr.Zero)
                {
                    SetThreadDesktop(hInputDesk);
                }
            }
            catch
            {
                // Fallback silencioso caso não possua privilégios para trocar desktop
            }

            hdcScreen = GetDC(IntPtr.Zero);
            if (hdcScreen == IntPtr.Zero)
            {
                throw new InvalidOperationException("Não foi possível obter o HDC do desktop do Windows.");
            }

            hdcMem = CreateCompatibleDC(hdcScreen);
            if (hdcMem == IntPtr.Zero)
            {
                throw new InvalidOperationException("Não foi possível criar Device Context compatível na memória.");
            }

            var bmi = new BITMAPINFO();
            bmi.bmiHeader.biSize = Marshal.SizeOf<BITMAPINFOHEADER>();
            bmi.bmiHeader.biWidth = targetWidth;
            bmi.bmiHeader.biHeight = -targetHeight; // Top-down DIB (BGRA32)
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;

            hBitmap = CreateDIBSection(hdcMem, ref bmi, 0, out pBits, IntPtr.Zero, 0);
            if (hBitmap == IntPtr.Zero || pBits == IntPtr.Zero)
            {
                throw new InvalidOperationException("Falha ao criar DIBSection acelerada na memória GDI.");
            }

            hOldBitmap = SelectObject(hdcMem, hBitmap);
            SetStretchBltMode(hdcMem, COLORONCOLOR);

            readyEvent.Set();
        }
        catch (Exception ex)
        {
            startupEx = ex;
            readyEvent.Set();
            return;
        }

        try
        {
            bool canUseDirectBitBlt = (targetWidth == display.Width && targetHeight == display.Height)
                || (display.Width >= targetWidth && display.Height >= targetHeight && Math.Abs(display.Width - targetWidth) <= 8 && display.Height == targetHeight);

            int failedBlits = 0;
            while (!workerCt.IsCancellationRequested)
            {
                try
                {
                    bool blitOk = canUseDirectBitBlt
                        ? BitBlt(hdcMem, 0, 0, targetWidth, targetHeight, hdcScreen, display.BoundsX, display.BoundsY, SRCCOPY)
                        : StretchBlt(hdcMem, 0, 0, targetWidth, targetHeight, hdcScreen, display.BoundsX, display.BoundsY, display.Width, display.Height, SRCCOPY);
                    GdiFlush();

                    if (!blitOk)
                    {
                        // Antes o retorno era ignorado: depois de uma troca de desktop
                        // (UAC, bloqueio) o BitBlt falhava para sempre e o último
                        // quadro bom seguia indo ao Chromebook — imagem congelada.
                        failedBlits++;
                        if (failedBlits == 1 || failedBlits % 250 == 0)
                        {
                            Console.Error.WriteLine($"[capture] GDI: BitBlt falhando em {display.Name} ({failedBlits}x); reabrindo o desktop e o DC da tela");
                        }

                        if (failedBlits % 25 == 0)
                        {
                            ReleaseDC(IntPtr.Zero, hdcScreen);
                            try
                            {
                                IntPtr desk = OpenInputDesktop(0, false, 0x01FF);
                                if (desk != IntPtr.Zero)
                                {
                                    SetThreadDesktop(desk);
                                    if (hInputDesk != IntPtr.Zero) CloseDesktop(hInputDesk);
                                    hInputDesk = desk;
                                }
                            }
                            catch
                            {
                                // Sem permissão para trocar de desktop: tenta só o DC novo.
                            }

                            hdcScreen = GetDC(IntPtr.Zero);
                        }

                        Thread.Sleep(10);
                        continue;
                    }

                    if (failedBlits > 0)
                    {
                        Console.Error.WriteLine($"[capture] GDI: captura de {display.Name} voltou depois de {failedBlits} falhas");
                        failedBlits = 0;
                    }

                    lock (_bufferLock)
                    {
                        if (_cleanDesktopBuffer is not null)
                        {
                            Marshal.Copy(pBits, _cleanDesktopBuffer, 0, totalBytes);
                            _hasInitialFrame = true;
                        }
                    }
                    _frameReadyEvent.Set();

                    // Delay adaptativo mínimo (2ms) para permitir alta taxa de atualização sem saturação ociosa de CPU
                    Thread.Sleep(2);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[GdiScreenCapture-ERROR] Frame capture exception: {ex}");
                    Thread.Sleep(10);
                }
            }
        }
        finally
        {
            if (hdcMem != IntPtr.Zero)
            {
                if (hOldBitmap != IntPtr.Zero)
                {
                    SelectObject(hdcMem, hOldBitmap);
                }
                DeleteDC(hdcMem);
            }

            if (hBitmap != IntPtr.Zero)
            {
                DeleteObject(hBitmap);
            }

            if (hdcScreen != IntPtr.Zero)
            {
                ReleaseDC(IntPtr.Zero, hdcScreen);
            }

            if (hInputDesk != IntPtr.Zero)
            {
                try
                {
                    CloseDesktop(hInputDesk);
                }
                catch
                {
                }
            }
        }
    }

    private void InitCursorResources()
    {
        if (_cursorHdc != IntPtr.Zero) return;

        _cursorHdc = CreateCompatibleDC(IntPtr.Zero);
        var bmi = new BITMAPINFO();
        bmi.bmiHeader.biSize = Marshal.SizeOf<BITMAPINFOHEADER>();
        bmi.bmiHeader.biWidth = CursorSize;
        bmi.bmiHeader.biHeight = -CursorSize;
        bmi.bmiHeader.biPlanes = 1;
        bmi.bmiHeader.biBitCount = 32;

        _cursorBitmap = CreateDIBSection(_cursorHdc, ref bmi, 0, out _cursorBits, IntPtr.Zero, 0);
        _cursorOldBitmap = SelectObject(_cursorHdc, _cursorBitmap);
    }

    private void CleanupCursorResources()
    {
        if (_cursorHdc != IntPtr.Zero)
        {
            if (_cursorOldBitmap != IntPtr.Zero)
            {
                SelectObject(_cursorHdc, _cursorOldBitmap);
                _cursorOldBitmap = IntPtr.Zero;
            }
            DeleteDC(_cursorHdc);
            _cursorHdc = IntPtr.Zero;
        }
        if (_cursorBitmap != IntPtr.Zero)
        {
            DeleteObject(_cursorBitmap);
            _cursorBitmap = IntPtr.Zero;
            _cursorBits = IntPtr.Zero;
        }
    }

    private unsafe void DrawCursorOnBgra(byte[] buffer, int width, int height, int stride, DisplayInfo display)
    {
        var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref ci) || (ci.flags & CURSOR_SHOWING) == 0 || ci.hCursor == IntPtr.Zero)
        {
            return;
        }

        int relX = ci.ptScreenPos.x - display.BoundsX;
        int relY = ci.ptScreenPos.y - display.BoundsY;
        if (relX < -CursorSize || relY < -CursorSize || relX >= display.Width || relY >= display.Height)
        {
            return;
        }

        if (width != display.Width || height != display.Height)
        {
            relX = (int)((double)relX * width / display.Width);
            relY = (int)((double)relY * height / display.Height);
        }

        int rawHotX = 0;
        int rawHotY = 0;
        if (ci.hCursor == _lastCachedCursorHandle)
        {
            rawHotX = _cachedHotX;
            rawHotY = _cachedHotY;
        }
        else if (GetIconInfo(ci.hCursor, out var ii))
        {
            rawHotX = ii.xHotspot;
            rawHotY = ii.yHotspot;
            if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
            if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
            _lastCachedCursorHandle = ci.hCursor;
            _cachedHotX = rawHotX;
            _cachedHotY = rawHotY;
        }

        if (width != display.Width || height != display.Height)
        {
            rawHotX = (int)((double)rawHotX * width / display.Width);
            rawHotY = (int)((double)rawHotY * height / display.Height);
        }

        relX -= rawHotX;
        relY -= rawHotY;

        if (_cursorHdc == IntPtr.Zero || _cursorBits == IntPtr.Zero) return;

        // Limpa o DC de cursor para transparência total
        new Span<byte>((void*)_cursorBits, CursorSize * CursorSize * 4).Clear();

        DrawIconEx(_cursorHdc, 0, 0, ci.hCursor, 0, 0, 0, IntPtr.Zero, DI_NORMAL);

        uint* pCursor = (uint*)_cursorBits;
        fixed (byte* pDstBase = buffer)
        {
            for (int cy = 0; cy < CursorSize; cy++)
            {
                int dy = relY + cy;
                if (dy < 0 || dy >= height) continue;

                uint* pDstRow = (uint*)(pDstBase + (dy * stride));
                for (int cx = 0; cx < CursorSize; cx++)
                {
                    int dx = relX + cx;
                    if (dx < 0 || dx >= width) continue;

                    uint pixel = pCursor[cy * CursorSize + cx];
                    if ((pixel & 0xFF000000) != 0 || (pixel & 0x00FFFFFF) != 0)
                    {
                        pDstRow[dx] = pixel;
                    }
                }
            }
        }
    }

    public ValueTask StopAsync()
    {
        lock (_sync)
        {
            StopInternal();
        }

        return ValueTask.CompletedTask;
    }

    private void StopInternal()
    {
        _isRunning = false;
        _selectedDisplay = null;

        if (_workerCts is not null)
        {
            _workerCts.Cancel();
            if (_captureThread is not null && _captureThread.IsAlive)
            {
                _captureThread.Join(500);
            }
            _workerCts.Dispose();
            _workerCts = null;
        }

        _captureThread = null;

        lock (_bufferLock)
        {
            _cleanDesktopBuffer = null;
            _hasInitialFrame = false;
        }
        _frameReadyEvent.Reset();

        CleanupCursorResources();
    }


    public void Dispose()
    {
        StopAsync().GetAwaiter().GetResult();
    }

    public ValueTask DisposeAsync()
    {
        return StopAsync();
    }
}
