using System.Diagnostics;
using SecondMonitor.Agent.Capture;
using SecondMonitor.Agent.Configuration;
using SecondMonitor.Agent.Session;
using SecondMonitor.Agent.Streaming;

namespace SecondMonitor.Agent.Input;

public sealed class InputCommandChannel : IInputCommandChannel, IDisposable
{
    // Rede de segurança: a mudança de arranjo já é percebida pela área de
    // trabalho (ver ResolveSelectedDisplay). Eram 30 s de cliques no lugar errado.
    private static readonly TimeSpan DisplayCacheTtl = TimeSpan.FromSeconds(1);
    // Um mouse de 8000 DPI em 10 ms de giro rápido não passa disso; acima é lixo.
    private const int MaxRelativeDelta = 4000;

    private readonly AgentOptions _options;
    private readonly SessionManager _sessionManager;
    private readonly IScreenCaptureSource _screenCaptureSource;
    private readonly ILowLevelInputSender _inputSender;
    private readonly PressedInputStateTracker _stateTracker;
    private readonly object _rateLimitSync = new();
    private readonly object _displayCacheSync = new();
    private readonly Queue<DateTimeOffset> _commandWindow = new();

    private IReadOnlyList<DisplayInfo>? _cachedDisplays;
    private DateTimeOffset _displaysCachedAtUtc = DateTimeOffset.MinValue;
    private VirtualDesktopBounds _cachedVirtualDesktop;
    // Monitor desta sessão pelo nome: os índices são refeitos quando um monitor
    // entra ou sai, e o mesmo índice passaria a apontar para outro.
    private string? _targetDeviceName;
    private int _targetDeviceIndex = -1;
    private volatile bool _isEnabled = true;
    private bool _disposed;

    public InputCommandChannel(
        AgentOptions options,
        SessionManager sessionManager,
        IScreenCaptureSource screenCaptureSource,
        ILowLevelInputSender inputSender,
        PressedInputStateTracker stateTracker)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _sessionManager = sessionManager ?? throw new ArgumentNullException(nameof(sessionManager));
        _screenCaptureSource = screenCaptureSource ?? throw new ArgumentNullException(nameof(screenCaptureSource));
        _inputSender = inputSender ?? throw new ArgumentNullException(nameof(inputSender));
        _stateTracker = stateTracker ?? throw new ArgumentNullException(nameof(stateTracker));

