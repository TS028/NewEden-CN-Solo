using Eden.Gameplay.Capsuleers;

namespace Eden.World.Runtime;

internal sealed partial class LiveWorld
{
    // Both ends run under the world owner. A slow diagnostics reader must never delay a call for help.
    private readonly Queue<(long Pilot, int System, long At)> _distress = new(RegionalConflictRules.MaximumReports);

    internal void RecordDistress(long pilot, int system, long elapsed)
    {
        if (_distress.Count == RegionalConflictRules.MaximumReports)
        {
            _distress.Dequeue();
        }
        _distress.Enqueue((pilot, system, elapsed));
    }

    internal void DrainDistress(Action<long, int, long> emit)
    {
        while (_distress.TryDequeue(out var signal))
        {
            emit(signal.Pilot, signal.System, signal.At);
        }
    }
}
