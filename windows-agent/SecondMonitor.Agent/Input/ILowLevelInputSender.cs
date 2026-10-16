namespace SecondMonitor.Agent.Input;

public enum MouseButton
{
    Left = 0,
    Right = 1,
    Middle = 2,
}

public interface ILowLevelInputSender
{
    VirtualDesktopBounds GetVirtualDesktopBounds();
    void SendMouseMove(int absoluteVirtualX, int absoluteVirtualY);
    void SendMouseMove(int pixelX, int pixelY, int absoluteVirtualX, int absoluteVirtualY) =>
        SendMouseMove(absoluteVirtualX, absoluteVirtualY);
    void SendMouseButton(MouseButton button, bool isDown);
    void SendMouseWheel(int deltaX, int deltaY);
    void SendKey(ushort virtualKey, bool isExtended, bool isDown);
}
