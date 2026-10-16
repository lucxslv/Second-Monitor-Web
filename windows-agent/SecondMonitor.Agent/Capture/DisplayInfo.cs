namespace SecondMonitor.Agent.Capture;

public sealed record DisplayInfo(
    int Index,
    string Name,
    int Width,
    int Height,
    int BoundsX,
    int BoundsY,
    bool IsPrimary);
