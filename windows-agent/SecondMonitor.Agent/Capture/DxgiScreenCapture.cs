using System.Buffers;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using static Vortice.Direct3D11.D3D11;
using static Vortice.DXGI.DXGI;

namespace SecondMonitor.Agent.Capture;

/// <summary>
/// Capturador ultra-rápido de alto desempenho baseado na API DirectX Graphics Infrastructure (DXGI Desktop Duplication),
/// rodando diretamente na GPU com latência sub-milissegundo (~1ms) e zero impacto no Desktop Window Manager (DWM).
/// Inclui fallback automático e transparente para GDI acelerado caso o hardware ou sessão não permitam duplicação DXGI.
/// </summary>
public sealed class DxgiScreenCapture : IScreenCaptureSource
{
    private const uint DESKTOP_ALL_ACCESS = 0x01FF;
    private const int CURSOR_SHOWING = 0x0001;
    private const int DI_NORMAL = 0x0003;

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

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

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

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenDesktopW(string lpszDesktop, int dwFlags, bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(IntPtr hDesktop);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr hDesktop);

    [DllImport("user32.dll")]
    private static extern bool GetCursorInfo(ref CURSORINFO pci);

    [DllImport("user32.dll")]
    private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);

    [DllImport("user32.dll")]
    private static extern bool DrawIconEx(IntPtr hdc, int xLeft, int yTop, IntPtr hIcon, int cxWidth, int cyHeight, int istepIfAniCur, IntPtr hbrFlickerFreeDraw, int diFlags);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, [In] ref BITMAPINFO pbmi, uint iUsage, out IntPtr ppvBits, IntPtr hSection, uint dwOffset);

    private readonly object _sync = new();
    private readonly GdiScreenCapture _fallbackCapture = new();

    private volatile bool _isRunning;
    private bool _useDxgi;
    private DisplayInfo? _selectedDisplay;
    private int _targetWidth;
    private int _targetHeight;
    private int _sourceWidth;
    private int _sourceHeight;

    // DXGI: uma textura de staging, lida logo depois da cópia (ver ReadStagingFrame).
    private ID3D11Device? _d3dDevice;
    private ID3D11DeviceContext? _d3dContext;
    private IDXGIOutputDuplication? _duplication;
    private ID3D11Texture2D? _stagingTexture;

    // Cursor overlay resources
    private IntPtr _cursorHdc;
    private IntPtr _cursorBitmap;
    private IntPtr _cursorOldBitmap;
    private IntPtr _cursorBits;
    private const int CursorSize = 64;
    private IntPtr _lastCachedCursorHandle;
    private int _cachedHotX;
    private int _cachedHotY;

    // Cached last frame for zero-latency repeats during static screen
    private byte[]? _lastFrameBuffer;
    private int _lastFrameBytes;
    private int _lastFrameStride;
    private uint[]? _downscaleLineBuffer;

    // Vigia da captura. Uma duplicação recém-criada sempre entrega o quadro
    // atual da tela; se não entrega nada, ficou presa a uma saída que não
    // atualiza (comum logo depois do arranjo de monitores mudar, quando o
    // monitor virtual entra/sai) e o agente reenviaria o último quadro para
    // sempre: vídeo a 60 fps com a imagem parada no Chromebook.
    private const int FirstFrameTimeoutMs = 1000;
    private const int MaxStaleReinits = 3;
    private const int StatsIntervalSeconds = 10;
    private long _initTimestamp;
    private int _framesSinceInit;
    private int _staleReinits;
    private long _statsTimestamp;
    private int _statsNewFrames;
    private int _statsPointerOnly;
    private int _statsCalls;
    private int _statsRecoveries;

    // Vigia de DXGI parado no MEIO da sessão (ver DetectStall). Logs de
    // produção: 10 s com "0 quadros novos" até o Windows mandar ACCESS_LOST,
    // e o Chromebook recebendo a mesma imagem a 60 fps nesse tempo todo.
    private const int CursorStallMs = 700;
    private const int StaticCheckMs = 3000;
    private const int StallCooldownMs = 2000;
    private const double StaticMismatchThreshold = 0.03;
    private readonly CaptureActivityTracker _activity = new();
    private long _lastStallRecoveryTimestamp;
    private POINT _cursorAtLastAcquire;
    private long _cursorMovedSinceAcquireTimestamp;
    private readonly GdiScreenProbe _probe = new();

    // Se o DXGI cair (troca de modo, tela do UAC), a captura vai para o GDI e
    // volta a tentar o DXGI de tempos em tempos — antes ficava no GDI de vez.
    private const int InitialDxgiRetryMs = 2000;
    private const int MaxDxgiRetryMs = 30000;
    private bool _dxgiEligible;
    private int _dxgiRetryMs = InitialDxgiRetryMs;
    private long _nextDxgiRetryTimestamp;

    public bool IsRunning => _isRunning;

    public IReadOnlyList<DisplayInfo> GetAvailableDisplays() =>
        _fallbackCapture.GetAvailableDisplays();

    public async Task StartAsync(int displayIndex, int targetWidth, int targetHeight, CancellationToken ct)
    {
        var displays = GetAvailableDisplays();
        var chosen = displays.FirstOrDefault(d => d.Index == displayIndex)
                     ?? (displayIndex != 0
                         ? displays.FirstOrDefault(d => !d.IsPrimary && SecondMonitor.Agent.VirtualDisplay.Win32DisplayTopologyConfigurator.IsVirtualDisplayDevice(d.Name))
                           ?? displays.FirstOrDefault(d => !d.IsPrimary)
                         : null)
                     ?? displays.FirstOrDefault(d => d.IsPrimary)
                     ?? (displays.Count > 0 ? displays[0] : new DisplayInfo(0, "DISPLAY1", 1920, 1080, 0, 0, true));

        lock (_sync)
        {
            StopInternal();

            _selectedDisplay = chosen;
            _targetWidth = targetWidth > 0 ? targetWidth : chosen.Width;
            _targetHeight = targetHeight > 0 ? targetHeight : chosen.Height;

            bool isVirtual = !chosen.IsPrimary || SecondMonitor.Agent.VirtualDisplay.Win32DisplayTopologyConfigurator.IsVirtualDisplayDevice(chosen.Name);
            _dxgiEligible = !isVirtual;
            _dxgiRetryMs = InitialDxgiRetryMs;
            InitCursorResources();
            bool dxgiSuccess = !isVirtual && TryInitializeDxgi(chosen);
            if (dxgiSuccess)
            {
                _useDxgi = true;
                _isRunning = true;
                return;
            }

            Console.WriteLine($"[DxgiScreenCapture] Usando captura GDI acelerada (32-bit BGRA) para o display {chosen.Name} (índice {displayIndex}, Virtual={isVirtual}).");
            _useDxgi = false;
            _nextDxgiRetryTimestamp = Stopwatch.GetTimestamp() + MsToTicks(_dxgiRetryMs);
        }

        await _fallbackCapture.StartAsync(chosen.Index, targetWidth, targetHeight, ct).ConfigureAwait(false);
        _isRunning = true;
    }

    private bool TryInitializeDxgi(DisplayInfo display)
    {
        IntPtr hDesk = IntPtr.Zero;
        try
        {
            hDesk = OpenInputDesktop(0, false, DESKTOP_ALL_ACCESS);
            if (hDesk == IntPtr.Zero) hDesk = OpenDesktopW("Default", 0, false, DESKTOP_ALL_ACCESS);
            if (hDesk != IntPtr.Zero) SetThreadDesktop(hDesk);

            CreateDXGIFactory1(out IDXGIFactory1? factory).CheckError();
            if (factory is null) return false;

            using (factory)
            {
                var wanted = FindOutput(factory, display);
                if (wanted is null)
                {
                    Console.Error.WriteLine($"[capture] nenhuma saida DXGI corresponde a {display.Name}");
                    return false;
                }

                for (uint a = 0; factory.EnumAdapters1(a, out IDXGIAdapter1? adapter).Success; a++)
                {
                    if (adapter is null) continue;
                    using (adapter)
                    {
                        for (uint o = 0; adapter.EnumOutputs(o, out IDXGIOutput? output).Success; o++)
                        {
                            if (output is null) continue;
                            using (output)
                            {
                                var oDesc = output.Description;
                                string cleanName = oDesc.DeviceName.Replace(@"\\.\", "").Trim();
                                string targetClean = display.Name.Replace(@"\\.\", "").Trim();

                                // Saída escolhida por FindOutput (nome > posição > 1a saída).
                                if (a != wanted.Value.Adapter || o != wanted.Value.Output) continue;

                                // Recomeço limpo: uma tentativa anterior que falhou no meio
                                // não pode deixar device, duplicação ou textura para trás.
                                CleanupDxgi();

                                var resCreate = D3D11CreateDevice(
                                    adapter,
                                    DriverType.Unknown,
                                    DeviceCreationFlags.BgraSupport,
                                    new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 },
                                    out _d3dDevice,
                                    out _d3dContext);

                                if (!resCreate.Success || _d3dDevice is null || _d3dContext is null)
                                {
                                    CleanupDxgi();
                                    continue;
                                }

                                using var output1 = output.QueryInterface<IDXGIOutput1>();
                                try
                                {
                                    _duplication = output1.DuplicateOutput(_d3dDevice);
                                }
                                catch (Exception ex)
                                {
                                    Console.Error.WriteLine($"[capture] falha ao duplicar a saída DXGI de {cleanName}: {ex.Message}");
                                    CleanupDxgi();
                                    continue;
                                }

                                if (_duplication is null)
                                {
                                    CleanupDxgi();
                                    continue;
                                }

                                _sourceWidth = oDesc.DesktopCoordinates.Right - oDesc.DesktopCoordinates.Left;
                                _sourceHeight = oDesc.DesktopCoordinates.Bottom - oDesc.DesktopCoordinates.Top;

                                if (_sourceWidth <= 0 || _sourceHeight <= 0)
                                {
                                    _sourceWidth = display.Width;
                                    _sourceHeight = display.Height;
                                }

                                var stagingDesc = new Texture2DDescription
                                {
                                    Width = (uint)_sourceWidth,
                                    Height = (uint)_sourceHeight,
                                    MipLevels = 1,
                                    ArraySize = 1,
                                    Format = Format.B8G8R8A8_UNorm,
                                    SampleDescription = new SampleDescription(1, 0),
                                    Usage = ResourceUsage.Staging,
                                    CPUAccessFlags = CpuAccessFlags.Read,
                                    BindFlags = BindFlags.None
                                };

                                _stagingTexture = _d3dDevice!.CreateTexture2D(stagingDesc);
                                long now = Stopwatch.GetTimestamp();
                                _initTimestamp = now;
                                _framesSinceInit = 0;
                                _activity.Reset(now);
                                _cursorAtLastAcquire = CursorPosition(out _);
                                _cursorMovedSinceAcquireTimestamp = 0;
                                Console.Error.WriteLine($"[capture] DXGI ativo: {cleanName} ({_sourceWidth}x{_sourceHeight}) -> {_targetWidth}x{_targetHeight} (pedido {targetClean})");
                                return true;
                            }
                        }
                    }
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[DxgiScreenCapture] Exceção ao inicializar DXGI: {ex.Message}");
            CleanupDxgi();
            return false;
        }
        finally
        {
            if (hDesk != IntPtr.Zero)
            {
                try { CloseDesktop(hDesk); } catch { }
            }
        }
    }

    public ValueTask<RawFrame?> CaptureFrameAsync(CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !_isRunning)
        {
            return ValueTask.FromResult<RawFrame?>(null);
        }

        lock (_sync)
        {
            if (!_isRunning || _selectedDisplay is null)
            {
                return ValueTask.FromResult<RawFrame?>(null);
            }

            if (!_useDxgi && !TryReturnToDxgi())
            {
                return _fallbackCapture.CaptureFrameAsync(ct);
            }

            if (_duplication is null || _d3dContext is null || _stagingTexture is null)
            {
                return CachedFrame(Stopwatch.GetTimestamp());
            }

            long startTimestamp = Stopwatch.GetTimestamp();
            LogStatsIfDue(startTimestamp);
            _statsCalls++;

            if (_framesSinceInit == 0 && Stopwatch.GetElapsedTime(_initTimestamp).TotalMilliseconds > FirstFrameTimeoutMs)
            {
                _staleReinits++;
                Console.Error.WriteLine($"[capture] DXGI sem nenhum quadro em {FirstFrameTimeoutMs} ms ({_selectedDisplay.Name}); refazendo a captura ({_staleReinits}/{MaxStaleReinits})");
                if (_staleReinits >= MaxStaleReinits || !RestartDxgi())
                {
                    return SwitchToGdi(ct);
                }
            }

            try
            {
                // Polling não bloqueante (0 ms) a 60 fps; 100 ms só antes do primeiro quadro.
                uint timeout = _lastFrameBuffer is null ? 100u : 0u;
                var res = _duplication!.AcquireNextFrame(timeout, out var frameInfo, out var desktopResource);

                if (res.Success)
                {
                    try
                    {
                        // LastPresentTime 0 = só o cursor mudou; a imagem em cache já é a atual.
                        bool imageUpdated = desktopResource is not null && (frameInfo.LastPresentTime != 0 || _lastFrameBuffer is null);
                        long acquiredAt = Stopwatch.GetTimestamp();
                        _activity.OnAcquire(acquiredAt, imageUpdated);
                        _cursorAtLastAcquire = CursorPosition(out _);
                        _cursorMovedSinceAcquireTimestamp = 0;
                        _framesSinceInit++;
                        _staleReinits = 0;

                        if (imageUpdated)
                        {
                            using (desktopResource)
                            {
                                using var desktopTexture = desktopResource!.QueryInterface<ID3D11Texture2D>();
                                _d3dContext.CopyResource(_stagingTexture, desktopTexture);
                            }

                            _statsNewFrames++;
                            var frame = ReadStagingFrame(startTimestamp);
                            if (_fallbackCapture.IsRunning)
                            {
                                // O GDI só semeou o primeiro quadro; não pode ficar copiando a tela à toa.
                                _ = _fallbackCapture.StopAsync();
                            }

                            return ValueTask.FromResult<RawFrame?>(frame);
                        }

                        desktopResource?.Dispose();
                        _statsPointerOnly++;
                    }
                    finally
                    {
                        // REGRA DO DXGI: todo AcquireNextFrame com sucesso exige ReleaseFrame.
                        _duplication.ReleaseFrame();
                    }

                    // Só o cursor: o vigia roda aqui também. Com o mouse em
                    // movimento o DXGI nunca chega ao WaitTimeout, e a imagem
                    // parada passaria despercebida.
                    return CachedFrameOrRecover(startTimestamp, ct);
                }

                if (res.Code == Vortice.DXGI.ResultCode.WaitTimeout.Code)
                {
                    if (_lastFrameBuffer is null)
                    {
                        return SeedFromGdi(ct);
                    }

                    return CachedFrameOrRecover(startTimestamp, ct);
                }

                // Qualquer outro erro (AccessLost, InvalidCall, DeviceRemoved...): refaz a duplicação.
                try { _duplication.ReleaseFrame(); } catch { }
                Console.Error.WriteLine($"[capture] DXGI falhou ({res.Code:X8}); refazendo a captura de {_selectedDisplay.Name}");
                if (!RestartDxgi())
                {
                    return SwitchToGdi(ct);
                }

                return CachedFrame(startTimestamp);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[capture] exceção na captura DXGI de {_selectedDisplay.Name}: {ex.GetType().Name}: {ex.Message}");
            }

            return CachedFrame(startTimestamp);
        }
    }

    /// <summary>
    /// Copia o quadro que ACABOU de chegar. Map sem DoNotWait espera a cópia da
    /// GPU (~1 ms). O ping-pong antigo (duas texturas, DoNotWait) lia sempre o
    /// quadro ANTERIOR: depois de uma mudança única (um clique, uma tecla)
    /// seguida de tela parada, o Chromebook ficava com a imagem de antes do
    /// clique até a próxima mudança — a tela parecia não responder.
    /// </summary>
    private unsafe RawFrame ReadStagingFrame(long startTimestamp)
    {
        var mapped = _d3dContext!.Map(_stagingTexture!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            int outW = _targetWidth;
            int outH = _targetHeight;
            int packedStride = outW * 4;
            int totalBytes = packedStride * outH;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(totalBytes);

            byte* pSrc = (byte*)mapped.DataPointer;
            fixed (byte* pDst = buffer)
            {
                if (outW == _sourceWidth && outH == _sourceHeight)
                {
                    if (mapped.RowPitch == packedStride)
                    {
                        Buffer.MemoryCopy(pSrc, pDst, totalBytes, totalBytes);
                    }
                    else
                    {
                        for (int y = 0; y < outH; y++)
                        {
                            Buffer.MemoryCopy(pSrc + (y * mapped.RowPitch), pDst + (y * packedStride), packedStride, packedStride);
                        }
                    }
                }
                else
                {
                    // Nearest-neighbor com buffer de linha reutilizável (ex.: 1920x1080 -> 1366x768).
                    // FrameSampling.SourceIndex repete esta conta para a checagem de DXGI parado.
                    if (_downscaleLineBuffer == null || _downscaleLineBuffer.Length < _sourceWidth)
                    {
                        _downscaleLineBuffer = new uint[_sourceWidth];
                    }

                    fixed (uint* pLineBuf = _downscaleLineBuffer)
                    {
                        long stepX = ((long)_sourceWidth << 16) / outW;
                        long stepY = ((long)_sourceHeight << 16) / outH;
                        int lastCopiedSrcY = -1;
                        int srcRowBytes = _sourceWidth * 4;

                        for (int y = 0; y < outH; y++)
                        {
                            int srcY = (int)((y * stepY) >> 16);
                            if (srcY >= _sourceHeight) srcY = _sourceHeight - 1;
                            if (srcY != lastCopiedSrcY)
                            {
                                Buffer.MemoryCopy(pSrc + (srcY * mapped.RowPitch), pLineBuf, srcRowBytes, srcRowBytes);
                                lastCopiedSrcY = srcY;
                            }

                            uint* pDstRow = (uint*)(pDst + (y * packedStride));
                            long curX = 0;
                            for (int x = 0; x < outW; x++)
                            {
                                int srcX = (int)(curX >> 16);
                                if (srcX >= _sourceWidth) srcX = _sourceWidth - 1;
                                pDstRow[x] = pLineBuf[srcX];
                                curX += stepX;
                            }
                        }
                    }
                }
            }

            // Cache limpo ANTES do cursor, para não deixar rastro dele.
            UpdateLastFrameCache(buffer, totalBytes, packedStride);
            DrawCursorOnBgra(buffer, outW, outH, packedStride, _selectedDisplay!);

            return new RawFrame(
                buffer,
                totalBytes,
                outW,
                outH,
                packedStride,
                Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
                Stopwatch.GetTimestamp());
        }
        finally
        {
            _d3dContext.Unmap(_stagingTexture!, 0);
        }
    }

    /// <summary>Último quadro em cache com o cursor na posição atual.</summary>
    private ValueTask<RawFrame?> CachedFrame(long startTimestamp)
    {
        if (_lastFrameBuffer is null || _selectedDisplay is null)
        {
            return ValueTask.FromResult<RawFrame?>(null);
        }

        byte[] cached = ArrayPool<byte>.Shared.Rent(_lastFrameBytes);
        Buffer.BlockCopy(_lastFrameBuffer, 0, cached, 0, _lastFrameBytes);
        DrawCursorOnBgra(cached, _targetWidth, _targetHeight, _lastFrameStride, _selectedDisplay);

        return ValueTask.FromResult<RawFrame?>(new RawFrame(
            cached,
            _lastFrameBytes,
            _targetWidth,
            _targetHeight,
            _lastFrameStride,
            Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
            Stopwatch.GetTimestamp()));
    }

    /// <summary>
    /// O DXGI às vezes para de entregar quadros sem erro nenhum, e o agente
    /// reenviava a mesma imagem a 60 fps. Dois sinais de que ele travou, sem
    /// refazer a captura à toa numa tela parada de verdade:
    ///  1. o cursor andou neste monitor e nada chegou (o DXGI sempre avisa
    ///     quando o cursor anda — a atualização vem em um ou dois quadros);
    ///  2. depois de 3 s de silêncio, uma foto GDI da tela diferente do
    ///     último quadro enviado (um vídeo tocando, por exemplo).
    /// </summary>
    /// <summary>Quadro em cache, ou refaz a captura se o vigia acusar travamento.</summary>
    private ValueTask<RawFrame?> CachedFrameOrRecover(long startTimestamp, CancellationToken ct)
    {
        string? stall = DetectStall();
        if (stall is not null)
        {
            _statsRecoveries++;
            _lastStallRecoveryTimestamp = Stopwatch.GetTimestamp();
            Console.Error.WriteLine($"[capture] DXGI parado em {_selectedDisplay!.Name}: {stall}; refazendo a captura");
            if (!RestartDxgi())
            {
                return SwitchToGdi(ct);
            }
        }

        return CachedFrame(startTimestamp);
    }

    private string? DetectStall()
    {
        if (_selectedDisplay is null || _lastFrameBuffer is null ||
            Stopwatch.GetElapsedTime(_lastStallRecoveryTimestamp).TotalMilliseconds < StallCooldownMs)
        {
            return null;
        }

        long now = Stopwatch.GetTimestamp();

        // 1. DXGI mudo de todo: o cursor andou e nem o aviso do cursor chegou.
        double acquireIdleMs = Stopwatch.GetElapsedTime(_activity.LastAcquire, now).TotalMilliseconds;
        var cursor = CursorPosition(out bool cursorShowing);
        bool cursorMoved = cursor.x != _cursorAtLastAcquire.x || cursor.y != _cursorAtLastAcquire.y;
        if (cursorMoved && cursorShowing && (IsOnDisplay(cursor) || IsOnDisplay(_cursorAtLastAcquire)))
        {
            if (_cursorMovedSinceAcquireTimestamp == 0)
            {
                _cursorMovedSinceAcquireTimestamp = now;
            }
            else if (Stopwatch.GetElapsedTime(_cursorMovedSinceAcquireTimestamp, now).TotalMilliseconds >= CursorStallMs)
            {
                return $"o cursor andou e nada chegou em {acquireIdleMs:F0} ms";
            }
        }

        // 2. Imagem sem mudar há 3 s (avisos só do cursor não contam): confere
        //    com a tela real.
        if (!_activity.TryBeginStaticCheck(now, MsToTicks(StaticCheckMs)))
        {
            return null;
        }

        double idleMs = Stopwatch.GetElapsedTime(_activity.LastImage, now).TotalMilliseconds;
        double mismatch = _probe.CompareWithScreen(
            _selectedDisplay, _sourceWidth, _sourceHeight,
            _lastFrameBuffer, _lastFrameBytes, _targetWidth, _targetHeight, _lastFrameStride);
        return mismatch >= StaticMismatchThreshold
            ? $"a tela mudou ({mismatch:P0} dos pontos conferidos) e nada chegou em {idleMs:F0} ms"
            : null;
    }

    private bool RestartDxgi()
    {
        CleanupDxgi();
        // O arranjo de monitores pode ter mudado (monitor virtual entrou/saiu):
        // posição e tamanho atuais, não os do início.
        _selectedDisplay = RefreshDisplay(_selectedDisplay!);
        return TryInitializeDxgi(_selectedDisplay);
    }

    private ValueTask<RawFrame?> SwitchToGdi(CancellationToken ct)
    {
        CleanupDxgi();
        _useDxgi = false;
        _nextDxgiRetryTimestamp = Stopwatch.GetTimestamp() + MsToTicks(_dxgiRetryMs);
        Console.Error.WriteLine($"[capture] usando captura GDI em {_selectedDisplay!.Name}; o DXGI volta a ser tentado em {_dxgiRetryMs / 1000} s");
        try
        {
            if (!_fallbackCapture.IsRunning)
            {
                _fallbackCapture.StartAsync(_selectedDisplay.Index, _targetWidth, _targetHeight, ct).GetAwaiter().GetResult();
            }

            return _fallbackCapture.CaptureFrameAsync(ct);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[capture] GDI também falhou em {_selectedDisplay.Name}: {ex.Message}");
            return CachedFrame(Stopwatch.GetTimestamp());
        }
    }

    /// <summary>
    /// Estando no GDI por uma falha passageira do DXGI (troca de modo, tela do
    /// UAC), tenta voltar ao DXGI com espera crescente (2 s, 4 s... até 30 s).
    /// </summary>
    private bool TryReturnToDxgi()
    {
        if (!_dxgiEligible || Stopwatch.GetTimestamp() < _nextDxgiRetryTimestamp)
        {
            return false;
        }

        if (!RestartDxgi())
        {
            _dxgiRetryMs = Math.Min(_dxgiRetryMs * 2, MaxDxgiRetryMs);
            _nextDxgiRetryTimestamp = Stopwatch.GetTimestamp() + MsToTicks(_dxgiRetryMs);
            return false;
        }

        Console.Error.WriteLine($"[capture] de volta ao DXGI em {_selectedDisplay!.Name}");
        _useDxgi = true;
        _dxgiRetryMs = InitialDxgiRetryMs;
        return true;
    }

    /// <summary>O primeiro AcquireNextFrame deu timeout antes de qualquer pixel: semeia o cache pelo GDI.</summary>
    private ValueTask<RawFrame?> SeedFromGdi(CancellationToken ct)
    {
        if (!_fallbackCapture.IsRunning)
        {
            _fallbackCapture.StartAsync(_selectedDisplay!.Index, _targetWidth, _targetHeight, ct).GetAwaiter().GetResult();
        }

        var seed = _fallbackCapture.CaptureFrameAsync(ct).GetAwaiter().GetResult();
        if (seed is not null)
        {
            UpdateLastFrameCache(seed.Buffer, seed.DataLength, seed.Stride);
        }

        return ValueTask.FromResult(seed);
    }

    private void LogStatsIfDue(long now)
    {
        if (_statsTimestamp != 0 && Stopwatch.GetElapsedTime(_statsTimestamp, now).TotalSeconds < StatsIntervalSeconds)
        {
            return;
        }

        if (_statsTimestamp != 0 && _selectedDisplay is not null)
        {
            int repeated = Math.Max(0, _statsCalls - _statsNewFrames - _statsPointerOnly);
            string recoveries = _statsRecoveries > 0 ? $", {_statsRecoveries} travamento(s) recuperado(s)" : string.Empty;
            Console.Error.WriteLine($"[capture] {_selectedDisplay.Name} DXGI: {_statsNewFrames} quadros novos, {_statsPointerOnly} só do cursor, {repeated} repetidos em {StatsIntervalSeconds} s{recoveries}");
        }

        _statsTimestamp = now;
        _statsNewFrames = 0;
        _statsPointerOnly = 0;
        _statsCalls = 0;
        _statsRecoveries = 0;
    }

    private static POINT CursorPosition(out bool showing)
    {
        var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref ci))
        {
            showing = false;
            return default;
        }

        showing = (ci.flags & CURSOR_SHOWING) != 0;
        return ci.ptScreenPos;
    }

    private bool IsOnDisplay(POINT p)
    {
        var d = _selectedDisplay;
        return d is not null &&
               p.x >= d.BoundsX && p.x < d.BoundsX + d.Width &&
               p.y >= d.BoundsY && p.y < d.BoundsY + d.Height;
    }

    private static long MsToTicks(int ms) => Stopwatch.Frequency * ms / 1000;

    private void UpdateLastFrameCache(byte[] buffer, int totalBytes, int stride)
    {
        if (_lastFrameBuffer is null || _lastFrameBuffer.Length < totalBytes)
        {
            _lastFrameBuffer = new byte[totalBytes];
        }
        Buffer.BlockCopy(buffer, 0, _lastFrameBuffer, 0, totalBytes);
        _lastFrameBytes = totalBytes;
        _lastFrameStride = stride;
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

    /// <summary>
    /// Saída DXGI do monitor pedido. Antes qualquer critério valia e o laço
    /// pegava a PRIMEIRA saída que casasse — inclusive "é o principal e é a
    /// 1a saída do 1o adaptador", que pode ser outro monitor (o virtual)
    /// logo depois de o arranjo mudar. Agora: nome exato, senão a posição na
    /// área de trabalho, e só então a 1a saída.
    /// </summary>
    private static (uint Adapter, uint Output)? FindOutput(IDXGIFactory1 factory, DisplayInfo display)
    {
        string target = display.Name.Replace(@"\\.\", "").Trim();
        (uint, uint)? byPosition = null;
        (uint, uint)? firstOutput = null;
        for (uint a = 0; factory.EnumAdapters1(a, out IDXGIAdapter1? adapter).Success; a++)
        {
            if (adapter is null) continue;
            using (adapter)
            {
                for (uint o = 0; adapter.EnumOutputs(o, out IDXGIOutput? output).Success; o++)
                {
                    if (output is null) continue;
                    using (output)
                    {
                        var desc = output.Description;
                        string name = desc.DeviceName.Replace(@"\\.\", "").Trim();
                        if (string.Equals(name, target, StringComparison.OrdinalIgnoreCase))
                        {
                            return (a, o);
                        }

                        if (byPosition is null && desc.AttachedToDesktop &&
                            desc.DesktopCoordinates.Left == display.BoundsX && desc.DesktopCoordinates.Top == display.BoundsY)
                        {
                            byPosition = (a, o);
                        }

                        if (firstOutput is null && display.IsPrimary && desc.AttachedToDesktop && a == 0 && o == 0)
                        {
                            firstOutput = (a, o);
                        }
                    }
                }
            }
        }

        return byPosition ?? firstOutput;
    }

    /// <summary>Geometria atual do monitor (pelo nome); a antiga se ele sumiu.</summary>
    private DisplayInfo RefreshDisplay(DisplayInfo display)
    {
        try
        {
            return _fallbackCapture.GetAvailableDisplays()
                .FirstOrDefault(d => string.Equals(d.Name, display.Name, StringComparison.OrdinalIgnoreCase)) ?? display;
        }
        catch
        {
            return display;
        }
    }

    public ValueTask StopAsync()
    {
        lock (_sync)
        {
            StopInternal();
        }

        return _fallbackCapture.StopAsync();
    }

    private void StopInternal()
    {
        _isRunning = false;
        _useDxgi = false;
        _selectedDisplay = null;
        _lastFrameBuffer = null;
        _lastFrameBytes = 0;
        _downscaleLineBuffer = null;
        _staleReinits = 0;
        _statsTimestamp = 0;
        _lastStallRecoveryTimestamp = 0;
        _dxgiEligible = false;

        CleanupDxgi();
        CleanupCursorResources();
        _probe.Release();
    }

    private void CleanupDxgi()
    {
        _stagingTexture?.Dispose();
        _stagingTexture = null;

        _duplication?.Dispose();
        _duplication = null;

        _d3dContext?.Dispose();
        _d3dContext = null;

        _d3dDevice?.Dispose();
        _d3dDevice = null;
    }

    public void Dispose()
    {
        StopAsync().GetAwaiter().GetResult();
        _fallbackCapture.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        await _fallbackCapture.DisposeAsync().ConfigureAwait(false);
    }
}

public sealed class CompositeScreenCaptureFactory
{
    public IScreenCaptureSource CreateCaptureSource() => new DxgiScreenCapture();
}
