using System.Diagnostics;
using SecondMonitor.Agent.Capture;
using SecondMonitor.Agent.Configuration;
using SecondMonitor.Agent.Session;
using SecondMonitor.Agent.Streaming;

namespace SecondMonitor.Agent.Input;

public sealed class InputCommandChannel : IInputCommandChannel, IDisposable
{
    private static readonly TimeSpan DisplayCacheTtl = TimeSpan.FromSeconds(30);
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

        DisplayInfo? targetDisplay = ResolveSelectedDisplay(nowUtc);
        if (targetDisplay is null)
        {
            return false;
        }

        // O cliente normaliza sobre o quadro que RECEBEU, que é a tela capturada
        // mais a sobra à direita até múltiplo de 16 (1366 de tela em 1376). A
        // sobra fica fora da tela do cliente; aqui normX volta a ser relativo
        // à tela. Sem esta escala o clique caía à esquerda do que se via.
        double scaledX = normX.Value;
        double scaledY = normY.Value;
        SessionContext? session = _sessionManager.ActiveSession;
        if (session is not null)
        {
            scaledX = Math.Min(1.0, scaledX * VideoFrameGeometry.EncodedPerContentX(session.Width));
            scaledY = Math.Min(1.0, scaledY * VideoFrameGeometry.EncodedPerContentY(session.Height));
        }

        VirtualDesktopBounds virtualDesktop = _inputSender.GetVirtualDesktopBounds();
        if (!DisplayCoordinateMapper.TryMapToVirtualDesktop(
                scaledX,
                scaledY,
                targetDisplay,
                virtualDesktop,
                out MappedMousePosition mapped))
        {
            return false;
        }

        _inputSender.SendMouseMove(mapped.PixelX, mapped.PixelY, mapped.AbsoluteVirtualX, mapped.AbsoluteVirtualY);
        return true;
    }

    private DisplayInfo? ResolveSelectedDisplay(DateTimeOffset nowUtc)
    {
        IReadOnlyList<DisplayInfo> displays;
        lock (_displayCacheSync)
        {
            if (_cachedDisplays is null ||
                _displaysCachedAtUtc == DateTimeOffset.MinValue ||
                (nowUtc - _displaysCachedAtUtc) > DisplayCacheTtl)
            {
                _cachedDisplays = _screenCaptureSource.GetAvailableDisplays();
                _displaysCachedAtUtc = nowUtc;
            }

            displays = _cachedDisplays;
        }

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

        int desiredIndex = _sessionManager.ActiveSession?.DisplayIndex ?? 0;
        foreach (DisplayInfo display in displays)
        {
            if (display.Index == desiredIndex)
            {
                return display;
            }
        }

        return displays[0];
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
