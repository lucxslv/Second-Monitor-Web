namespace SecondMonitor.Agent.Input;

public readonly record struct MappedKeyInfo(
    ushort VirtualKey,
    bool IsExtended);

public static class KeyboardKeyMapper
{
    private const ushort VkLWin = 0x5B;
    private const ushort VkRWin = 0x5C;
    private const ushort VkLControl = 0xA2;
    private const ushort VkRControl = 0xA3;
    private const ushort VkControl = 0x11;
    private const ushort VkLMenu = 0xA4;
    private const ushort VkRMenu = 0xA5;
    private const ushort VkMenu = 0x12;
    private const ushort VkDelete = 0x2E;
    private const ushort VkL = 0x4C;

    private static readonly Dictionary<string, MappedKeyInfo> SpecialKeyMap = new(StringComparer.Ordinal)
    {
        ["Backspace"] = new(0x08, false),
        ["Tab"] = new(0x09, false),
        ["Enter"] = new(0x0D, false),
        ["NumpadEnter"] = new(0x0D, true),
        ["ShiftLeft"] = new(0xA0, false),
        ["ShiftRight"] = new(0xA1, false),
        ["ControlLeft"] = new(VkLControl, false),
        ["ControlRight"] = new(VkRControl, true),
        ["AltLeft"] = new(VkLMenu, false),
        ["AltRight"] = new(VkRMenu, true),
        ["Pause"] = new(0x13, false),
        ["CapsLock"] = new(0x14, false),
        ["Escape"] = new(0x1B, false),
        ["Space"] = new(0x20, false),
        ["PageUp"] = new(0x21, true),
        ["PageDown"] = new(0x22, true),
        ["End"] = new(0x23, true),
        ["Home"] = new(0x24, true),
        ["ArrowLeft"] = new(0x25, true),
        ["ArrowUp"] = new(0x26, true),
        ["ArrowRight"] = new(0x27, true),
        ["ArrowDown"] = new(0x28, true),
        ["PrintScreen"] = new(0x2C, true),
        ["Insert"] = new(0x2D, true),
        ["Delete"] = new(VkDelete, true),
        ["MetaLeft"] = new(VkLWin, true),
        ["MetaRight"] = new(VkRWin, true),
        ["ContextMenu"] = new(0x5D, true),
        ["NumLock"] = new(0x90, true),
        ["ScrollLock"] = new(0x91, false),
        ["Semicolon"] = new(0xBA, false),
        ["Equal"] = new(0xBB, false),
        ["Comma"] = new(0xBC, false),
        ["Minus"] = new(0xBD, false),
        ["Period"] = new(0xBE, false),
        ["Slash"] = new(0xBF, false),
        ["Backquote"] = new(0xC0, false),
        ["BracketLeft"] = new(0xDB, false),
        ["Backslash"] = new(0xDC, false),
        ["BracketRight"] = new(0xDD, false),
        ["Quote"] = new(0xDE, false),
        ["IntlBackslash"] = new(0xE2, false),
        ["IntlRo"] = new(0xC1, false),
        ["NumpadComma"] = new(0xC2, false),
        ["Numpad0"] = new(0x60, false),
        ["Numpad1"] = new(0x61, false),
        ["Numpad2"] = new(0x62, false),
        ["Numpad3"] = new(0x63, false),
        ["Numpad4"] = new(0x64, false),
        ["Numpad5"] = new(0x65, false),
        ["Numpad6"] = new(0x66, false),
        ["Numpad7"] = new(0x67, false),
        ["Numpad8"] = new(0x68, false),
        ["Numpad9"] = new(0x69, false),
        ["NumpadMultiply"] = new(0x6A, false),
        ["NumpadAdd"] = new(0x6B, false),
        ["NumpadSubtract"] = new(0x6D, false),
        ["NumpadDecimal"] = new(0x6E, false),
        ["NumpadDivide"] = new(0x6F, true),
    };

    public static bool TryMapCode(string? domCode, out MappedKeyInfo keyInfo)
    {
        keyInfo = default;
        if (string.IsNullOrWhiteSpace(domCode))
        {
            return false;
        }

        string trimmed = domCode.Trim();

        if (trimmed.Length == 4 && trimmed.StartsWith("Key", StringComparison.Ordinal))
        {
            char letter = trimmed[3];
            if (letter is >= 'A' and <= 'Z')
            {
                keyInfo = new MappedKeyInfo((ushort)letter, false);
                return true;
            }
        }

        if (trimmed.Length == 6 && trimmed.StartsWith("Digit", StringComparison.Ordinal))
        {
            char digit = trimmed[5];
            if (digit is >= '0' and <= '9')
            {
                keyInfo = new MappedKeyInfo((ushort)digit, false);
                return true;
            }
        }

        if (trimmed.StartsWith('F') && trimmed.Length is 2 or 3 &&
            int.TryParse(trimmed.AsSpan(1), out int fnNumber) &&
            fnNumber is >= 1 and <= 24)
        {
            keyInfo = new MappedKeyInfo((ushort)(0x70 + fnNumber - 1), false);
            return true;
        }

        return SpecialKeyMap.TryGetValue(trimmed, out keyInfo);
    }

    public static bool IsBlockedShortcut(ushort virtualKey, IReadOnlySet<ushort> currentlyPressedKeys)
    {
        ArgumentNullException.ThrowIfNull(currentlyPressedKeys);

        // Block Win + L (workstation lock)
        bool winPressed = currentlyPressedKeys.Contains(VkLWin) || currentlyPressedKeys.Contains(VkRWin);
        if (winPressed && virtualKey == VkL)
        {
            return true;
        }

        // Block Ctrl + Alt + Delete
        bool ctrlPressed = currentlyPressedKeys.Contains(VkLControl) ||
                           currentlyPressedKeys.Contains(VkRControl) ||
                           currentlyPressedKeys.Contains(VkControl);
        bool altPressed = currentlyPressedKeys.Contains(VkLMenu) ||
                          currentlyPressedKeys.Contains(VkRMenu) ||
                          currentlyPressedKeys.Contains(VkMenu);
        if (ctrlPressed && altPressed && virtualKey == VkDelete)
        {
            return true;
        }

        return false;
    }
}
