using SecondMonitor.Agent.Networking;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public sealed class PacedVideoPipelineTests
{
    [Theory]
    // 60 FPS (16.666 ms por quadro)
    [InlineData(16.666, 4.0, 12)]
    [InlineData(16.666, 15.0, 1)]
    [InlineData(16.666, 20.0, 1)]
    [InlineData(16.666, 50.0, 1)]
    // 30 FPS (33.333 ms por quadro)
    [InlineData(33.333, 10.0, 23)]
    [InlineData(33.333, 30.0, 3)]
    [InlineData(33.333, 40.0, 1)]
    public void CalculatePacedDelay_CompensatesWorkDurationAndEnforcesMinimumDelay(
        double targetFrameDurationMs,
        double elapsedWorkMs,
        int expectedDelayMs)
    {
        int delay = SipsorceryVideoStreamSession.CalculatePacedDelay(targetFrameDurationMs, elapsedWorkMs);
        Assert.Equal(expectedDelayMs, delay);
    }

    [Fact]
    public void CalculatePacedDelay_WithNegativeOrZeroElapsed_ReturnsFullRoundedDuration()
    {
        int delay = SipsorceryVideoStreamSession.CalculatePacedDelay(16.666, 0.0);
        Assert.Equal(16, delay);
    }
}
