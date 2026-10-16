using SecondMonitor.Agent.Capture;

namespace SecondMonitor.Agent.Input;

public readonly record struct VirtualDesktopBounds(
    int Left,
    int Top,
    int Width,
    int Height);

public readonly record struct MappedMousePosition(
    int PixelX,
    int PixelY,
    int AbsoluteVirtualX,
    int AbsoluteVirtualY);

public static class DisplayCoordinateMapper
{
    public static bool TryMapToVirtualDesktop(
        double normX,
        double normY,
        DisplayInfo? targetDisplay,
        VirtualDesktopBounds virtualDesktop,
        out MappedMousePosition position)
    {
        position = default;

        if (targetDisplay is null ||
            double.IsNaN(normX) || double.IsInfinity(normX) ||
            double.IsNaN(normY) || double.IsInfinity(normY) ||
            targetDisplay.Width <= 0 || targetDisplay.Height <= 0 ||
            virtualDesktop.Width <= 0 || virtualDesktop.Height <= 0)
        {
            return false;
        }

        double clampedX = Math.Clamp(normX, 0.0, 1.0);
        double clampedY = Math.Clamp(normY, 0.0, 1.0);

        int localX = (int)Math.Round(clampedX * (targetDisplay.Width - 1), MidpointRounding.AwayFromZero);
        int localY = (int)Math.Round(clampedY * (targetDisplay.Height - 1), MidpointRounding.AwayFromZero);

        localX = Math.Clamp(localX, 0, targetDisplay.Width - 1);
        localY = Math.Clamp(localY, 0, targetDisplay.Height - 1);

        int pixelX = targetDisplay.BoundsX + localX;
        int pixelY = targetDisplay.BoundsY + localY;

        long relX = (long)pixelX - virtualDesktop.Left;
        long relY = (long)pixelY - virtualDesktop.Top;

        int absX = (int)Math.Clamp(((relX * 65536L) / virtualDesktop.Width) + 1L, 0L, 65535L);
        int absY = (int)Math.Clamp(((relY * 65536L) / virtualDesktop.Height) + 1L, 0L, 65535L);

        position = new MappedMousePosition(pixelX, pixelY, absX, absY);
        return true;
    }
}
