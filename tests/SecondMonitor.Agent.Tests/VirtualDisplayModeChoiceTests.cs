using SecondMonitor.Agent.VirtualDisplay;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public sealed class VirtualDisplayModeChoiceTests
{
    private static readonly (int, int)[] ParsecLikeModes =
    [
        (640, 480), (800, 600), (1024, 768), (1280, 720), (1280, 800), (1366, 768),
        (1600, 900), (1680, 1050), (1920, 1080), (1920, 1200), (2560, 1440), (2560, 1600),
    ];

    [Fact]
    public void ChooseClosestMode_For3By2Chromebook_PicksTheClosestAspectNotTheFirstMode()
    {
        // 2256x1504 (3:2) não existe no driver. Antes caía no modo 0 (640x480).
        var mode = Win32DisplayTopologyConfigurator.ChooseClosestMode(2256, 1504, ParsecLikeModes);

        // 4:3 (1,333) e 16:10 (1,6) são os mais próximos de 1,5; 16:10 fica mais perto.
        Assert.Equal((1920, 1200), mode);
    }

    [Fact]
    public void ChooseClosestMode_PrefersTheLargestModeThatFitsTheRequest()
    {
        var mode = Win32DisplayTopologyConfigurator.ChooseClosestMode(1920, 1080, [(1280, 720), (1600, 900), (2560, 1440)]);
        Assert.Equal((1600, 900), mode);
    }

    [Fact]
    public void ChooseClosestMode_WhenEveryModeIsLarger_PicksTheSmallestOfThem()
    {
        var mode = Win32DisplayTopologyConfigurator.ChooseClosestMode(1280, 720, [(3840, 2160), (1920, 1080), (2560, 1440)]);
        Assert.Equal((1920, 1080), mode);
    }

    [Fact]
    public void ChooseClosestMode_WithNoUsableMode_ReturnsNull()
    {
        Assert.Null(Win32DisplayTopologyConfigurator.ChooseClosestMode(1366, 768, [(320, 200)]));
        Assert.Null(Win32DisplayTopologyConfigurator.ChooseClosestMode(1366, 768, []));
    }
}
