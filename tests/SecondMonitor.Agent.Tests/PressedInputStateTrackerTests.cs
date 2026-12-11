using SecondMonitor.Agent.Input;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public sealed class PressedInputStateTrackerTests
{
    private sealed class FakeLowLevelInputSender : ILowLevelInputSender
    {
        public List<(MouseButton Button, bool IsDown)> MouseButtons { get; } = [];
        public List<(ushort VirtualKey, bool IsExtended, bool IsDown)> Keys { get; } = [];
        public List<(int AbsX, int AbsY)> MouseMoves { get; } = [];
        public List<(int DeltaX, int DeltaY)> MouseWheels { get; } = [];

        public VirtualDesktopBounds GetVirtualDesktopBounds() => new(0, 0, 1920, 1080);

        public void SendMouseMove(int absoluteVirtualX, int absoluteVirtualY) =>
            MouseMoves.Add((absoluteVirtualX, absoluteVirtualY));

        public void SendMouseButton(MouseButton button, bool isDown) =>
            MouseButtons.Add((button, isDown));

        public void SendMouseWheel(int deltaX, int deltaY) =>
            MouseWheels.Add((deltaX, deltaY));

        public void SendKey(ushort virtualKey, bool isExtended, bool isDown) =>
            Keys.Add((virtualKey, isExtended, isDown));
    }

    [Fact]
    public void ReleaseAll_WhenMultipleKeysAndMouseButtonsPressed_SynthesizesUpEventsAndClearsState()
    {
        var tracker = new PressedInputStateTracker();
        var sender = new FakeLowLevelInputSender();
        var now = DateTimeOffset.UtcNow;

        // Review Focus #2: ShiftLeft (0xA0, false), KeyW (0x57, false), ArrowRight (0x27, true) + Left Mouse Button
        tracker.RecordKey(0xA0, isExtended: false, isDown: true, now);
        tracker.RecordKey(0x57, isExtended: false, isDown: true, now);
        tracker.RecordKey(0x27, isExtended: true, isDown: true, now);
        tracker.RecordMouseButton(MouseButton.Left, isDown: true, now);

        Assert.Equal(3, tracker.PressedKeys.Count);
        Assert.Single(tracker.PressedMouseButtons);

        int releasedCount = tracker.ReleaseAll(sender);

        Assert.Equal(4, releasedCount);
        Assert.Empty(tracker.PressedKeys);
        Assert.Empty(tracker.PressedMouseButtons);

        Assert.Single(sender.MouseButtons);
        Assert.Equal((MouseButton.Left, false), sender.MouseButtons[0]);

        Assert.Equal(3, sender.Keys.Count);
        Assert.Contains(((ushort)0xA0, false, false), sender.Keys);
        Assert.Contains(((ushort)0x57, false, false), sender.Keys);
        Assert.Contains(((ushort)0x27, true, false), sender.Keys);

        // Idempotence: second ReleaseAll emits nothing
        int secondReleased = tracker.ReleaseAll(sender);
        Assert.Equal(0, secondReleased);
        Assert.Single(sender.MouseButtons);
        Assert.Equal(3, sender.Keys.Count);
    }

    [Theory]
    [InlineData((ushort)0xA4, false)] // Alt esquerdo
    [InlineData((ushort)0xA5, true)]  // Alt direito
    [InlineData((ushort)0x5B, true)]  // Windows esquerdo
    public void ReleaseAll_WhenAltOrWinHeld_SendsMenuMaskKeyBeforeReleasingSoWindowsOpensNoMenu(ushort vk, bool isExtended)
    {
        // Alt+Tab no Chromebook: a pagina perde o foco com o Alt apertado no
        // PC. Soltar o Alt sozinho ativaria o menu da janela (Windows: Iniciar).
        var tracker = new PressedInputStateTracker();
        var sender = new FakeLowLevelInputSender();
        tracker.RecordKey(vk, isExtended, isDown: true, DateTimeOffset.UtcNow);

        int released = tracker.ReleaseAll(sender);

        Assert.Equal(1, released); // a tecla de mascara nao conta como soltura
        var expected = new List<(ushort VirtualKey, bool IsExtended, bool IsDown)>
        {
            (PressedInputStateTracker.VkMenuMask, false, true),
            (PressedInputStateTracker.VkMenuMask, false, false),
            (vk, isExtended, false),
        };
        Assert.Equal(expected, sender.Keys);
    }

    [Fact]
    public void ReleaseAll_WithoutAltOrWin_DoesNotInjectMenuMaskKey()
    {
        var tracker = new PressedInputStateTracker();
        var sender = new FakeLowLevelInputSender();
        tracker.RecordKey(0xA2, isExtended: false, isDown: true, DateTimeOffset.UtcNow); // Ctrl

        tracker.ReleaseAll(sender);

        Assert.DoesNotContain(sender.Keys, k => k.VirtualKey == PressedInputStateTracker.VkMenuMask);
    }

    [Fact]
    public void RecordKeyAndMouseButton_WhenNormallyReleasedBeforeDisconnect_DoesNotEmitDuplicateUpEvents()
    {
        var tracker = new PressedInputStateTracker();
        var sender = new FakeLowLevelInputSender();
        var now = DateTimeOffset.UtcNow;

        tracker.RecordKey(0x41, isExtended: false, isDown: true, now);
        tracker.RecordKey(0x41, isExtended: false, isDown: false, now.AddMilliseconds(50));
        tracker.RecordMouseButton(MouseButton.Right, isDown: true, now);
        tracker.RecordMouseButton(MouseButton.Right, isDown: false, now.AddMilliseconds(60));

        int releasedCount = tracker.ReleaseAll(sender);

        Assert.Equal(0, releasedCount);
        Assert.Empty(sender.Keys);
        Assert.Empty(sender.MouseButtons);
    }

    [Fact]
    public void ReleaseIfIdleExceeded_WhenIdleExceedsThreshold_ReleasesAllHeldInputs()
    {
        var tracker = new PressedInputStateTracker();
        var sender = new FakeLowLevelInputSender();
        var t0 = DateTimeOffset.UtcNow;

        tracker.RecordKey(0x5B, isExtended: true, isDown: true, t0); // MetaLeft
        tracker.RecordMouseButton(MouseButton.Middle, isDown: true, t0.AddSeconds(2));

        // 9 seconds after last activity (threshold 10s) -> should NOT release yet
        int earlyRelease = tracker.ReleaseIfIdleExceeded(sender, t0.AddSeconds(11), TimeSpan.FromSeconds(10));
        Assert.Equal(0, earlyRelease);
        Assert.Single(tracker.PressedKeys);
        Assert.Single(tracker.PressedMouseButtons);

        // 11 seconds after last activity -> SHOULD release all
        int watchdogRelease = tracker.ReleaseIfIdleExceeded(sender, t0.AddSeconds(13), TimeSpan.FromSeconds(10));
        Assert.Equal(2, watchdogRelease);
        Assert.Empty(tracker.PressedKeys);
        Assert.Empty(tracker.PressedMouseButtons);
        Assert.Contains(((ushort)0x5B, true, false), sender.Keys);
        Assert.Contains((MouseButton.Middle, false), sender.MouseButtons);
    }
}
