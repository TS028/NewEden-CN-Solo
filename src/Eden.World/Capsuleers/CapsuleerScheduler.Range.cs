using Eden.Data.World.Capsuleers;
using Eden.Data.World.Characters;
using Eden.Gameplay.Capsuleers;
using Eden.World.Runtime;
using Eden.World.Runtime.Economy;

namespace Eden.World.Capsuleers;

internal sealed partial class CapsuleerScheduler
{
    private CapsuleerRange _range = CapsuleerRange.Idle;

    private void UpdateRange(HumanActivitySnapshot activity, LiveWorld? live)
    {
        if (_reconciledResumes == activity.Resumes && _reconciledSystems.SequenceEqual(activity.ActiveSystems))
        {
            return;
        }

        _range = CapsuleerRange.Create(database.Catalog, activity, _populationSettings.Settings.Capsuleers.SimulationRadiusJumps);
        live?.PublishCapsuleerRange(_range);
        // Pending entries belong to the old ring. Keep active workers in the overlap, rebuild only admissions.
        _backgroundPilotsLoaded = false;
        _ecologySample = null;
        ClearBackgroundStarts();
    }

    // Before the first undock there is no navigation, paid cycle or fit to restore.
    // Both roles initialize their clock from the canonical job deadline minus one second.
    private bool CanDeferFirstLoad(LiveWorld live, CapsuleerJob job, int system)
    {
        long pilot = job.PilotId;
        if (
            job is not { Revision: 0, Sequence: 0, DueTicks: >= TimeSpan.TicksPerSecond }
            || _miners.ContainsKey(pilot)
            || _haulers.ContainsKey(pilot)
            || live.MinerCheckpoints.ContainsKey(pilot)
            || live.HaulerCheckpoints.ContainsKey(pilot)
            || !live.HasPersistenceOwnership
            || !live.Economy.IsLoaded
            || live.Economy.HasActiveAction
            || live.SqlConnections != 0
        )
        {
            return false;
        }
        return live.Economy.Inspect(world =>
        {
            if (
                world.Pilots.Find(pilot) is not { } character
                || world.Set<SavedCharacterDeletion>().Find(pilot)?.DeletedAt is not null
                || world.Ships.Find(character.ActiveShipId) is not { StructureId: null, StoredInId: null } ship
                || ship.OwnerId != pilot
                || world.Positions.Find(ship.Id) is not null
                || database.Catalog.FindStation(ship.StationId)?.SolarSystemId != system
            )
            {
                return false;
            }
            return (_registrations[pilot].Career, job.Action) switch
            {
                (CapsuleerCareer.Mining, CapsuleerAction.Prepare) =>
                    world.Filter<SavedCapsuleerCommunity>(row => row.PilotId == pilot).SingleOrDefault() is { Progress: null },
                (CapsuleerCareer.Hauling, CapsuleerAction.Trade) =>
                    world.Filter<SavedCapsuleerHauler>(row => row.PilotId == pilot).SingleOrDefault() is { Progress: null },
                _ => false,
            };
        });
    }

    private void QueueInRange(LiveWorld live)
    {
        if (_range.Global && !_restoredOperations)
        {
            WorldActionScope.Inspect(database, world => RestoreRoamingGangs(world));
            _restoredOperations = true;
        }
        var starts = _range.Global
            ? live.Economy.CapsuleerStartCandidates()
            : live.Economy.NearbyCapsuleerStarts(database.Catalog, _range);
        foreach (var start in starts)
        {
            if (!_running.Contains(start.Pilot))
            {
                QueueBackgroundStart(start.Pilot, Current.GetValueOrDefault(start.Pilot)?.DueTicks ?? start.DueTicks);
            }
        }
        _backgroundPilotsLoaded = true;
    }
}
