using System.Runtime.InteropServices;

namespace SecondMonitor.Agent.Input;

public sealed class Win32LowLevelInputSender : ILowLevelInputSender
{
    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;
    private const int SmCxScreen = 0;
    private const int SmCyScreen = 1;

    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;

    private const uint MouseEventFMove = 0x0001;
    private const uint MouseEventFLeftDown = 0x0002;
    private const uint MouseEventFLeftUp = 0x0004;
    private const uint MouseEventFRightDown = 0x0008;
    private const uint MouseEventFRightUp = 0x0010;
    private const uint MouseEventFMiddleDown = 0x0020;
    private const uint MouseEventFMiddleUp = 0x0040;
    private const uint MouseEventFWheel = 0x0800;
    private const uint MouseEventFHWheel = 0x01000;
    private const uint MouseEventFVirtualDesk = 0x4000;
    private const uint MouseEventFAbsolute = 0x8000;

    private const uint KeyEventFExtendedKey = 0x0001;
    private const uint KeyEventFKeyUp = 0x0002;

    public VirtualDesktopBounds GetVirtualDesktopBounds()
    {
        int left = GetSystemMetrics(SmXVirtualScreen);
        int top = GetSystemMetrics(SmYVirtualScreen);
        int width = GetSystemMetrics(SmCxVirtualScreen);
        int height = GetSystemMetrics(SmCyVirtualScreen);

        if (width <= 0 || height <= 0)
        {
            width = Math.Max(1, GetSystemMetrics(SmCxScreen));
            height = Math.Max(1, GetSystemMetrics(SmCyScreen));
        }

        return new VirtualDesktopBounds(left, top, width, height);
    }

    public void SendMouseMove(int pixelX, int pixelY, int absoluteVirtualX, int absoluteVirtualY)
    {
        // SendInput primeiro: o movimento entra na MESMA fila de entrada dos
        // cliques. Antes o cursor ia por SetPhysicalCursorPos, que age na hora,
        // fora dessa fila — um botão ainda enfileirado podia ser processado
        // depois do cursor já ter saltado (toque/arrasto caindo no lugar errado).
        // SetCursorPos também não conta como atividade do usuário (o PC podia
        // bloquear/apagar a tela no meio do uso remoto) e não gera hover em
        // apps XAML/WinUI. Os setters diretos ficam só como plano B, para quando
        // o SendInput é recusado (UIPI, área de trabalho segura).
        if (TrySendAbsoluteMove(absoluteVirtualX, absoluteVirtualY))
        {
            return;
        }

        if (SetPhysicalCursorPos(pixelX, pixelY))
        {
            return;
        }

        _ = SetCursorPos(pixelX, pixelY);
    }

    public void SendMouseMove(int absoluteVirtualX, int absoluteVirtualY)
    {
        _ = TrySendAbsoluteMove(absoluteVirtualX, absoluteVirtualY);
    }

    private static bool TrySendAbsoluteMove(int absoluteVirtualX, int absoluteVirtualY)
    {
        var input = new INPUT
        {
            Type = InputMouse,
            Data = new InputUnion
            {
                Mouse = new MOUSEINPUT
                {
                    Dx = Math.Clamp(absoluteVirtualX, 0, 65535),
                    Dy = Math.Clamp(absoluteVirtualY, 0, 65535),
                    MouseData = 0,
                    DwFlags = MouseEventFMove | MouseEventFAbsolute | MouseEventFVirtualDesk,
                    Time = 0,
                    DwExtraInfo = nint.Zero,
                },
            },
        };

        return DispatchInput(input);
    }

