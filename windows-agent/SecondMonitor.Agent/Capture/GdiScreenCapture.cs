using System.Buffers;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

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

    private readonly object _sync = new();
    private bool _isRunning;
    private DisplayInfo? _selectedDisplay;
    private int _targetWidth = 1280;
    private int _targetHeight = 720;
    private Bitmap? _sourceBitmap;
    private Bitmap? _scaledBitmap;

    public bool IsRunning
    {
        get
        {
            lock (_sync)
            {
                return _isRunning;
            }
        }
    }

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
                     ?? displays.FirstOrDefault(d => d.IsPrimary)
                     ?? displays[0];

        lock (_sync)
        {
            DisposeBitmaps();
            _selectedDisplay = chosen;
            _targetWidth = targetWidth > 0 ? targetWidth : 1280;
            _targetHeight = targetHeight > 0 ? targetHeight : 720;
            _sourceBitmap = new Bitmap(chosen.Width, chosen.Height, PixelFormat.Format24bppRgb);
            _scaledBitmap = (_targetWidth == chosen.Width && _targetHeight == chosen.Height)
                ? null
                : new Bitmap(_targetWidth, _targetHeight, PixelFormat.Format24bppRgb);
            _isRunning = true;
        }

        return Task.CompletedTask;
    }

    public ValueTask<RawFrame?> CaptureFrameAsync(CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return ValueTask.FromResult<RawFrame?>(null);
        }

        lock (_sync)
        {
            if (!_isRunning || _selectedDisplay is null || _sourceBitmap is null)
            {
                return ValueTask.FromResult<RawFrame?>(null);
            }

            long startTimestamp = Stopwatch.GetTimestamp();

            try
            {
                using (var gSource = Graphics.FromImage(_sourceBitmap))
                {
                    gSource.CopyFromScreen(
                        _selectedDisplay.BoundsX,
                        _selectedDisplay.BoundsY,
                        0,
                        0,
                        new Size(_selectedDisplay.Width, _selectedDisplay.Height),
                        CopyPixelOperation.SourceCopy);

                    DrawCursorOnGraphics(gSource, _selectedDisplay);
                }

                Bitmap targetBmp = _scaledBitmap ?? _sourceBitmap;
                if (_scaledBitmap is not null)
                {
                    using var gScaled = Graphics.FromImage(_scaledBitmap);
                    gScaled.CompositingMode = CompositingMode.SourceCopy;
                    gScaled.InterpolationMode = InterpolationMode.Bilinear;
                    gScaled.PixelOffsetMode = PixelOffsetMode.HighSpeed;
                    gScaled.DrawImage(_sourceBitmap, 0, 0, _targetWidth, _targetHeight);
                }

                var rect = new Rectangle(0, 0, _targetWidth, _targetHeight);
                BitmapData bmpData = targetBmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                try
                {
                    int rowBytes = _targetWidth * 3;
                    int totalBytes = rowBytes * _targetHeight;
                    byte[] buffer = ArrayPool<byte>.Shared.Rent(totalBytes);

                    if (bmpData.Stride == rowBytes)
                    {
                        Marshal.Copy(bmpData.Scan0, buffer, 0, totalBytes);
                    }
                    else
                    {
                        for (int y = 0; y < _targetHeight; y++)
                        {
                            IntPtr srcRow = IntPtr.Add(bmpData.Scan0, y * bmpData.Stride);
                            Marshal.Copy(srcRow, buffer, y * rowBytes, rowBytes);
                        }
                    }

                    double durationMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
                    return ValueTask.FromResult<RawFrame?>(new RawFrame(
                        buffer,
                        totalBytes,
                        _targetWidth,
                        _targetHeight,
                        rowBytes,
                        durationMs,
                        Stopwatch.GetTimestamp()));
                }
                finally
                {
                    targetBmp.UnlockBits(bmpData);
                }
            }
            catch
            {
                // Em caso de tela de bloqueio / UAC temporário que impeça BitBlt, retorna quadro sintético preto
                int rowBytes = _targetWidth * 3;
                int totalBytes = rowBytes * _targetHeight;
                byte[] fallbackBuffer = ArrayPool<byte>.Shared.Rent(totalBytes);
                Array.Clear(fallbackBuffer, 0, totalBytes);
                double durationMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;

                return ValueTask.FromResult<RawFrame?>(new RawFrame(
                    fallbackBuffer,
                    totalBytes,
                    _targetWidth,
                    _targetHeight,
                    rowBytes,
                    durationMs,
                    Stopwatch.GetTimestamp()));
            }
        }
    }

    private static void DrawCursorOnGraphics(Graphics g, DisplayInfo display)
    {
        var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref ci) || (ci.flags & CURSOR_SHOWING) == 0 || ci.hCursor == IntPtr.Zero)
        {
            return;
        }

        int relX = ci.ptScreenPos.x - display.BoundsX;
        int relY = ci.ptScreenPos.y - display.BoundsY;
        if (relX < 0 || relY < 0 || relX >= display.Width || relY >= display.Height)
        {
            return;
        }

        IntPtr hdc = g.GetHdc();
        try
        {
            DrawIconEx(hdc, relX, relY, ci.hCursor, 0, 0, 0, IntPtr.Zero, DI_NORMAL);
        }
        finally
        {
            g.ReleaseHdc(hdc);
        }
    }

    public ValueTask StopAsync()
    {
        lock (_sync)
        {
            _isRunning = false;
            _selectedDisplay = null;
            DisposeBitmaps();
        }

        return ValueTask.CompletedTask;
    }

    private void DisposeBitmaps()
    {
        _scaledBitmap?.Dispose();
        _scaledBitmap = null;
        _sourceBitmap?.Dispose();
        _sourceBitmap = null;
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
