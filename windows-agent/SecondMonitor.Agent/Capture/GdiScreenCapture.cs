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

    private readonly struct CaptureRequest
    {
        public readonly TaskCompletionSource<RawFrame?> Completion;
        public readonly CancellationToken CancellationToken;

        public CaptureRequest(TaskCompletionSource<RawFrame?> completion, CancellationToken cancellationToken)
        {
            Completion = completion;
            CancellationToken = cancellationToken;
        }
    }

    private readonly object _sync = new();
    private volatile bool _isRunning;
    private DisplayInfo? _selectedDisplay;
    private int _targetWidth = 1280;
    private int _targetHeight = 720;

    private Thread? _captureThread;
    private CancellationTokenSource? _workerCts;
    private Channel<CaptureRequest>? _channel;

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
                     ?? displays.FirstOrDefault(d => d.IsPrimary)
                     ?? displays[0];

        lock (_sync)
        {
            StopInternal();

            _selectedDisplay = chosen;
            _targetWidth = targetWidth > 0 ? targetWidth : 1280;
            _targetHeight = targetHeight > 0 ? targetHeight : 720;
            _workerCts = new CancellationTokenSource();
            _channel = Channel.CreateBounded<CaptureRequest>(new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropOldest
            });

            using var readyEvent = new ManualResetEventSlim(false);
            Exception? startupEx = null;

            _captureThread = new Thread(() =>
            {
                CaptureWorkerLoop(chosen, _targetWidth, _targetHeight, _channel.Reader, _workerCts.Token, readyEvent, ref startupEx);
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

        Channel<CaptureRequest>? channel;
        lock (_sync)
        {
            channel = _channel;
        }

        if (channel is null)
        {
            return ValueTask.FromResult<RawFrame?>(null);
        }

        var tcs = new TaskCompletionSource<RawFrame?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new CaptureRequest(tcs, ct);

        if (!channel.Writer.TryWrite(request))
        {
            return ValueTask.FromResult<RawFrame?>(null);
        }

        return new ValueTask<RawFrame?>(tcs.Task);
    }

    private void CaptureWorkerLoop(
        DisplayInfo display,
        int targetWidth,
        int targetHeight,
        ChannelReader<CaptureRequest> reader,
        CancellationToken workerCt,
        ManualResetEventSlim readyEvent,
        ref Exception? startupEx)
    {
        Bitmap? sourceBitmap = null;
        Bitmap? scaledBitmap = null;
        Graphics? gSource = null;
        Graphics? gScaled = null;
        IntPtr hInputDesk = IntPtr.Zero;

        try
        {
            try
            {
                hInputDesk = OpenDesktopW("Default", 0, false, DESKTOP_ALL_ACCESS);
                if (hInputDesk == IntPtr.Zero)
                {
                    hInputDesk = OpenInputDesktop(0, false, DESKTOP_ALL_ACCESS);
                }

                if (hInputDesk != IntPtr.Zero)
                {
                    SetThreadDesktop(hInputDesk);
                }
            }
            catch
            {
                // Fallback silencioso para o desktop padrão da sessão
            }

            sourceBitmap = new Bitmap(display.Width, display.Height, PixelFormat.Format24bppRgb);
            gSource = Graphics.FromImage(sourceBitmap);
            gSource.CompositingQuality = CompositingQuality.HighSpeed;
            gSource.InterpolationMode = InterpolationMode.Low;

            if (targetWidth != display.Width || targetHeight != display.Height)
            {
                scaledBitmap = new Bitmap(targetWidth, targetHeight, PixelFormat.Format24bppRgb);
                gScaled = Graphics.FromImage(scaledBitmap);
                gScaled.CompositingMode = CompositingMode.SourceCopy;
                gScaled.InterpolationMode = InterpolationMode.Bilinear;
                gScaled.PixelOffsetMode = PixelOffsetMode.HighSpeed;
            }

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
            bool hasSeenWindowOrContent = false;
            int emptyFrameCheckCount = 0;

            while (!workerCt.IsCancellationRequested)
            {
                CaptureRequest request;
                try
                {
                    var spinWait = new SpinWait();
                    while (!reader.TryRead(out request))
                    {
                        if (workerCt.IsCancellationRequested)
                        {
                            return;
                        }
                        spinWait.SpinOnce();
                    }
                }
                catch
                {
                    break;
                }

                if (request.CancellationToken.IsCancellationRequested)
                {
                    request.Completion.TrySetCanceled(request.CancellationToken);
                    continue;
                }

                long startTimestamp = Stopwatch.GetTimestamp();

                try
                {
                    // Captura tela inteira compositada pelo DWM para o monitor selecionado
                    gSource.CopyFromScreen(
                        display.BoundsX,
                        display.BoundsY,
                        0,
                        0,
                        new Size(display.Width, display.Height),
                        CopyPixelOperation.SourceCopy);

                    // Se for monitor virtual estendido e nenhuma janela estiver aberta nele (tela preta do Windows),
                    // desenha o fundo instrucional informativo apenas nos primeiros frames de inicialização.
                    if (!display.IsPrimary && !hasSeenWindowOrContent && emptyFrameCheckCount < 10)
                    {
                        emptyFrameCheckCount++;
                        if (IsDisplayFrameEmpty(sourceBitmap, display.Width, display.Height))
                        {
                            DrawVirtualDisplayPlaceholder(gSource, display.Width, display.Height);
                        }
                        else
                        {
                            hasSeenWindowOrContent = true;
                        }
                    }

                    DrawCursorOnGraphics(gSource, display);

                    Bitmap targetBmp;
                    if (scaledBitmap is not null && gScaled is not null)
                    {
                        gScaled.DrawImage(sourceBitmap, 0, 0, targetWidth, targetHeight);
                        targetBmp = scaledBitmap;
                    }
                    else
                    {
                        targetBmp = sourceBitmap;
                    }

                    var rect = new Rectangle(0, 0, targetWidth, targetHeight);
                    BitmapData bmpData = targetBmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                    try
                    {
                        int rowBytes = targetWidth * 3;
                        int totalBytes = rowBytes * targetHeight;
                        byte[] buffer = ArrayPool<byte>.Shared.Rent(totalBytes);

                        if (bmpData.Stride == rowBytes)
                        {
                            Marshal.Copy(bmpData.Scan0, buffer, 0, totalBytes);
                        }
                        else
                        {
                            for (int y = 0; y < targetHeight; y++)
                            {
                                IntPtr srcRow = IntPtr.Add(bmpData.Scan0, y * bmpData.Stride);
                                Marshal.Copy(srcRow, buffer, y * rowBytes, rowBytes);
                            }
                        }

                        double durationMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
                        var frame = new RawFrame(
                            buffer,
                            totalBytes,
                            targetWidth,
                            targetHeight,
                            rowBytes,
                            durationMs,
                            Stopwatch.GetTimestamp());

                        request.Completion.TrySetResult(frame);
                    }
                    finally
                    {
                        targetBmp.UnlockBits(bmpData);
                    }
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[GdiScreenCapture-ERROR] Frame capture exception: {ex}");
                    int rowBytes = targetWidth * 3;
                    int totalBytes = rowBytes * targetHeight;
                    byte[] fallbackBuffer = ArrayPool<byte>.Shared.Rent(totalBytes);
                    Array.Clear(fallbackBuffer, 0, totalBytes);
                    double durationMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;

                    var fallbackFrame = new RawFrame(
                        fallbackBuffer,
                        totalBytes,
                        targetWidth,
                        targetHeight,
                        rowBytes,
                        durationMs,
                        Stopwatch.GetTimestamp());

                    request.Completion.TrySetResult(fallbackFrame);
                }
            }
        }
        finally
        {
            gScaled?.Dispose();
            scaledBitmap?.Dispose();
            gSource?.Dispose();
            sourceBitmap?.Dispose();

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

    private static bool IsDisplayFrameEmpty(Bitmap bitmap, int width, int height)
    {
        var rect = new Rectangle(0, 0, width, height);
        BitmapData data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            unsafe
            {
                byte* scan0 = (byte*)data.Scan0;
                int stride = data.Stride;
                int stepX = Math.Max(1, width / 7);
                int stepY = Math.Max(1, height / 7);

                for (int y = stepY; y < height; y += stepY)
                {
                    byte* row = scan0 + (y * stride);
                    for (int x = stepX; x < width; x += stepX)
                    {
                        int offset = x * 3;
                        byte b = row[offset];
                        byte g = row[offset + 1];
                        byte r = row[offset + 2];
                        if (r > 2 || g > 2 || b > 2)
                        {
                            return false;
                        }
                    }
                }
            }
            return true;
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    private static void DrawVirtualDisplayPlaceholder(Graphics g, int width, int height)
    {
        using (var brush = new LinearGradientBrush(
            new Rectangle(0, 0, width, height),
            Color.FromArgb(15, 23, 42),
            Color.FromArgb(30, 41, 59),
            LinearGradientMode.ForwardDiagonal))
        {
            g.FillRectangle(brush, 0, 0, width, height);
        }

        using (var gridPen = new Pen(Color.FromArgb(30, 255, 255, 255), 1))
        {
            for (int x = 0; x < width; x += 80)
            {
                g.DrawLine(gridPen, x, 0, x, height);
            }
            for (int y = 0; y < height; y += 80)
            {
                g.DrawLine(gridPen, 0, y, width, y);
            }
        }

        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        int cardW = Math.Min(740, width - 40);
        int cardH = Math.Min(320, height - 40);
        int cardX = (width - cardW) / 2;
        int cardY = (height - cardH) / 2;

        using (var cardBrush = new SolidBrush(Color.FromArgb(220, 20, 27, 45)))
        using (var borderPen = new Pen(Color.FromArgb(140, 56, 189, 248), 2))
        {
            g.FillRectangle(cardBrush, cardX, cardY, cardW, cardH);
            g.DrawRectangle(borderPen, cardX, cardY, cardW, cardH);
        }

        using var titleFont = new Font("Segoe UI", 22, FontStyle.Bold);
        using var subtitleFont = new Font("Segoe UI", 13, FontStyle.Regular);
        using var hotkeyFont = new Font("Segoe UI", 14, FontStyle.Bold);
        using var detailFont = new Font("Segoe UI", 11, FontStyle.Regular);

        using var titleBrush = new SolidBrush(Color.White);
        using var subtitleBrush = new SolidBrush(Color.FromArgb(203, 213, 225));
        using var hotkeyBrush = new SolidBrush(Color.FromArgb(56, 189, 248));
        using var detailBrush = new SolidBrush(Color.FromArgb(148, 163, 184));

        using var centerFormat = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center
        };

        g.DrawString("🖥️ Segundo Monitor Virtual Estendido", titleFont, titleBrush, new RectangleF(cardX, cardY + 25, cardW, 40), centerFormat);
        g.DrawString("Esta área de trabalho virtual está ativa e conectada ao Chromebook.", subtitleFont, subtitleBrush, new RectangleF(cardX, cardY + 75, cardW, 30), centerFormat);
        g.DrawString("💡 Arraste janelas para cá ou use o atalho: Win + Shift + ➔", hotkeyFont, hotkeyBrush, new RectangleF(cardX, cardY + 120, cardW, 35), centerFormat);
        g.DrawString("Ao mover qualquer janela ou aplicativo para cá, ele aparecerá aqui instantaneamente.", subtitleFont, subtitleBrush, new RectangleF(cardX, cardY + 165, cardW, 30), centerFormat);
        g.DrawString($"Resolução Nativa: {width} × {height}  |  60 FPS  |  Transmissão WebRTC Ativa", detailFont, detailBrush, new RectangleF(cardX, cardY + 235, cardW, 30), centerFormat);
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
            _channel?.Writer.TryComplete();
            if (_captureThread is not null && _captureThread.IsAlive)
            {
                _captureThread.Join(500);
            }
            _workerCts.Dispose();
            _workerCts = null;
        }

        _captureThread = null;
        _channel = null;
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