    public void SendMouseMoveRelative(int deltaX, int deltaY)
    {
        if (deltaX == 0 && deltaY == 0)
        {
            return;
        }

        // Sem MOUSEEVENTF_ABSOLUTE o Windows trata como um mouse físico: o
        // Raw Input (WM_INPUT) recebe o delta exato e jogos giram a câmera.
        // Conferido: chega como RAWMOUSE relativo (usFlags 0, lLastX/lLastY
        // iguais ao delta), com hDevice 0. Só jogos que recusam entrada
        // injetada de propósito (anti-cheat) ignoram; para esses, só um
        // driver de mouse virtual em modo kernel resolveria.
        var input = new INPUT
        {
            Type = InputMouse,
            Data = new InputUnion
            {
                Mouse = new MOUSEINPUT
                {
                    Dx = deltaX,
                    Dy = deltaY,
                    MouseData = 0,
                    DwFlags = MouseEventFMove,
                    Time = 0,
                    DwExtraInfo = nint.Zero,
                },
            },
        };

        DispatchInput(input);
    }

    public void SendMouseButton(MouseButton button, bool isDown)
    {
        uint flags = (button, isDown) switch
        {
            (MouseButton.Left, true) => MouseEventFLeftDown,
            (MouseButton.Left, false) => MouseEventFLeftUp,
            (MouseButton.Right, true) => MouseEventFRightDown,
            (MouseButton.Right, false) => MouseEventFRightUp,
            (MouseButton.Middle, true) => MouseEventFMiddleDown,
            (MouseButton.Middle, false) => MouseEventFMiddleUp,
            _ => 0u,
        };

        if (flags == 0u)
        {
            return;
        }

        var input = new INPUT
        {
            Type = InputMouse,
            Data = new InputUnion
            {
                Mouse = new MOUSEINPUT
                {
                    DwFlags = flags,
                },
            },
        };

        DispatchInput(input);
    }

    public void SendMouseWheel(int deltaX, int deltaY)
    {
        if (deltaY != 0)
        {
            var verticalInput = new INPUT
            {
                Type = InputMouse,
                Data = new InputUnion
                {
                    Mouse = new MOUSEINPUT
                    {
                        MouseData = unchecked((uint)deltaY),
                        DwFlags = MouseEventFWheel,
                    },
                },
            };
            DispatchInput(verticalInput);
        }

        if (deltaX != 0)
        {
            var horizontalInput = new INPUT
            {
                Type = InputMouse,
                Data = new InputUnion
                {
                    Mouse = new MOUSEINPUT
                    {
                        MouseData = unchecked((uint)deltaX),
                        DwFlags = MouseEventFHWheel,
                    },
                },
            };
            DispatchInput(horizontalInput);
        }
    }

    public void SendKey(ushort virtualKey, bool isExtended, bool isDown)
    {
        uint flags = 0;
        if (isExtended)
        {
            flags |= KeyEventFExtendedKey;
        }

        if (!isDown)
        {
            flags |= KeyEventFKeyUp;
        }

        ushort scanCode = (ushort)MapVirtualKeyW(virtualKey, 0);

        var input = new INPUT
        {
            Type = InputKeyboard,
            Data = new InputUnion
            {
                Keyboard = new KEYBDINPUT
                {
                    WVk = virtualKey,
                    WScan = scanCode,
                    DwFlags = flags,
                    Time = 0,
                    DwExtraInfo = nint.Zero,
                },
            },
        };

        DispatchInput(input);
    }

    private static bool DispatchInput(INPUT input)
    {
        Span<INPUT> inputs = [input];
        return SendInput(1, ref MemoryMarshal.GetReference(inputs), Marshal.SizeOf<INPUT>()) == 1;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetPhysicalCursorPos(int x, int y);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, ref INPUT pInputs, int cbSize);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint MapVirtualKeyW(uint uCode, uint uMapType);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint Type;
        public InputUnion Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)]
        public MOUSEINPUT Mouse;

        [FieldOffset(0)]
        public KEYBDINPUT Keyboard;

        [FieldOffset(0)]
        public HARDWAREINPUT Hardware;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint DwFlags;
        public uint Time;
        public nint DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort WVk;
        public ushort WScan;
        public uint DwFlags;
        public uint Time;
        public nint DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint UMsg;
        public ushort WParamL;
        public ushort WParamH;
    }
}
