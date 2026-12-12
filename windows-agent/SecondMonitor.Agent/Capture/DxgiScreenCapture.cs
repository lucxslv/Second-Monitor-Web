using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using static Vortice.Direct3D11.D3D11;
using static Vortice.DXGI.DXGI;

namespace SecondMonitor.Agent.Capture;

/// <summary>
/// Captura pela duplicação de saída do DXGI (Desktop Duplication), com GDI de
/// reserva quando o DXGI não está disponível ou para de entregar quadros.
///
/// O encoder pede o próximo quadro com <see cref="WaitForFrameAsync"/>: a
/// chamada espera o Windows apresentar uma imagem nova (ou o cursor mudar) e
/// devolve na hora em que ela chega, com o instante da apresentação. Tela
/// parada = <see cref="RawFrame.Unchanged"/>, sem cópia nem conversão.
/// O quadro devolvido é o buffer interno, reescrito no lugar (imagem lida
/// direto da textura de staging, cursor desenhado por cima com
/// <see cref="CursorOverlay"/>): vale até a próxima chamada.
/// </summary>
public sealed class DxgiScreenCapture : IScreenCaptureSource
{
    private const uint DESKTOP_ALL_ACCESS = 0x01FF;
    private const int CURSOR_SHOWING = 0x0001;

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

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTSetProcessSchedulingPriorityClass(IntPtr hProcess, int priority);

    private const int D3DKMT_SCHEDULINGPRIORITYCLASS_HIGH = 4;
    private static int s_processGpuPriorityRaised;

    private readonly object _sync = new();
    private readonly GdiScreenCapture _fallbackCapture = new();

    private volatile bool _isRunning;
    private bool _useDxgi;
    private DisplayInfo? _selectedDisplay;
    private int _targetWidth;
    private int _targetHeight;
    private int _sourceWidth;
    private int _sourceHeight;

    // DXGI: uma textura de staging, lida logo depois da cópia (ver ReadStagingIntoFrame).
    private ID3D11Device? _d3dDevice;
    private ID3D11DeviceContext? _d3dContext;
    private IDXGIOutputDuplication? _duplication;
    private ID3D11Texture2D? _stagingTexture;

    // Quadro composto (imagem + cursor), reescrito no lugar a cada captura.
    // Antes eram três cópias por quadro novo (staging -> buffer do pool ->
    // cache "limpo") e mais uma do quadro inteiro quando só o cursor andava.
    private byte[]? _frame;
    private int _frameBytes;
    private int _frameStride;
    private bool _hasImage;
    private readonly CursorOverlay _cursor = new();
    // Em qual fonte está a imagem que o encoder recebeu por último: ao trocar
    // de DXGI para GDI o GDI precisa entregar o quadro inteiro de novo.
    private bool _lastDeliveryFromDxgi;

    // Redução nearest-neighbor: coluna de origem de cada coluna de destino e,
    // quando a escala é quase 1 (1366 -> 1360), trechos contínuos copiados de uma vez.
    private int[]? _columnMap;
    private int _columnMapWidth;
    private (int Dst, int Src, int Len)[]? _columnRuns;
    private uint[]? _downscaleLineBuffer;

    // Leitura parcial: só as regiões que o DXGI marca como alteradas (dirty
    // rects e destinos dos move rects) vão da GPU para o staging e do staging
    // para o quadro. Digitar, rolar uma janela ou um vídeo num canto mexem em
    // uma fração da tela; antes a tela inteira (8 MB em 1080p) era copiada e
    // lida a cada imagem nova. A imagem inteira volta a ser lida quando a lista
    // falta, quando a mudança cobre mais da metade da tela, depois de qualquer
    // escrita no quadro que não veio do staging e a cada segundo (rede de
    // segurança contra uma região perdida).
    private const int DirtyRectBytes = 16;  // RECT
    private const int MoveRectBytes = 24;   // DXGI_OUTDUPL_MOVE_RECT
    private const double MaxPartialAreaFraction = 0.5;
    private const int FullReadbackIntervalMs = 1000;
    private Vortice.RawRect[] _dirtyRects = new Vortice.RawRect[32];
    private OutduplMoveRect[] _moveRects = new OutduplMoveRect[32];
    private Vortice.RawRect[] _changedRects = new Vortice.RawRect[32];
    private int _changedCount;
    private bool[]? _sourceRowChanged;
    // O staging tem a imagem inteira atual (houve leitura inteira nesta
    // duplicação) e o quadro, fora o cursor, é a leitura dele.
    private bool _stagingComplete;
    private bool _frameFromStaging;
    private long _lastFullReadbackTimestamp;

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
    private bool _dxgiEverDelivered;
    private long _statsTimestamp;
    private int _statsNewFrames;
    private int _statsPointerOnly;
    private int _statsCalls;
    private int _statsRecoveries;
    private int _statsPartialReads;
    private double _statsReadMs;
    private double _statsGpuWaitMs;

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
    private bool _isVirtualDisplay;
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
            _frameStride = _targetWidth * 4;
            _frameBytes = _frameStride * _targetHeight;
            _frame = new byte[_frameBytes];
            _frameFromStaging = false;
            _hasImage = false;
            _cursor.Forget();

