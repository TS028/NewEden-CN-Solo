using System.Diagnostics;
using Eden.Gameplay.Capsuleers;
using Xunit.Abstractions;

namespace Eden.Protocol.Tests.Capsuleers;

public sealed class CapsuleerQueueInspectionTests(ITestOutputHelper output)
{
    [Fact]
    public void InspectionUsesEffectiveDeadlinesAndNeverChangesTheQueue()
    {
        CapsuleerJobQueue queue = new();
        Assert.Equal(new CapsuleerQueueStatus(0, null), queue.Inspect(0));
        var a = new CapsuleerJob(1, 0, 0, 10, CapsuleerAction.Collect);
        var b = new CapsuleerJob(2, 0, 0, 10, CapsuleerAction.Trade);
        var c = new CapsuleerJob(3, 0, 0, 20, CapsuleerAction.Trade);
        queue.Restore([a, b, c]);
        queue.ScheduleCheck(a, 5);
        Assert.True(queue.Defer(b, 10));
        Assert.Equal(new CapsuleerQueueStatus(0, null), queue.Inspect(4));
        Assert.Equal(new CapsuleerQueueStatus(1, 5), queue.Inspect(5));
        Assert.Equal(new CapsuleerQueueStatus(2, 5), queue.Inspect(20));
        Assert.Equal(new CapsuleerQueueStatus(3, 5), queue.Inspect(long.MaxValue));
        Assert.Equal([a, c, b], queue.DueJobs(long.MaxValue).ToArray());
        queue.Remove(b.PilotId);
        queue.ScheduleCheck(a, null);
        queue.Publish(c.Next(30, CapsuleerAction.Arrival));
        Assert.Equal(new CapsuleerQueueStatus(1, 10), queue.Inspect(20));
        Assert.Equal(new CapsuleerQueueStatus(2, 10), queue.Inspect(30));
    }

    [Theory]
    [InlineData(500)]
    [InlineData(5000)]
    [InlineData(10000)]
    public void WarmQueueReportsExactCountsAndAllocationCost(int population)
    {
        CapsuleerJobQueue queue = new();
        queue.Restore(Enumerable.Range(1, population).Select(i => new CapsuleerJob(i, 0, 0, i, CapsuleerAction.Arrival)));
        foreach (int due in new[] { 0, population / 2, population })
        {
            var expected = new CapsuleerQueueStatus(due, due == 0 ? null : 1);
            for (int i = 0; i < 32; i++)
            {
                Assert.Equal(expected, queue.Inspect(due));
            }
            const int iterations = 256;
            long before = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            int count = 0;
            for (int i = 0; i < iterations; i++)
            {
                count += queue.Inspect(due).Due;
            }
            double us = Stopwatch.GetElapsedTime(start).TotalMicroseconds / iterations;
            long bytes = (GC.GetAllocatedBytesForCurrentThread() - before) / iterations;
            Assert.Equal(due * iterations, count);
            output.WriteLine($"QUEUE population={population} due={due} us={us:F3} bytes={bytes}");
        }
    }
}
