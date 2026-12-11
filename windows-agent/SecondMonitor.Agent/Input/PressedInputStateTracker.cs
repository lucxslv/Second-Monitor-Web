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

        // Soltura forçada (foco perdido no cliente, sessão caiu, controle
        // desligado) nunca é a pessoa apertando Alt/Windows de propósito. Sem
        // nada entre o "down" e o "up", o Windows trata como toque isolado:
        // Alt ativa o menu da janela e Windows abre o Iniciar — era o que o
        // Alt+Tab do Chromebook deixava para trás no PC. Uma tecla sem função
        // no meio desfaz isso (a mesma "menu mask key" do AutoHotkey).
        if (keysToRelease.Any(k => IsMenuActivatingModifier(k.Key)))
        {
            sender.SendKey(VkMenuMask, isExtended: false, isDown: true);
            sender.SendKey(VkMenuMask, isExtended: false, isDown: false);
        }

        foreach ((ushort vk, bool isExtended) in keysToRelease)
        {
            sender.SendKey(vk, isExtended, isDown: false);
            released++;
        }

        return released;
    }

    /// <summary>VK 0xE8: não atribuído no Windows; nenhum app reage a ele.</summary>
    public const ushort VkMenuMask = 0xE8;

    private static bool IsMenuActivatingModifier(ushort vk) =>
        vk is 0x12 /* VK_MENU */ or 0xA4 /* VK_LMENU */ or 0xA5 /* VK_RMENU */
            or 0x5B /* VK_LWIN */ or 0x5C /* VK_RWIN */;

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