        _sessionManager.OnStateChanged += HandleSessionStateChanged;
    }

    public bool IsEnabled => _isEnabled;

    public void SetEnabled(bool enabled)
    {
        _isEnabled = enabled;
        if (!enabled)
        {
            ReleaseAllPressedInputs();
        }
    }

    public int ReleaseAllPressedInputs()
    {
        return _stateTracker.ReleaseAll(_inputSender);
    }

    public int EvaluateIdleWatchdog(DateTimeOffset nowUtc)
    {
        int idleSeconds = Math.Max(1, _options.InputIdleReleaseSeconds);
        return _stateTracker.ReleaseIfIdleExceeded(_inputSender, nowUtc, TimeSpan.FromSeconds(idleSeconds));
    }

    public InputCommandResult ProcessCommand(InputCommandDto command, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(command);
        long startStamp = Stopwatch.GetTimestamp();

        if ((_sessionManager.CurrentState != SessionState.Connected && _sessionManager.CurrentState != SessionState.Recovering) ||
            !_sessionManager.ValidateToken(command.SessionToken, nowUtc))
        {
            return Complete(false, "UNAUTHORIZED", startStamp, command.ClientTimestampMs);
        }

        string action = command.Action?.Trim().ToLowerInvariant() ?? string.Empty;

        if (action == "release_all")
        {
            _stateTracker.ReleaseAll(_inputSender);
            return Complete(true, "OK", startStamp, command.ClientTimestampMs);
        }

        if (!_isEnabled)
        {
            return Complete(false, "INPUT_DISABLED", startStamp, command.ClientTimestampMs);
        }

        bool isReleaseAction = action is "mouse_up" or "key_up";
        if (!isReleaseAction && !TryAcquireRateLimitSlot(nowUtc))
        {
            return Complete(false, "RATE_LIMITED", startStamp, command.ClientTimestampMs);
        }

        switch (action)
        {
            case "mouse_move":
            {
                if (!TryMoveCursorIfProvided(command.NormX, command.NormY, requireCoordinates: true, nowUtc))
                {
                    return Complete(false, "INVALID_COORDINATES", startStamp, command.ClientTimestampMs);
                }

                _stateTracker.TouchActivity(nowUtc);
                return Complete(true, "OK", startStamp, command.ClientTimestampMs);
            }

            case "mouse_move_relative":
            {
                // Cursor travado no navegador (Pointer Lock, modo jogo): vem o
                // deslocamento do mouse, não uma posição no vídeo.
                int dx = Math.Clamp(command.DeltaX ?? 0, -MaxRelativeDelta, MaxRelativeDelta);
                int dy = Math.Clamp(command.DeltaY ?? 0, -MaxRelativeDelta, MaxRelativeDelta);
                _inputSender.SendMouseMoveRelative(dx, dy);
                _stateTracker.TouchActivity(nowUtc);
                return Complete(true, "OK", startStamp, command.ClientTimestampMs);
            }

            case "mouse_down":
            case "mouse_up":
            {
                if (!TryParseMouseButton(command.Button, out MouseButton button))
                {
                    return Complete(false, "INVALID_BUTTON", startStamp, command.ClientTimestampMs);
                }

                bool isDown = action == "mouse_down";
                if (command.NormX.HasValue && command.NormY.HasValue)
                {
                    bool moved = TryMoveCursorIfProvided(command.NormX, command.NormY, requireCoordinates: true, nowUtc);
                    if (!moved && isDown)
                    {
                        return Complete(false, "INVALID_COORDINATES", startStamp, command.ClientTimestampMs);
                    }
                }

                _inputSender.SendMouseButton(button, isDown);
                _stateTracker.RecordMouseButton(button, isDown, nowUtc);
                return Complete(true, "OK", startStamp, command.ClientTimestampMs);
            }

            case "mouse_wheel":
            {
                int dx = Math.Clamp(command.DeltaX ?? 0, -2400, 2400);
                int dy = Math.Clamp(command.DeltaY ?? 0, -2400, 2400);
                if (dx != 0 || dy != 0)
                {
                    _inputSender.SendMouseWheel(dx, dy);
                }

                _stateTracker.TouchActivity(nowUtc);
                return Complete(true, "OK", startStamp, command.ClientTimestampMs);
            }

            case "key_down":
            case "key_up":
            {
                if (!KeyboardKeyMapper.TryMapCode(command.Code, out MappedKeyInfo keyInfo))
                {
                    return Complete(false, "UNSUPPORTED_KEY", startStamp, command.ClientTimestampMs);
                }

                bool isDown = action == "key_down";
                if (isDown && KeyboardKeyMapper.IsBlockedShortcut(keyInfo.VirtualKey, _stateTracker.PressedKeys))
                {
                    return Complete(false, "BLOCKED_SHORTCUT", startStamp, command.ClientTimestampMs);
                }

                _inputSender.SendKey(keyInfo.VirtualKey, keyInfo.IsExtended, isDown);
                _stateTracker.RecordKey(keyInfo.VirtualKey, keyInfo.IsExtended, isDown, nowUtc);
                return Complete(true, "OK", startStamp, command.ClientTimestampMs);
            }

            default:
                return Complete(false, "UNKNOWN_ACTION", startStamp, command.ClientTimestampMs);
        }
    }

    private bool TryAcquireRateLimitSlot(DateTimeOffset nowUtc)
    {
        int maxPerSecond = Math.Max(1, _options.MaxInputCommandsPerSecond);
        DateTimeOffset windowStart = nowUtc.AddSeconds(-1);

        lock (_rateLimitSync)
        {
            while (_commandWindow.Count > 0 && _commandWindow.Peek() <= windowStart)
            {
                _commandWindow.Dequeue();
            }

            if (_commandWindow.Count >= maxPerSecond)
            {
                return false;
            }

            _commandWindow.Enqueue(nowUtc);
            return true;
        }
    }

    private bool TryMoveCursorIfProvided(double? normX, double? normY, bool requireCoordinates, DateTimeOffset nowUtc)
    {
        if (!normX.HasValue || !normY.HasValue)
        {
            return !requireCoordinates;
        }

        // Lido a cada movimento (GetSystemMetrics, sem custo): trocar o monitor
        // principal ou mover um monitor muda a origem ou o tamanho.
        VirtualDesktopBounds virtualDesktop = _inputSender.GetVirtualDesktopBounds();
        DisplayInfo? targetDisplay = ResolveSelectedDisplay(nowUtc, virtualDesktop);
        if (targetDisplay is null)
        {
            return false;
        }

        // O cliente normaliza sobre o vídeo que recebeu, e o vídeo é a tela
        // inteira (a captura reduz a tela para o tamanho codificado em vez de
        // cortar a sobra; ver VideoFrameGeometry): 0..1 cobre a tela de ponta a ponta.
        if (!DisplayCoordinateMapper.TryMapToVirtualDesktop(
                normX.Value,
                normY.Value,
                targetDisplay,
                virtualDesktop,
                out MappedMousePosition mapped))
        {
            return false;
        }

        _inputSender.SendMouseMove(mapped.PixelX, mapped.PixelY, mapped.AbsoluteVirtualX, mapped.AbsoluteVirtualY);
        return true;
    }

    private DisplayInfo? ResolveSelectedDisplay(DateTimeOffset nowUtc, VirtualDesktopBounds virtualDesktop)
    {
        int desiredIndex = _sessionManager.ActiveSession?.DisplayIndex ?? 0;
        lock (_displayCacheSync)
        {
            if (_cachedDisplays is null ||
                _cachedVirtualDesktop != virtualDesktop ||
                (nowUtc - _displaysCachedAtUtc) > DisplayCacheTtl)
            {
                _cachedDisplays = _screenCaptureSource.GetAvailableDisplays();
                _displaysCachedAtUtc = nowUtc;
                _cachedVirtualDesktop = virtualDesktop;
            }

            IReadOnlyList<DisplayInfo> displays = _cachedDisplays;
            if (displays.Count == 0)
            {
                return new DisplayInfo(
                    0,
                    @"\\.\DISPLAY1",
                    Math.Max(1, _options.DefaultWidth),
                    Math.Max(1, _options.DefaultHeight),
                    0,
                    0,
                    true);
            }

            if (_targetDeviceName is null || _targetDeviceIndex != desiredIndex)
            {
                RememberTargetLocked(displays, desiredIndex);
            }

            // O mesmo monitor que a captura está mostrando.
            return DisplaySelection.Follow(displays, _targetDeviceName);
        }
    }

    private void RememberTargetLocked(IReadOnlyList<DisplayInfo> displays, int displayIndex)
    {
        _targetDeviceName = DisplaySelection.Choose(
            displays,
            displayIndex,
            SecondMonitor.Agent.VirtualDisplay.Win32DisplayTopologyConfigurator.IsVirtualDisplayDevice).Name;
        _targetDeviceIndex = displayIndex;
    }

    private static bool TryParseMouseButton(string? buttonName, out MouseButton button)
    {
        switch (buttonName?.Trim().ToLowerInvariant())
        {
            case "left":
                button = MouseButton.Left;
                return true;
            case "right":
                button = MouseButton.Right;
                return true;
            case "middle":
                button = MouseButton.Middle;
                return true;
            default:
                button = default;
                return false;
        }
    }

    private void HandleSessionStateChanged(SessionState nextState, string reason)
    {
        lock (_displayCacheSync)
        {
            _cachedDisplays = null;
            _displaysCachedAtUtc = DateTimeOffset.MinValue;
            if (nextState is not (SessionState.Connected or SessionState.Recovering))
            {
                _targetDeviceName = null; // outra sessão pode ser de outro monitor
            }

            if (nextState == SessionState.Negotiating && _sessionManager.ActiveSession is { } session)
            {
                // Agora, junto com a captura: até o primeiro movimento do mouse um
                // monitor pode sair e o índice passar a ser de outro.
                RememberTargetLocked(_screenCaptureSource.GetAvailableDisplays(), session.DisplayIndex);
            }
        }

        if (nextState != SessionState.Connected)
        {
            ReleaseAllPressedInputs();
        }
    }

    private static InputCommandResult Complete(
        bool accepted,
        string statusCode,
        long startStamp,
        long? echoClientTimestampMs)
    {
        double elapsedMs = Stopwatch.GetElapsedTime(startStamp).TotalMilliseconds;
        return new InputCommandResult(accepted, statusCode, Math.Round(elapsedMs, 3), echoClientTimestampMs);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _sessionManager.OnStateChanged -= HandleSessionStateChanged;
        ReleaseAllPressedInputs();
    }
}
