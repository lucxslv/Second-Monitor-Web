using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SecondMonitor.Agent.Capture;

public sealed class GdiScreenCapture : IScreenCaptureSource
{
    private const int ENUM_CURRENT_SETTINGS = -1;
    private const int DISPLAY_DEVICE_ATTACHED_TO_DESKTOP = 0x00000001;
    private const int DISPLAY_DEVICE_PRIMARY_DEVICE = 0x00000004;
    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;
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

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevicesW(string? lpDevice, uint iDevNum, ref DISPLAY_DEVICEW lpDisplayDevice, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsExW(string lpszDeviceName, int iModeNum, ref DEVMODEW lpDevMode, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(IntPtr hDesktop);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr hDesktop);

    private const int SRCCOPY = 0x00CC0020;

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

    [DllImport("gdi32.dll")]
    private static extern bool GdiFlush();

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, [In] ref BITMAPINFO pbmi, uint iUsage, out IntPtr ppvBits, IntPtr hSection, uint dwOffset);

    private readonly object _sync = new();
    private volatile bool _isRunning;
    private DisplayInfo? _selectedDisplay;
    private int _targetWidth = 1280;
    private int _targetHeight = 720;
    private int _packedStride;
    private int _totalBytes;
    private int _surfaceWidth;
    private int _surfaceHeight;
    private FrameScaler? _scaler; // nulo = monitor no tamanho da transmissão
    private byte[]? _scaled;

    // Captura sob demanda, na thread de quem pede o quadro. Antes uma thread
    // copiava a tela sem parar (BitBlt + cópia a cada ~2 ms, ~300 vezes por
    // segundo, um núcleo inteiro e leituras constantes da composição do DWM,
    // disputando a GPU com o jogo) e cada quadro passava por mais duas cópias.
    // O DC da tela é pego e devolvido a cada captura (o ReleaseDC tem de ser
    // na mesma thread do GetDC); DC de memória e DIB vivem a sessão inteira.
    private IntPtr _memDc;
    private IntPtr _dib;
    private IntPtr _oldDib;
    private IntPtr _dibBits;
    private IntPtr _inputDesktop;
    private int _failedBlits;
    private bool _everCaptured;

    // Quadro composto entregue por WaitForFrameAsync (imagem + cursor).
    private byte[]? _frame;
    private bool _hasImage;
    private readonly CursorOverlay _cursor = new();

    // Sem aviso de mudança do Windows, a tela é conferida a cada 10 ms
    // enquanto o encoder espera (antes: a cada ~2 ms, sempre).
    private const int PollIntervalMs = 10;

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
        Start(
            DisplaySelection.Choose(
                GetAvailableDisplays(),
                displayIndex,
                SecondMonitor.Agent.VirtualDisplay.Win32DisplayTopologyConfigurator.IsVirtualDisplayDevice),
            targetWidth,
            targetHeight);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Inicia no monitor dado. O DXGI passa o dele por aqui: o índice pode
    /// apontar para outro monitor depois de uma mudança no arranjo.
    /// </summary>
    internal void Start(DisplayInfo chosen, int targetWidth, int targetHeight)
    {
        lock (_sync)
        {
            StopInternal();

            _selectedDisplay = chosen;
            _targetWidth = targetWidth > 0 ? targetWidth : 1280;
            _targetHeight = targetHeight > 0 ? targetHeight : 720;
            _packedStride = _targetWidth * 4;
            _totalBytes = _packedStride * _targetHeight;
            CreateSurface(chosen);

            _frame = new byte[_totalBytes];
            _hasImage = false;
            _everCaptured = false;
            _failedBlits = 0;
            _cursor.Forget();
            _isRunning = true;
        }
    }

    /// <summary>
    /// Superfície da foto, sempre no tamanho do monitor: a redução é a mesma do
    /// DXGI (<see cref="FrameScaler"/>). O StretchBlt descartava linhas e
    /// colunas, e a imagem mudava de aspecto quando o GDI cobria o DXGI.
    /// </summary>
    private void CreateSurface(DisplayInfo display)
    {
        _memDc = CreateCompatibleDC(IntPtr.Zero);
        if (_memDc == IntPtr.Zero)
        {
            throw new InvalidOperationException("Falha ao iniciar a captura de tela: não foi possível criar o DC de memória.");
        }

        var bmi = new BITMAPINFO();
        bmi.bmiHeader.biSize = Marshal.SizeOf<BITMAPINFOHEADER>();
        bmi.bmiHeader.biWidth = display.Width;
        bmi.bmiHeader.biHeight = -display.Height; // DIB de cima para baixo (BGRA32)
        bmi.bmiHeader.biPlanes = 1;
        bmi.bmiHeader.biBitCount = 32;

        _dib = CreateDIBSection(_memDc, ref bmi, 0, out _dibBits, IntPtr.Zero, 0);
        if (_dib == IntPtr.Zero || _dibBits == IntPtr.Zero)
        {
            ReleaseGdiResources();
            throw new InvalidOperationException("Falha ao iniciar a captura de tela: não foi possível criar a DIBSection.");
        }

        _oldDib = SelectObject(_memDc, _dib);
        _surfaceWidth = display.Width;
        _surfaceHeight = display.Height;
        bool sameSize = _targetWidth == display.Width && _targetHeight == display.Height;
        _scaler = sameSize ? null : new FrameScaler(display.Width, display.Height, _targetWidth, _targetHeight);
        _scaled = sameSize ? null : new byte[_totalBytes];
    }

