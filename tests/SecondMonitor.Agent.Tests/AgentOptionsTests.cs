using SecondMonitor.Agent.Configuration;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public class AgentOptionsTests
{
    [Fact]
    public void DefaultOptions_ShouldMatchM1SpecificationDefaults()
    {
        var options = new AgentOptions();
        Assert.Equal(5000, options.HttpPort);
        Assert.Equal(1280, options.DefaultWidth);
        Assert.Equal(720, options.DefaultHeight);
        Assert.Equal(30, options.DefaultFps);
        Assert.Equal(5, options.PinExpirationMinutes);
        Assert.Equal(8, options.SessionTokenExpirationHours);
        Assert.Equal(8, options.DisconnectGracePeriodSeconds);
        Assert.Equal(15, options.OrphanSessionTimeoutSeconds);
        Assert.Equal(65536, options.MaxWebSocketPayloadBytes);
        Assert.Equal("all", options.IceTransportPolicy);
        Assert.Equal(3600, options.TurnCredentialTtlSeconds);
        Assert.Equal("logs", options.MetricsLogDirectory);
    }
}
