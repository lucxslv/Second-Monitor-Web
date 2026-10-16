namespace SecondMonitor.Agent.Input;

public sealed class PressedInputStateTracker
{
    private readonly object _sync = new();
    private readonly Dictionary<ushort, bool> _pressedKeys = new();
    private readonly HashSet<MouseButton> _pressedMouseButtons = new();
    private DateTimeOffset _lastActivityUtc = DateTimeOffset.MinValue;

    public IReadOnlySet<ushort> PressedKeys
    {
        get
        {
            lock (_sync)
            {
                return new HashSet<ushort>(_pressedKeys.Keys);
            }
        }
    }

    public IReadOnlySet<MouseButton> PressedMouseButtons
    {
        get
        {
            lock (_sync)
            {
                return new HashSet<MouseButton>(_pressedMouseButtons);
            }
        }
    }

    public void TouchActivity(DateTimeOffset nowUtc)
    {
        lock (_sync)
        {
            if (nowUtc > _lastActivityUtc)
            {
                _lastActivityUtc = nowUtc;
            }
        }
    }

    public void RecordMouseButton(MouseButton button, bool isDown, DateTimeOffset nowUtc)
    {
        lock (_sync)
        {
            if (nowUtc > _lastActivityUtc)
            {
                _lastActivityUtc = nowUtc;
            }

            if (isDown)
            {
                _pressedMouseButtons.Add(button);
            }
            else
            {
                _pressedMouseButtons.Remove(button);
            }
        }
    }

    public void RecordKey(ushort virtualKey, bool isExtended, bool isDown, DateTimeOffset nowUtc)
    {
        lock (_sync)
        {
            if (nowUtc > _lastActivityUtc)
            {
                _lastActivityUtc = nowUtc;
            }

            if (isDown)
            {
                _pressedKeys[virtualKey] = isExtended;
            }
            else
            {
                _pressedKeys.Remove(virtualKey);
            }
        }
    }

    public int ReleaseAll(ILowLevelInputSender sender)
    {
        ArgumentNullException.ThrowIfNull(sender);

        MouseButton[] buttonsToRelease;
        KeyValuePair<ushort, bool>[] keysToRelease;

        lock (_sync)
        {
            if (_pressedMouseButtons.Count == 0 && _pressedKeys.Count == 0)
            {
                return 0;
            }

            buttonsToRelease = [.. _pressedMouseButtons];
            keysToRelease = [.. _pressedKeys];
            _pressedMouseButtons.Clear();
            _pressedKeys.Clear();
        }

        int released = 0;

        foreach (MouseButton button in buttonsToRelease)
        {
            sender.SendMouseButton(button, isDown: false);
            released++;
        }

        foreach ((ushort vk, bool isExtended) in keysToRelease)
        {
            sender.SendKey(vk, isExtended, isDown: false);
            released++;
        }

        return released;
    }

    public int ReleaseIfIdleExceeded(ILowLevelInputSender sender, DateTimeOffset nowUtc, TimeSpan maxIdle)
    {
        ArgumentNullException.ThrowIfNull(sender);

        bool shouldRelease;
        lock (_sync)
        {
            bool hasHeldInputs = _pressedMouseButtons.Count > 0 || _pressedKeys.Count > 0;
            shouldRelease = hasHeldInputs &&
                            _lastActivityUtc != DateTimeOffset.MinValue &&
                            (nowUtc - _lastActivityUtc) > maxIdle;
        }

        return shouldRelease ? ReleaseAll(sender) : 0;
    }
}