    /// <summary>A última foto no tamanho da transmissão.</summary>
    private unsafe ReadOnlySpan<byte> Picture()
    {
        if (_scaler is null || _scaled is null)
        {
            return new ReadOnlySpan<byte>((void*)_dibBits, _totalBytes);
        }

        fixed (byte* target = _scaled)
        {
            _scaler.ScaleAll((byte*)_dibBits, _surfaceWidth * 4, target, _packedStride);
        }

        return _scaled;
    }

    /// <summary>O monitor mudou de lugar ou de tamanho: a próxima foto já sai da região nova.</summary>
    internal void MoveTo(DisplayInfo display)
    {
        lock (_sync)
        {
            if (!_isRunning)
            {
                return;
            }

            _selectedDisplay = display;
            if (display.Width != _surfaceWidth || display.Height != _surfaceHeight)
            {
                ReleaseGdiResources();
                CreateSurface(display);
                _everCaptured = false; // a foto antiga foi embora com a superfície
            }
        }
    }

    /// <summary>Quadro avulso com buffer próprio: foto da tela agora, com o cursor.</summary>
    public ValueTask<RawFrame?> CaptureFrameAsync(CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !_isRunning)
        {
            return ValueTask.FromResult<RawFrame?>(null);
        }

        lock (_sync)
        {
            DisplayInfo? display = _selectedDisplay;
            if (!_isRunning || display is null || _dibBits == IntPtr.Zero)
            {
                return ValueTask.FromResult<RawFrame?>(null);
            }

            long startTimestamp = Stopwatch.GetTimestamp();
            // Blit falhando (troca de desktop, UAC): segue com a última imagem boa, como antes.
            if (!Blit() && !_everCaptured)
            {
                return ValueTask.FromResult<RawFrame?>(null);
            }

            byte[] buffer = ArrayPool<byte>.Shared.Rent(_totalBytes);
            Picture().CopyTo(buffer);
            _cursor.DrawOnce(buffer, _targetWidth, _targetHeight, _packedStride,
                _cursor.Locate(display, _targetWidth, _targetHeight));

            return ValueTask.FromResult<RawFrame?>(new RawFrame(
                buffer,
                _totalBytes,
                _targetWidth,
                _targetHeight,
                _packedStride,
                Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
                startTimestamp));
        }
    }

    /// <summary>
    /// Confere a tela a cada <see cref="PollIntervalMs"/> ms até ela (ou o
    /// cursor) mudar, por no máximo <paramref name="maxWaitMs"/>. Devolve o
    /// quadro interno (válido até a próxima chamada) ou <see cref="RawFrame.Unchanged"/>.
    /// </summary>
    public ValueTask<RawFrame?> WaitForFrameAsync(int maxWaitMs, CancellationToken ct)
    {
        long startTimestamp = Stopwatch.GetTimestamp();
        long deadline = startTimestamp + (Stopwatch.Frequency * Math.Max(0, maxWaitMs) / 1000);
        while (true)
        {
            if (ct.IsCancellationRequested || !_isRunning)
            {
                return ValueTask.FromResult<RawFrame?>(null);
            }

            lock (_sync)
            {
                RawFrame? frame = PollOnce();
                if (frame is null || !frame.IsUnchanged)
                {
                    return ValueTask.FromResult(frame);
                }
            }

            long remainingTicks = deadline - Stopwatch.GetTimestamp();
            if (remainingTicks <= 0)
            {
                return ValueTask.FromResult<RawFrame?>(RawFrame.Unchanged);
            }

            int sleepMs = (int)Math.Min(PollIntervalMs, Math.Max(1, remainingTicks * 1000 / Stopwatch.Frequency));
            Thread.Sleep(sleepMs);
        }
    }

    /// <summary>Uma foto da tela comparada com o último quadro entregue.</summary>
    private RawFrame? PollOnce()
    {
        DisplayInfo? display = _selectedDisplay;
        if (!_isRunning || display is null || _frame is null || _dibBits == IntPtr.Zero)
        {
            return null;
        }

        long capturedAt = Stopwatch.GetTimestamp();
        if (!Blit())
        {
            // Sem foto nova: o encoder continua com a última imagem.
            return _hasImage ? RawFrame.Unchanged : null;
        }

        _everCaptured = true;
        var drawn = _cursor.Drawn;
        _cursor.Erase(_frame, _packedStride);
        var screen = Picture();
        bool imageChanged = !_hasImage || !screen.SequenceEqual(_frame.AsSpan(0, _totalBytes));
        var placement = _cursor.Locate(display, _targetWidth, _targetHeight);

        if (imageChanged)
        {
            screen.CopyTo(_frame);
            _hasImage = true;
            _cursor.Forget();
            _cursor.Apply(_frame, _targetWidth, _targetHeight, _packedStride, placement);
            // Duração = foto + comparação + cópia desta checagem (sem a espera).
            return SharedFrame(capturedAt, capturedAt);
        }

        if (placement != drawn)
        {
            _cursor.Apply(_frame, _targetWidth, _targetHeight, _packedStride, placement);
            return SharedFrame(capturedAt, capturedAt);
        }

        _cursor.Apply(_frame, _targetWidth, _targetHeight, _packedStride, drawn);
        return RawFrame.Unchanged;
    }

    private RawFrame SharedFrame(long startTimestamp, long capturedAt) => new(
        _frame!,
        _totalBytes,
        _targetWidth,
        _targetHeight,
        _packedStride,
        Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
        capturedAt,
        returnToPool: false);

    /// <summary>O encoder recebeu imagem de outra fonte: o próximo quadro sai inteiro.</summary>
    internal void ResetChangeTracking()
    {
        lock (_sync)
        {
            _hasImage = false;
            _cursor.Forget();
        }
    }

    private bool Blit()
    {
        var display = _selectedDisplay!;
        IntPtr screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
        {
            return OnBlitFailed(display);
        }

        bool ok;
        try
        {
            ok = BitBlt(_memDc, 0, 0, _surfaceWidth, _surfaceHeight, screenDc, display.BoundsX, display.BoundsY, SRCCOPY);
            GdiFlush();
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, screenDc);
        }

        if (!ok)
        {
            return OnBlitFailed(display);
        }

        if (_failedBlits > 0)
        {
            Console.Error.WriteLine($"[capture] GDI: captura de {display.Name} voltou depois de {_failedBlits} falhas");
            _failedBlits = 0;
        }

        return true;
    }

    /// <summary>
    /// O retorno do BitBlt não pode ser ignorado: depois de uma troca de
    /// desktop (UAC, bloqueio) ele falha até a thread mudar para o desktop de
    /// entrada atual, e a última imagem boa seguiria indo ao Chromebook.
    /// </summary>
    private bool OnBlitFailed(DisplayInfo display)
    {
        _failedBlits++;
        if (_failedBlits == 1 || _failedBlits % 250 == 0)
        {
            Console.Error.WriteLine($"[capture] GDI: BitBlt falhando em {display.Name} ({_failedBlits}x); reabrindo o desktop");
        }

        if (_failedBlits % 25 == 0)
        {
            try
            {
                IntPtr desk = OpenInputDesktop(0, false, DESKTOP_ALL_ACCESS);
                if (desk != IntPtr.Zero)
                {
                    if (SetThreadDesktop(desk))
                    {
                        if (_inputDesktop != IntPtr.Zero) CloseDesktop(_inputDesktop);
                        _inputDesktop = desk;
                    }
                    else
                    {
                        CloseDesktop(desk);
                    }
                }
            }
            catch
            {
                // Sem permissão para trocar de desktop: tenta de novo mais tarde.
            }
        }

        return false;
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
        ReleaseGdiResources();
        // O array fica com quem ainda o estiver lendo; a próxima sessão cria outro.
        _frame = null;
        _hasImage = false;
        _everCaptured = false;
        _cursor.Dispose();

        if (_inputDesktop != IntPtr.Zero)
        {
            try
            {
                CloseDesktop(_inputDesktop);
            }
            catch
            {
            }

            _inputDesktop = IntPtr.Zero;
        }
    }

    private void ReleaseGdiResources()
    {
        if (_memDc != IntPtr.Zero)
        {
            if (_oldDib != IntPtr.Zero)
            {
                SelectObject(_memDc, _oldDib);
                _oldDib = IntPtr.Zero;
            }

            DeleteDC(_memDc);
            _memDc = IntPtr.Zero;
        }

        if (_dib != IntPtr.Zero)
        {
            DeleteObject(_dib);
            _dib = IntPtr.Zero;
        }

        _dibBits = IntPtr.Zero;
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