            // O DXGI vale para qualquer monitor, inclusive o virtual (IDD) do
            // modo estender. Antes o monitor virtual ia direto para o GDI: cópia
            // da tela inteira pela CPU a cada poucos milissegundos, sem saber o
            // que mudou e sem o instante da apresentação. Se o driver não
            // suportar a duplicação (DuplicateOutput falha) ou ela não entregar
            // quadros, o GDI assume como antes.
            _isVirtualDisplay = !chosen.IsPrimary || SecondMonitor.Agent.VirtualDisplay.Win32DisplayTopologyConfigurator.IsVirtualDisplayDevice(chosen.Name);
            _dxgiEligible = true;
            _dxgiEverDelivered = false;
            _dxgiRetryMs = InitialDxgiRetryMs;
            if (TryInitializeDxgi(chosen))
            {
                _useDxgi = true;
                _isRunning = true;
                return;
            }

            // Monitor virtual sem duplicação: o driver não suporta, não adianta
            // tentar de novo a cada poucos segundos.
            _dxgiEligible = !_isVirtualDisplay;
            Console.WriteLine($"[DxgiScreenCapture] Usando captura GDI (32-bit BGRA) para o display {chosen.Name} (índice {displayIndex}, Virtual={_isVirtualDisplay}).");
            _useDxgi = false;
            _nextDxgiRetryTimestamp = Stopwatch.GetTimestamp() + MsToTicks(_dxgiRetryMs);
        }

        await _fallbackCapture.StartAsync(chosen.Index, _targetWidth, _targetHeight, ct).ConfigureAwait(false);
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

                                RaiseGpuPriority(_d3dDevice);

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
                                _stagingComplete = false;
                                _columnMapWidth = 0; // a fonte pode ter mudado de tamanho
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

    /// <summary>
    /// Quadro avulso com buffer próprio (testes, diagnóstico). O encoder usa
    /// <see cref="WaitForFrameAsync"/>.
    /// </summary>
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

            long startTimestamp = Stopwatch.GetTimestamp();
            RawFrame? frame = NextFrame(0, ct);
            if (frame is null || (!frame.IsUnchanged && !ReferenceEquals(frame.Buffer, _frame)))
            {
                return ValueTask.FromResult(frame); // nada, ou quadro próprio do GDI
            }

            byte[] copy = ArrayPool<byte>.Shared.Rent(_frameBytes);
            Buffer.BlockCopy(_frame!, 0, copy, 0, _frameBytes);
            return ValueTask.FromResult<RawFrame?>(new RawFrame(
                copy,
                _frameBytes,
                _targetWidth,
                _targetHeight,
                _frameStride,
                Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
                frame.IsUnchanged ? Stopwatch.GetTimestamp() : frame.TimestampTicks));
        }
    }

    /// <summary>
    /// Espera até <paramref name="maxWaitMs"/> por uma imagem nova ou pelo
    /// cursor mudar. Devolve o quadro interno (válido até a próxima chamada),
    /// <see cref="RawFrame.Unchanged"/> se nada mudou, ou null sem captura.
    /// </summary>
    public ValueTask<RawFrame?> WaitForFrameAsync(int maxWaitMs, CancellationToken ct)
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
                if (_lastDeliveryFromDxgi)
                {
                    // O encoder tem a imagem do DXGI: o GDI entrega a dele inteira.
                    _fallbackCapture.ResetChangeTracking();
                    _lastDeliveryFromDxgi = false;
                }

                return _fallbackCapture.WaitForFrameAsync(maxWaitMs, ct);
            }

            RawFrame? frame = NextFrame(maxWaitMs, ct);
            _lastDeliveryFromDxgi = _useDxgi;
            return ValueTask.FromResult(frame);
        }
    }

    /// <summary>Próximo quadro do DXGI: imagem nova, cursor novo ou <see cref="RawFrame.Unchanged"/>.</summary>
    private RawFrame? NextFrame(int maxWaitMs, CancellationToken ct)
    {
        var display = _selectedDisplay!;
        if (_duplication is null || _d3dContext is null || _stagingTexture is null)
        {
            return _hasImage ? CursorUpdate(Stopwatch.GetTimestamp()) : null;
        }

        long startTimestamp = Stopwatch.GetTimestamp();
        LogStatsIfDue(startTimestamp);
        _statsCalls++;

        if (_framesSinceInit == 0 && Stopwatch.GetElapsedTime(_initTimestamp).TotalMilliseconds > FirstFrameTimeoutMs)
        {
            _staleReinits++;
            Console.Error.WriteLine($"[capture] DXGI sem nenhum quadro em {FirstFrameTimeoutMs} ms ({display.Name}); refazendo a captura ({_staleReinits}/{MaxStaleReinits})");
            if (_staleReinits >= MaxStaleReinits || !RestartDxgi())
            {
                return SwitchToGdi(ct);
            }
        }

        try
        {
            // Antes da primeira imagem espera até 100 ms; depois, o que o loop pedir
            // (0 = só o que já chegou). A espera acaba no instante em que o DWM
            // apresenta um quadro novo ou o cursor muda.
            bool awaitingFirstImage = !_hasImage || _framesSinceInit == 0;
            uint timeout = awaitingFirstImage ? 100u : (uint)Math.Clamp(maxWaitMs, 0, 500);
            var res = _duplication!.AcquireNextFrame(timeout, out var frameInfo, out var desktopResource);

            if (res.Success)
            {
                bool imageUpdated;
                long acquiredAt;
                try
                {
                    // LastPresentTime 0 = só o cursor mudou; a imagem atual já está no quadro.
                    // A primeira imagem de uma duplicação nova é sempre lida inteira.
                    imageUpdated = desktopResource is not null && (frameInfo.LastPresentTime != 0 || awaitingFirstImage);
                    acquiredAt = Stopwatch.GetTimestamp();
                    _activity.OnAcquire(acquiredAt, imageUpdated);
                    _cursorAtLastAcquire = CursorPosition(out _);
                    _cursorMovedSinceAcquireTimestamp = 0;
                    _framesSinceInit++;
                    _staleReinits = 0;

                    if (imageUpdated)
                    {
                        bool partial = !awaitingFirstImage && CanReadPartially(frameInfo, acquiredAt);
                        // Até a leitura terminar, staging e quadro não valem como base
                        // para a próxima leitura parcial (uma falha no meio força a inteira).
                        _stagingComplete = false;
                        _frameFromStaging = false;
                        using (var desktopTexture = desktopResource!.QueryInterface<ID3D11Texture2D>())
                        {
                            if (partial)
                            {
                                for (int i = 0; i < _changedCount; i++)
                                {
                                    var r = _changedRects[i];
                                    _d3dContext.CopySubresourceRegion(
                                        _stagingTexture, 0, (uint)r.Left, (uint)r.Top, 0,
                                        desktopTexture, 0, new Box(r.Left, r.Top, 0, r.Right, r.Bottom, 1));
                                }
                            }
                            else
                            {
                                _d3dContext.CopyResource(_stagingTexture, desktopTexture);
                            }
                        }

                        ReadStagingIntoFrame(partial);
                        _stagingComplete = true;
                        _frameFromStaging = true;
                        if (partial)
                        {
                            _statsPartialReads++;
                        }
                        else
                        {
                            _lastFullReadbackTimestamp = acquiredAt;
                        }

                        _statsReadMs += Stopwatch.GetElapsedTime(acquiredAt).TotalMilliseconds;
                    }
                }
                finally
                {
                    desktopResource?.Dispose();
                    // REGRA DO DXGI: todo AcquireNextFrame com sucesso exige ReleaseFrame.
                    _duplication.ReleaseFrame();
                }

                if (imageUpdated)
                {
                    _statsNewFrames++;
                    _hasImage = true;
                    _dxgiEverDelivered = true;
                    if (_fallbackCapture.IsRunning)
                    {
                        // O GDI só cobriu o início; não fica com DC e DIB à toa.
                        _ = _fallbackCapture.StopAsync();
                    }

                    _cursor.Apply(_frame!, _targetWidth, _targetHeight, _frameStride,
                        _cursor.Locate(display, _targetWidth, _targetHeight));
                    // Duração = cópia e leitura a partir da chegada do quadro (sem a espera).
                    return SharedFrame(acquiredAt, PresentTimestamp(frameInfo.LastPresentTime, acquiredAt));
                }

                // Só o cursor: o vigia roda aqui também. Com o mouse em
                // movimento o DXGI nunca chega ao WaitTimeout, e a imagem
                // parada passaria despercebida.
                _statsPointerOnly++;
                return CursorUpdateOrRecover(acquiredAt, ct);
            }

            if (res.Code == Vortice.DXGI.ResultCode.WaitTimeout.Code)
            {
                if (awaitingFirstImage)
                {
                    // Duplicação nova ainda sem imagem: o GDI cobre até ela
                    // entregar (ou o vigia desistir dela).
                    return SeedFromGdi(Stopwatch.GetTimestamp(), ct);
                }

                return CursorUpdateOrRecover(Stopwatch.GetTimestamp(), ct);
            }

            // Qualquer outro erro (AccessLost, InvalidCall, DeviceRemoved...): refaz a duplicação.
            try { _duplication.ReleaseFrame(); } catch { }
            Console.Error.WriteLine($"[capture] DXGI falhou ({res.Code:X8}); refazendo a captura de {display.Name}");
            if (!RestartDxgi())
            {
                return SwitchToGdi(ct);
            }

            return _hasImage ? CursorUpdate(startTimestamp) : null;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[capture] exceção na captura DXGI de {display.Name}: {ex.GetType().Name}: {ex.Message}");
        }

        return _hasImage ? CursorUpdate(startTimestamp) : null;
    }

    /// <summary>
    /// Instante da imagem: o LastPresentTime do DXGI vem do mesmo relógio do
    /// Stopwatch (QueryPerformanceCounter). Fora do esperado, o da captura.
    /// </summary>
    private static long PresentTimestamp(long lastPresentTime, long acquiredAt)
    {
        if (Stopwatch.IsHighResolution && lastPresentTime > 0 && lastPresentTime <= acquiredAt &&
            acquiredAt - lastPresentTime < Stopwatch.Frequency)
        {
            return lastPresentTime;
        }

        return acquiredAt;
    }

    private RawFrame SharedFrame(long startTimestamp, long contentTimestamp) => new(
        _frame!,
        _frameBytes,
        _targetWidth,
        _targetHeight,
        _frameStride,
        Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
        contentTimestamp,
        returnToPool: false);

    /// <summary>Redesenha o cursor se ele mudou; senão, nada mudou.</summary>
    private RawFrame CursorUpdate(long startTimestamp)
    {
        var placement = _cursor.Locate(_selectedDisplay!, _targetWidth, _targetHeight);
        if (placement == _cursor.Drawn)
        {
            return RawFrame.Unchanged;
        }

        _cursor.Apply(_frame!, _targetWidth, _targetHeight, _frameStride, placement);
        return SharedFrame(startTimestamp, Stopwatch.GetTimestamp());
    }

    /// <summary>
    /// Lê a textura de staging que ACABOU de receber a cópia direto para o
    /// quadro. Map sem DoNotWait espera a cópia da GPU (~1 ms). O ping-pong
    /// antigo (duas texturas, DoNotWait) lia sempre o quadro ANTERIOR: depois
    /// de uma mudança única (um clique, uma tecla) seguida de tela parada, o
    /// Chromebook ficava com a imagem de antes do clique até a próxima mudança.
    /// </summary>
    private unsafe void ReadStagingIntoFrame(bool partial)
    {
        if (partial)
        {
            // Só parte do quadro é reescrita: o cursor desenhado antes sai
            // (pixels de baixo restaurados) e volta depois por cima.
            _cursor.Erase(_frame!, _frameStride);
        }

        long mapStart = Stopwatch.GetTimestamp();
        var mapped = _d3dContext!.Map(_stagingTexture!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        _statsGpuWaitMs += Stopwatch.GetElapsedTime(mapStart).TotalMilliseconds;
        try
        {
            int outW = _targetWidth;
            int outH = _targetHeight;
            int stride = _frameStride;
            int rowPitch = (int)mapped.RowPitch;
            byte* pSrc = (byte*)mapped.DataPointer;

            fixed (byte* pDst = _frame)
            {
                if (partial)
                {
                    ReadChangedRegions(pSrc, rowPitch, pDst, stride, outW, outH);
                }
                else
                {
                    CopyWholeFrame(pSrc, rowPitch, pDst, stride, outW, outH);
                }
            }
        }
        finally
        {
            _d3dContext.Unmap(_stagingTexture!, 0);
        }

        if (!partial)
        {
            // A imagem inteira cobriu o cursor desenhado antes.
            _cursor.Forget();
        }
    }

    /// <summary>Leva a imagem inteira do staging ao quadro, reescalando se preciso.</summary>
    private unsafe void CopyWholeFrame(byte* pSrc, int rowPitch, byte* pDst, int stride, int outW, int outH)
    {
        if (outW == _sourceWidth && outH == _sourceHeight)
        {
            if (rowPitch == stride)
            {
                long bytes = (long)stride * outH;
                Buffer.MemoryCopy(pSrc, pDst, bytes, bytes);
                return;
            }

            for (int y = 0; y < outH; y++)
            {
                Buffer.MemoryCopy(pSrc + ((long)y * rowPitch), pDst + ((long)y * stride), stride, stride);
            }

            return;
        }

        // Nearest-neighbor (ex.: 1920x1080 -> 1360x768). FrameSampling.SourceIndex
        // repete esta conta para a checagem de DXGI parado.
        EnsureColumnMap(outW);
        long stepY = ((long)_sourceHeight << 16) / outH;
        int previousSrcY = -1;
        for (int y = 0; y < outH; y++)
        {
            int srcY = SourceRow(y, stepY);
            uint* dstRow = (uint*)(pDst + ((long)y * stride));
            if (srcY == previousSrcY)
            {
                // Ampliação: mesma linha de origem, copia a linha pronta.
                Buffer.MemoryCopy(dstRow - (stride / 4), dstRow, stride, stride);
                continue;
            }

            ScaleRow((uint*)(pSrc + ((long)srcY * rowPitch)), dstRow, outW);
            previousSrcY = srcY;
        }
    }

    /// <summary>
    /// Teste da leitura sem GPU: leva uma imagem BGRA (o "staging") ao
    /// <paramref name="frame"/>, inteira (<paramref name="changed"/> nulo) ou
    /// só as regiões dadas, pelos mesmos caminhos da captura.
    /// </summary>
    internal unsafe void ReadForTest(
        byte[] staging, int rowPitch, int sourceWidth, int sourceHeight,
        byte[] frame, int targetWidth, int targetHeight, Vortice.RawRect[]? changed)
    {
        if (_sourceWidth != sourceWidth || _sourceHeight != sourceHeight)
        {
            _columnMapWidth = 0;
        }

        _sourceWidth = sourceWidth;
        _sourceHeight = sourceHeight;
        _changedCount = 0;
        if (changed is not null)
        {
            _changedRects = (Vortice.RawRect[])changed.Clone();
            _changedCount = changed.Length;
        }

        fixed (byte* pSrc = staging)
        fixed (byte* pDst = frame)
        {
            if (changed is null)
            {
                CopyWholeFrame(pSrc, rowPitch, pDst, targetWidth * 4, targetWidth, targetHeight);
            }
            else
            {
                ReadChangedRegions(pSrc, rowPitch, pDst, targetWidth * 4, targetWidth, targetHeight);
            }
        }
    }

    /// <summary>
    /// Junta as regiões alteradas deste quadro (dirty rects e destinos dos
    /// move rects, recortados ao monitor) e diz se dá para ler só elas. A
    /// imagem duplicada já é a final: o destino de um move rect tem o conteúdo
    /// movido, e o que mudou na origem vem nos dirty rects.
    /// </summary>
    private bool CanReadPartially(in OutduplFrameInfo info, long acquiredAt)
    {
        _changedCount = 0;
        if (!_stagingComplete || !_frameFromStaging || info.TotalMetadataBufferSize == 0 ||
            Stopwatch.GetElapsedTime(_lastFullReadbackTimestamp, acquiredAt).TotalMilliseconds >= FullReadbackIntervalMs)
        {
            return false;
        }

        int capacity = (int)(info.TotalMetadataBufferSize / DirtyRectBytes) + 1;
        if (_dirtyRects.Length < capacity)
        {
            _dirtyRects = new Vortice.RawRect[capacity];
        }

        if (_moveRects.Length < capacity)
        {
            _moveRects = new OutduplMoveRect[capacity];
        }

        if (_duplication!.GetFrameMoveRects((uint)(_moveRects.Length * MoveRectBytes), _moveRects, out uint moveBytes).Failure ||
            _duplication.GetFrameDirtyRects((uint)(_dirtyRects.Length * DirtyRectBytes), _dirtyRects, out uint dirtyBytes).Failure)
        {
            return false;
        }

        int moves = (int)(moveBytes / MoveRectBytes);
        int total = moves + (int)(dirtyBytes / DirtyRectBytes);
        if (_changedRects.Length < total)
        {
            _changedRects = new Vortice.RawRect[total];
        }

        long area = 0;
        for (int i = 0; i < total; i++)
        {
            var r = i < moves ? _moveRects[i].DestinationRect : _dirtyRects[i - moves];
            int left = Math.Max(r.Left, 0);
            int top = Math.Max(r.Top, 0);
            int right = Math.Min(r.Right, _sourceWidth);
            int bottom = Math.Min(r.Bottom, _sourceHeight);
            if (left < right && top < bottom)
            {
                _changedRects[_changedCount++] = new Vortice.RawRect(left, top, right, bottom);
                area += (long)(right - left) * (bottom - top);
            }
        }

        return area <= MaxPartialAreaFraction * _sourceWidth * _sourceHeight;
    }

    /// <summary>
    /// Leva ao quadro só o que mudou: sem escala, os retângulos; com escala,
    /// as linhas do quadro que amostram uma linha alterada (o staging tem a
    /// linha inteira atual).
    /// </summary>
    private unsafe void ReadChangedRegions(byte* pSrc, int rowPitch, byte* pDst, int stride, int outW, int outH)
    {
        if (outW == _sourceWidth && outH == _sourceHeight)
        {
            for (int i = 0; i < _changedCount; i++)
            {
                var r = _changedRects[i];
                long bytes = (r.Right - r.Left) * 4L;
                for (int y = r.Top; y < r.Bottom; y++)
                {
                    Buffer.MemoryCopy(
                        pSrc + ((long)y * rowPitch) + (r.Left * 4L),
                        pDst + ((long)y * stride) + (r.Left * 4L),
                        bytes,
                        bytes);
                }
            }

            return;
        }

        if (_sourceRowChanged is null || _sourceRowChanged.Length != _sourceHeight)
        {
            _sourceRowChanged = new bool[_sourceHeight];
        }
        else
        {
            Array.Clear(_sourceRowChanged);
        }

        for (int i = 0; i < _changedCount; i++)
        {
            var r = _changedRects[i];
            Array.Fill(_sourceRowChanged, true, r.Top, r.Bottom - r.Top);
        }

        EnsureColumnMap(outW);
        long stepY = ((long)_sourceHeight << 16) / outH;
        for (int y = 0; y < outH; y++)
        {
            int srcY = SourceRow(y, stepY);
            if (_sourceRowChanged[srcY])
            {
                ScaleRow((uint*)(pSrc + ((long)srcY * rowPitch)), (uint*)(pDst + ((long)y * stride)), outW);
            }
        }
    }

    /// <summary>Linha de origem da linha <paramref name="y"/> do quadro (nearest-neighbor).</summary>
    private int SourceRow(int y, long stepY)
    {
        int srcY = (int)((y * stepY) >> 16);
        return srcY >= _sourceHeight ? _sourceHeight - 1 : srcY;
    }

    /// <summary>
    /// A cópia do quadro disputa a GPU com o que roda no PC (jogo, vídeo,
    /// navegador). Prioridade alta de agendamento na GPU, como o Sunshine faz:
    /// a cópia é curta e não tira tempo perceptível dos outros. Se o Windows
    /// recusar, a captura segue igual.
    /// </summary>
    private static void RaiseGpuPriority(ID3D11Device device)
    {
        try
        {
            using var dxgiDevice = device.QueryInterface<IDXGIDevice>();
            var result = dxgiDevice.SetGPUThreadPriority(7);
            if (result.Failure)
            {
                Console.Error.WriteLine($"[capture] prioridade da GPU para a cópia recusada ({result.Code:X8})");
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[capture] prioridade da GPU para a cópia recusada: {ex.Message}");
        }

        if (Interlocked.Exchange(ref s_processGpuPriorityRaised, 1) != 0)
        {
            return;
        }

        try
        {
            using var self = Process.GetCurrentProcess();
            int status = D3DKMTSetProcessSchedulingPriorityClass(self.Handle, D3DKMT_SCHEDULINGPRIORITYCLASS_HIGH);
            Console.Error.WriteLine(status == 0
                ? "[capture] prioridade alta de agendamento na GPU"
                : $"[capture] prioridade de agendamento na GPU recusada (0x{status:X8})");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[capture] prioridade de agendamento na GPU recusada: {ex.Message}");
        }
    }

    private void EnsureColumnMap(int outW)
    {
        if (_columnMap is not null && _columnMapWidth == outW && _columnMap.Length == outW &&
            _downscaleLineBuffer is not null && _downscaleLineBuffer.Length == _sourceWidth)
        {
            return;
        }

        var map = new int[outW];
        long stepX = ((long)_sourceWidth << 16) / outW;
        for (int x = 0; x < outW; x++)
        {
            int srcX = (int)((x * stepX) >> 16);
            map[x] = srcX >= _sourceWidth ? _sourceWidth - 1 : srcX;
        }

        var runs = new List<(int Dst, int Src, int Len)>();
        int runStart = 0;
        for (int x = 1; x <= outW; x++)
        {
            if (x == outW || map[x] != map[x - 1] + 1)
            {
                runs.Add((runStart, map[runStart], x - runStart));
                runStart = x;
            }
        }

        _columnMap = map;
        _columnMapWidth = outW;
        // Trechos longos (escala perto de 1, ex. 1366 -> 1360: 7 trechos por
        // linha) viram cópias de memória; o resto usa a tabela de colunas.
        _columnRuns = runs.Count <= outW / 8 ? runs.ToArray() : null;
        _downscaleLineBuffer = new uint[_sourceWidth];
    }

    private unsafe void ScaleRow(uint* srcRow, uint* dstRow, int outW)
    {
        if (_columnRuns is { } runs)
        {
            foreach (var (dst, src, len) in runs)
            {
                Buffer.MemoryCopy(srcRow + src, dstRow + dst, len * 4L, len * 4L);
            }

            return;
        }

        // A memória mapeada é lida em sequência (linha para o buffer) e a
        // coleta salteada acontece no cache.
        fixed (uint* line = _downscaleLineBuffer)
        fixed (int* map = _columnMap)
        {
            Buffer.MemoryCopy(srcRow, line, _sourceWidth * 4L, _sourceWidth * 4L);
            int x = 0;
            if (Avx2.IsSupported)
            {
                for (; x <= outW - 8; x += 8)
                {
                    var idx = Avx.LoadVector256(map + x);
                    Avx.Store(dstRow + x, Avx2.GatherVector256(line, idx, 4));
                }
            }

            for (; x < outW; x++)
            {
                dstRow[x] = line[map[x]];
            }
        }
    }

    /// <summary>Redesenha o cursor (ou refaz a captura se o vigia acusar travamento).</summary>
    private RawFrame? CursorUpdateOrRecover(long startTimestamp, CancellationToken ct)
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

        return CursorUpdate(startTimestamp);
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
    private string? DetectStall()
    {
        if (_selectedDisplay is null || !_hasImage || _frame is null ||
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
        //    com a tela real, sem o cursor desenhado.
        if (!_activity.TryBeginStaticCheck(now, MsToTicks(StaticCheckMs)))
        {
            return null;
        }

        double idleMs = Stopwatch.GetElapsedTime(_activity.LastImage, now).TotalMilliseconds;
        var drawn = _cursor.Drawn;
        _cursor.Erase(_frame, _frameStride);
        double mismatch = _probe.CompareWithScreen(
            _selectedDisplay, _sourceWidth, _sourceHeight,
            _frame, _frameBytes, _targetWidth, _targetHeight, _frameStride);
        _cursor.Apply(_frame, _targetWidth, _targetHeight, _frameStride, drawn);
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

    private RawFrame? SwitchToGdi(CancellationToken ct)
    {
        CleanupDxgi();
        _useDxgi = false;
        if (_isVirtualDisplay && !_dxgiEverDelivered)
        {
            // Monitor virtual em que a duplicação nunca entregou imagem: o
            // driver não serve para o DXGI; fica no GDI até o fim da sessão.
            _dxgiEligible = false;
            Console.Error.WriteLine($"[capture] DXGI não entrega quadros do monitor virtual {_selectedDisplay!.Name}; usando GDI nesta sessão");
        }
        else
        {
            _nextDxgiRetryTimestamp = Stopwatch.GetTimestamp() + MsToTicks(_dxgiRetryMs);
            Console.Error.WriteLine($"[capture] usando captura GDI em {_selectedDisplay!.Name}; o DXGI volta a ser tentado em {_dxgiRetryMs / 1000} s");
        }

        try
        {
            if (!_fallbackCapture.IsRunning)
            {
                _fallbackCapture.StartAsync(_selectedDisplay.Index, _targetWidth, _targetHeight, ct).GetAwaiter().GetResult();
            }

            _fallbackCapture.ResetChangeTracking();
            _lastDeliveryFromDxgi = false;
            return _fallbackCapture.CaptureFrameAsync(ct).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[capture] GDI também falhou em {_selectedDisplay.Name}: {ex.Message}");
            return _hasImage ? CursorUpdate(Stopwatch.GetTimestamp()) : null;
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
        // A imagem do quadro é de antes do GDI: só vale a que o DXGI entregar agora.
        _hasImage = false;
        _cursor.Forget();
        return true;
    }

    /// <summary>
    /// Duplicação nova ainda sem imagem: foto do GDI (sem cursor) no quadro,
    /// para o encoder não ficar sem nada nem com imagem velha.
    /// </summary>
    private RawFrame? SeedFromGdi(long startTimestamp, CancellationToken ct)
    {
        try
        {
            if (!_fallbackCapture.IsRunning)
            {
                _fallbackCapture.StartAsync(_selectedDisplay!.Index, _targetWidth, _targetHeight, ct).GetAwaiter().GetResult();
            }

            if (_fallbackCapture.TryCaptureClean(_frame!, out long capturedAt))
            {
                _frameFromStaging = false;
                _hasImage = true;
                _cursor.Forget();
                _cursor.Apply(_frame!, _targetWidth, _targetHeight, _frameStride,
                    _cursor.Locate(_selectedDisplay!, _targetWidth, _targetHeight));
                return SharedFrame(startTimestamp, capturedAt);
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[capture] GDI não conseguiu cobrir o início do DXGI em {_selectedDisplay?.Name}: {ex.Message}");
        }

        return _hasImage ? CursorUpdate(startTimestamp) : null;
    }

    private void LogStatsIfDue(long now)
    {
        if (_statsTimestamp != 0 && Stopwatch.GetElapsedTime(_statsTimestamp, now).TotalSeconds < StatsIntervalSeconds)
        {
            return;
        }

        if (_statsTimestamp != 0 && _selectedDisplay is not null)
        {
            int idle = Math.Max(0, _statsCalls - _statsNewFrames - _statsPointerOnly);
            string recoveries = _statsRecoveries > 0 ? $", {_statsRecoveries} travamento(s) recuperado(s)" : string.Empty;
            string reads = _statsNewFrames > 0
                ? $"; leitura média {_statsReadMs / _statsNewFrames:F1} ms (espera da GPU {_statsGpuWaitMs / _statsNewFrames:F1} ms), {_statsPartialReads} só das regiões alteradas"
                : string.Empty;
            Console.Error.WriteLine($"[capture] {_selectedDisplay.Name} DXGI: {_statsNewFrames} quadros novos, {_statsPointerOnly} só do cursor, {idle} esperas sem mudança em {StatsIntervalSeconds} s{recoveries}{reads}");
        }

        _statsTimestamp = now;
        _statsNewFrames = 0;
        _statsPointerOnly = 0;
        _statsCalls = 0;
        _statsRecoveries = 0;
        _statsPartialReads = 0;
        _statsReadMs = 0;
        _statsGpuWaitMs = 0;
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
        // O array fica com quem ainda o estiver lendo; a próxima sessão cria outro.
        _frame = null;
        _frameBytes = 0;
        _hasImage = false;
        _lastDeliveryFromDxgi = false;
        _columnMap = null;
        _columnRuns = null;
        _columnMapWidth = 0;
        _downscaleLineBuffer = null;
        _staleReinits = 0;
        _statsTimestamp = 0;
        _lastStallRecoveryTimestamp = 0;
        _dxgiEligible = false;
        _dxgiEverDelivered = false;

        CleanupDxgi();
        _cursor.Dispose();
        _probe.Release();
    }

    private void CleanupDxgi()
    {
        _stagingTexture?.Dispose();
        _stagingTexture = null;
        _stagingComplete = false;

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
