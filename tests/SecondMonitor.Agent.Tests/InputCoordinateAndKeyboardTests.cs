using SecondMonitor.Agent.Capture;
using SecondMonitor.Agent.Input;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public sealed class InputCoordinateAndKeyboardTests
{
    [Fact]
    public void TryMapToVirtualDesktop_SecondaryMonitorOnRight_MapsStrictlyInsideSelectedMonitor()
    {
        var secondaryDisplay = new DisplayInfo(
            Index: 1,
            Name: @"\\.\DISPLAY2",
            Width: 1280,
            Height: 720,
            BoundsX: 1920,
            BoundsY: 0,
            IsPrimary: false);
        var virtualDesktop = new VirtualDesktopBounds(Left: 0, Top: 0, Width: 3200, Height: 1080);

        bool mappedTopLeft = DisplayCoordinateMapper.TryMapToVirtualDesktop(
            0.0, 0.0, secondaryDisplay, virtualDesktop, out MappedMousePosition topLeft);
        bool mappedBottomRight = DisplayCoordinateMapper.TryMapToVirtualDesktop(
            1.0, 1.0, secondaryDisplay, virtualDesktop, out MappedMousePosition bottomRight);

        Assert.True(mappedTopLeft);
        Assert.Equal(1920, topLeft.PixelX);
        Assert.Equal(0, topLeft.PixelY);
        Assert.InRange(topLeft.AbsoluteVirtualX, 39321, 39323);
        Assert.InRange(topLeft.AbsoluteVirtualY, 0, 2);

        Assert.True(mappedBottomRight);
        Assert.Equal(3199, bottomRight.PixelX);
        Assert.Equal(719, bottomRight.PixelY);
        Assert.InRange(bottomRight.AbsoluteVirtualX, 65515, 65535);
        Assert.InRange(bottomRight.AbsoluteVirtualY, 43620, 43635);
    }

    [Fact]
    public void TryMapToVirtualDesktop_NegativeMonitorBoundsAndOutOfRangeValues_ClampsToSelectedMonitorEdges()
    {
        var leftDisplay = new DisplayInfo(
            Index: 1,
            Name: @"\\.\DISPLAY2",
            Width: 1280,
            Height: 720,
            BoundsX: -1280,
            BoundsY: -200,
            IsPrimary: false);
        var virtualDesktop = new VirtualDesktopBounds(Left: -1280, Top: -200, Width: 3200, Height: 1280);

        bool mappedClamped = DisplayCoordinateMapper.TryMapToVirtualDesktop(
            -0.5, 1.8, leftDisplay, virtualDesktop, out MappedMousePosition clamped);

        Assert.True(mappedClamped);
        Assert.Equal(-1280, clamped.PixelX);
        Assert.Equal(519, clamped.PixelY); // -200 + (720 - 1)
        Assert.InRange(clamped.AbsoluteVirtualX, 0, 2);
        Assert.InRange(clamped.AbsoluteVirtualY, 36810, 36820);
    }

    [Theory]
    [InlineData(double.NaN, 0.5)]
    [InlineData(0.5, double.NaN)]
    [InlineData(double.PositiveInfinity, 0.5)]
    [InlineData(0.5, double.NegativeInfinity)]
    public void TryMapToVirtualDesktop_NaNOrInfinity_ReturnsFalse(double normX, double normY)
    {
        var display = new DisplayInfo(0, @"\\.\DISPLAY1", 1920, 1080, 0, 0, true);
        var virtualDesktop = new VirtualDesktopBounds(0, 0, 1920, 1080);

        bool result = DisplayCoordinateMapper.TryMapToVirtualDesktop(
            normX, normY, display, virtualDesktop, out _);

        Assert.False(result);
    }

    [Theory]
    [InlineData("KeyA", 0x41, false)]
    [InlineData("KeyZ", 0x5A, false)]
    [InlineData("Digit0", 0x30, false)]
    [InlineData("Digit9", 0x39, false)]
    [InlineData("Enter", 0x0D, false)]
    [InlineData("NumpadEnter", 0x0D, true)]
    [InlineData("ShiftLeft", 0xA0, false)]
    [InlineData("ControlRight", 0xA3, true)]
    [InlineData("AltRight", 0xA5, true)]
    [InlineData("MetaLeft", 0x5B, true)]
    [InlineData("ArrowUp", 0x26, true)]
    [InlineData("ArrowRight", 0x27, true)]
    [InlineData("Delete", 0x2E, true)]
    [InlineData("F12", 0x7B, false)]
    [InlineData("IntlRo", 0xC1, false)]
    [InlineData("NumpadComma", 0xC2, false)]
    public void TryMapCode_ValidDomCodes_MapsToExpectedVirtualKeyAndExtendedFlag(
        string domCode,
        ushort expectedVk,
        bool expectedExtended)
    {
        bool ok = KeyboardKeyMapper.TryMapCode(domCode, out MappedKeyInfo info);

        Assert.True(ok);
        Assert.Equal(expectedVk, info.VirtualKey);
        Assert.Equal(expectedExtended, info.IsExtended);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("UnknownCustomKey99")]
    public void TryMapCode_InvalidOrUnknownCode_ReturnsFalse(string? domCode)
    {
        bool ok = KeyboardKeyMapper.TryMapCode(domCode, out _);
        Assert.False(ok);
    }

    [Fact]
    public void IsBlockedShortcut_BlocksWinLAndCtrlAltDelete_AllowsNormalShortcuts()
    {
        // Win+L (VK_LWIN = 0x5B, VK_L = 0x4C)
        var winPressed = new HashSet<ushort> { 0x5B };
        Assert.True(KeyboardKeyMapper.IsBlockedShortcut(0x4C, winPressed));
        Assert.False(KeyboardKeyMapper.IsBlockedShortcut(0x45, winPressed)); // Win+E allowed

        // Ctrl+Alt+Delete (VK_LCONTROL = 0xA2, VK_LMENU = 0xA4, VK_DELETE = 0x2E)
        var ctrlAltPressed = new HashSet<ushort> { 0xA2, 0xA4 };
        Assert.True(KeyboardKeyMapper.IsBlockedShortcut(0x2E, ctrlAltPressed));

        // Normal KeyL without Win
        var emptyPressed = new HashSet<ushort>();
        Assert.False(KeyboardKeyMapper.IsBlockedShortcut(0x4C, emptyPressed));
    }
}
