using System.Collections.Frozen;
using Eden.Gameplay.Capsuleers;
using Eden.World.Catalog;

namespace Eden.World.Runtime;

// A new set is built on a change of observer systems, never for a movement or combat tick.
internal sealed record CapsuleerRange(int Radius, FrozenSet<int> Observed, FrozenSet<int> Systems)
{
    internal static CapsuleerRange Idle { get; } = new(1, FrozenSet<int>.Empty, FrozenSet<int>.Empty);
    internal bool Global => Radius == CapsuleerPopulationRules.GlobalSimulation;
    internal bool Contains(int system) => Global || Systems.Contains(system);

    internal static CapsuleerRange Create(CatalogProvider catalog, HumanActivitySnapshot activity, int radius)
    {
        var roots = activity.ActiveSystems.ToFrozenSet();
        if (!activity.Active)
        {
            return new(radius, roots, roots);
        }
        if (radius == CapsuleerPopulationRules.GlobalSimulation || activity.RunsWithoutPlayers && roots.Count == 0)
        {
            return new(CapsuleerPopulationRules.GlobalSimulation, roots, roots);
        }
        if (radius == 0)
        {
            return new(radius, roots, roots);
        }
        HashSet<int> included = [.. roots];
        Queue<int> frontier = new(roots);
        for (int hop = 0; hop < radius && frontier.Count > 0; hop++)
        {
            for (int remaining = frontier.Count; remaining > 0; remaining--)
            {
                foreach (var gate in catalog.GatesInSystem(frontier.Dequeue()))
                {
                    if (included.Add(gate.DestinationSystemId))
                    {
                        frontier.Enqueue(gate.DestinationSystemId);
                    }
                }
            }
        }
        return new(radius, roots, included.ToFrozenSet());
    }
}

internal sealed partial class LiveWorld
{
    private CapsuleerRange _capsuleerRange = CapsuleerRange.Idle;
    internal CapsuleerRange CurrentCapsuleerRange => Volatile.Read(ref _capsuleerRange);
    internal void PublishCapsuleerRange(CapsuleerRange range) => Volatile.Write(ref _capsuleerRange, range);
    internal bool CapsuleerWithinRange(int system) => CurrentCapsuleerRange.Contains(system);
    internal bool CapsuleerObserved(int system) => CurrentCapsuleerRange.Observed.Contains(system);
}
