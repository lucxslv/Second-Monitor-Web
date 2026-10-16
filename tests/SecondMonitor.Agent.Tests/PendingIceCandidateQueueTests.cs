using SecondMonitor.Agent.Networking;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public class PendingIceCandidateQueueTests
{
    [Fact]
    public void EnqueueOrReady_BeforeRemoteDescription_ShouldBufferInOrder_AndDrainWhenSet()
    {
        var queue = new PendingIceCandidateQueue(maxCapacity: 64);
        var c1 = new IceCandidateDto("candidate:1", "0", 0);
        var c2 = new IceCandidateDto("candidate:2", "0", 0);

        Assert.False(queue.IsRemoteDescriptionSet);
        Assert.False(queue.EnqueueOrReady(c1, out var imm1));
        Assert.Null(imm1);
        Assert.False(queue.EnqueueOrReady(c2, out var imm2));
        Assert.Null(imm2);
        Assert.Equal(2, queue.Count);

        var drained = queue.MarkRemoteDescriptionSetAndDrain();
        Assert.True(queue.IsRemoteDescriptionSet);
        Assert.Equal(2, drained.Count);
        Assert.Equal("candidate:1", drained[0].Candidate);
        Assert.Equal("candidate:2", drained[1].Candidate);
        Assert.Equal(0, queue.Count);

        var c3 = new IceCandidateDto("candidate:3", "0", 0);
        Assert.True(queue.EnqueueOrReady(c3, out var imm3));
        Assert.Equal("candidate:3", imm3?.Candidate);
    }

    [Fact]
    public void EnqueueOrReady_ExceedingMaxCapacity_ShouldDropExcessWithoutThrowing()
    {
        var queue = new PendingIceCandidateQueue(maxCapacity: 64);
        for (int i = 0; i < 80; i++)
        {
            queue.EnqueueOrReady(new IceCandidateDto($"candidate:{i}", "0", 0), out _);
        }

        Assert.Equal(64, queue.Count);

        queue.Reset();
        Assert.False(queue.IsRemoteDescriptionSet);
        Assert.Equal(0, queue.Count);
    }
}
