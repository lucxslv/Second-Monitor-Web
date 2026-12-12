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
    /// <summary>
    /// Movimento relativo, como o de um mouse físico. Jogos em primeira pessoa
    /// leem o mouse pela entrada crua (Raw Input) e ignoram posições absolutas;
    /// só um delta faz a câmera girar com o cursor preso no centro.
    /// </summary>
    void SendMouseMoveRelative(int deltaX, int deltaY) { }
    void SendMouseButton(MouseButton button, bool isDown);
    void SendMouseWheel(int deltaX, int deltaY);
    void SendKey(ushort virtualKey, bool isExtended, bool isDown);
}
