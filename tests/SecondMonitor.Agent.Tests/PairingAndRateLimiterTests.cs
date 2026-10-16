using System;
using SecondMonitor.Agent.Session;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public class PairingAndRateLimiterTests
{
    [Fact]
    public void TryConsumePin_ShouldSucceedOnce_AndInvalidatePinImmediately()
    {
        var manager = new PairingPinManager(TimeSpan.FromMinutes(5));
        var now = DateTimeOffset.UtcNow;
        var pin = manager.GenerateNewPin(now);

        Assert.Equal(6, pin.Length);
        Assert.Equal(pin, manager.GetActivePin(now.AddSeconds(5)));
        Assert.True(manager.TryConsumePin(pin, now.AddSeconds(10)));
        Assert.False(manager.TryConsumePin(pin, now.AddSeconds(11)));
        Assert.Null(manager.GetActivePin(now.AddSeconds(12)));
    }

    [Fact]
    public void TryConsumePin_ShouldRejectExpiredPin()
    {
        var manager = new PairingPinManager(TimeSpan.FromMinutes(5));
        var now = DateTimeOffset.UtcNow;
        var pin = manager.GenerateNewPin(now);

        Assert.False(manager.TryConsumePin(pin, now.AddMinutes(5).AddSeconds(1)));
        Assert.Null(manager.GetActivePin(now.AddMinutes(5).AddSeconds(1)));
    }

    [Fact]
    public void RateLimiter_ShouldApplyProgressiveBackoff_AndLockoutIpOnFifthFailure()
    {
        var limiter = new AuthRateLimiter();
        var now = DateTimeOffset.UtcNow;
        var ip = "192.168.1.50";

        limiter.RecordFailure(ip, now);
        limiter.RecordFailure(ip, now);
        var third = limiter.RecordFailure(ip, now);
        Assert.Equal(TimeSpan.FromSeconds(2), third.NextDelay);

        // During 2s backoff, CheckPreAuth should reject
        var duringBackoff = limiter.CheckPreAuth(ip, now.AddSeconds(1));
        Assert.False(duringBackoff.IsAllowed);

        var fourth = limiter.RecordFailure(ip, now.AddSeconds(3));
        Assert.Equal(TimeSpan.FromSeconds(4), fourth.NextDelay);

        var fifth = limiter.RecordFailure(ip, now.AddSeconds(8));
        Assert.True(fifth.IpLockedOut);
        var decision = limiter.CheckPreAuth(ip, now.AddSeconds(10));
        Assert.False(decision.IsAllowed);
        Assert.True(decision.RetryAfter > TimeSpan.FromMinutes(4));
    }

    [Fact]
    public void RateLimiter_ShouldTriggerGlobalLimit_WhenTenDifferentIpsFailWithinOneMinute()
    {
        var limiter = new AuthRateLimiter();
        var now = DateTimeOffset.UtcNow;
        RateLimitOutcome lastOutcome = default;

        for (int i = 1; i <= 10; i++)
        {
            lastOutcome = limiter.RecordFailure($"10.0.0.{i}", now.AddSeconds(i));
        }

        Assert.True(lastOutcome.GlobalLimitTriggered);
        var check = limiter.CheckPreAuth("10.0.0.99", now.AddSeconds(15));
        Assert.False(check.IsAllowed);
    }
}
