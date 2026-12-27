using System.Collections.Immutable;
using System.Diagnostics;
using Eden.Gameplay.Capsuleers;
using Eden.Infrastructure.Diagnostics;
using Eden.World.Runtime;

namespace Eden.Server.Administration;

public sealed record ServerResourceSample(
    TimeSpan Uptime,
    TimeSpan ProcessorTime,
    int ProcessorCount,
    long WorkingSetBytes,
    long PrivateMemoryBytes,
    long ManagedMemoryBytes,
    long AllocatedBytes,
    int Gen0Collections,
    int Gen1Collections,
    int Gen2Collections,
    int ProcessThreads,
    int ThreadPoolThreads,
    long PendingWorkItems
);

public sealed record ServerCheckpointPerformance(
    long Generation,
    DateTimeOffset CompletedAt,
    TimeSpan Wait,
    TimeSpan Capture,
    TimeSpan Copy,
    TimeSpan Projection,
    TimeSpan Write,
    long Bytes
);

public sealed record ServerCapsuleerPerformance(CapsuleerRuntimeSummary Runtime, int MaterializedPilots);

public sealed record CapsuleerLoadSample(
    DateTimeOffset SampledAt,
    int Due,
    TimeSpan Delay,
    long? NewOverruns,
    long? NewFailures,
    double? ActionsPerSecond
);

public sealed record ServerPerformanceSnapshot(
    DateTimeOffset SampledAt,
    ServerResourceSample Resources,
    double? CpuPercent,
    double? AllocatedBytesPerSecond,
    int ActiveSessions,
    bool ResidentWorld,
    ServerCheckpointPerformance? LastCheckpoint,
    bool CheckpointFailed
)
{
    public ServerCapsuleerPerformance? Capsuleers { get; init; }
    public ImmutableArray<CapsuleerLoadSample?> CapsuleerHistory { get; init; } = [];
    public ImmutableArray<SessionFrameInterval> FrameHistory { get; init; } = [];
}

// One shared, demand-driven sample bounds overhead across administrator circuits.
// Reading diagnostics never enters the world owner, projects combat or opens SQLite.
internal sealed class ServerPerformanceMonitor(
    TimeProvider clock,
    PilotGate pilots,
    LiveWorld? world = null,
    Func<ServerResourceSample>? readResources = null,
    Func<ServerCapsuleerPerformance>? readCapsuleers = null,
    SessionFrameMonitor? frames = null
)
{
    internal static readonly TimeSpan SampleInterval = TimeSpan.FromSeconds(2);
    private readonly object _gate = new();
    private ServerPerformanceSnapshot? _latest;
    private long _sampleTimestamp;
    private const int HistoryLength = 60;
    private readonly Queue<(long Timestamp, CapsuleerLoadSample Sample)> _history = new(HistoryLength);

    private ImmutableArray<CapsuleerLoadSample?> SampleLoad(
        long timestamp,
        DateTimeOffset now,
        TimeSpan elapsed,
        CapsuleerRuntimeSummary? runtime
    )
    {
        if (runtime is null)
        {
            _history.Clear();
            return [];
        }
        // Do not attribute activity during a closed panel or a counter reset to a single interval.
        var previous = _latest?.Capsuleers?.Runtime;
        bool adjacent = previous is not null && elapsed < SampleInterval * 2;
        long? Delta(long value, long? prior) => adjacent && value >= prior ? value - prior : null;
        CapsuleerLoadSample sample = new(
            now,
            runtime.DueJobs,
            TimeSpan.FromTicks(runtime.OldestDelayTicks),
            Delta(runtime.BudgetOverruns, previous?.BudgetOverruns),
            Delta(runtime.Failures, previous?.Failures),
            Delta(runtime.CompletedActions, previous?.CompletedActions) / elapsed.TotalSeconds
        );
        while (_history.TryPeek(out var oldest) && clock.GetElapsedTime(oldest.Timestamp, timestamp) >= SampleInterval * HistoryLength)
        {
            _history.Dequeue();
        }
        _history.Enqueue((timestamp, sample));
        var slots = ImmutableArray.CreateBuilder<CapsuleerLoadSample?>(HistoryLength);
        slots.Count = HistoryLength;
        foreach (var item in _history)
        {
            int age = (int)(clock.GetElapsedTime(item.Timestamp, timestamp).Ticks / SampleInterval.Ticks);
            slots[HistoryLength - 1 - age] = item.Sample;
        }
        return slots.MoveToImmutable();
    }

    internal ServerPerformanceSnapshot Read()
    {
        lock (_gate)
        {
            long timestamp = clock.GetTimestamp();
            TimeSpan elapsed = clock.GetElapsedTime(_sampleTimestamp, timestamp);
            if (_latest is not null && elapsed < SampleInterval)
            {
                return _latest;
            }
            var sample = (readResources ?? ReadResources)();
            double? cpu = null;
            double? allocations = null;
            if (_latest is { Resources: var previous })
            {
                // Normalize process CPU time to all processors available to this process (0–100%).
                cpu = Math.Clamp(
                    (sample.ProcessorTime - previous.ProcessorTime).TotalSeconds / elapsed.TotalSeconds / sample.ProcessorCount * 100,
                    0,
                    100
                );
                allocations = Math.Max(0, sample.AllocatedBytes - previous.AllocatedBytes) / elapsed.TotalSeconds;
            }
            _sampleTimestamp = timestamp;
            var checkpoint = world?.LastCheckpoint;
            var now = clock.GetUtcNow();
            var capsuleers = readCapsuleers?.Invoke();
            _latest = new(
                now,
                sample,
                cpu,
                allocations,
                pilots.ActiveSessions,
                world is not null,
                checkpoint is null
                    ? null
                    : new(
                        checkpoint.Generation,
                        checkpoint.CompletedAt,
                        checkpoint.Wait,
                        checkpoint.Capture,
                        checkpoint.Copy,
                        checkpoint.Projection,
                        checkpoint.Write,
                        checkpoint.Bytes
                    ),
                world?.LastSaveFailure is not null
            )
            {
                Capsuleers = capsuleers,
                CapsuleerHistory = SampleLoad(timestamp, now, elapsed, capsuleers?.Runtime),
                FrameHistory = frames?.Read() ?? [],
            };
            return _latest;
        }
    }

    private static ServerResourceSample ReadResources()
    {
        using var process = Process.GetCurrentProcess();
        return new(
            DateTime.UtcNow - process.StartTime.ToUniversalTime(),
            process.TotalProcessorTime,
            Environment.ProcessorCount,
            process.WorkingSet64,
            process.PrivateMemorySize64,
            GC.GetTotalMemory(forceFullCollection: false),
            GC.GetTotalAllocatedBytes(precise: false),
            GC.CollectionCount(0),
            GC.CollectionCount(1),
            GC.CollectionCount(2),
            process.Threads.Count,
            ThreadPool.ThreadCount,
            ThreadPool.PendingWorkItemCount
        );
    }
}
