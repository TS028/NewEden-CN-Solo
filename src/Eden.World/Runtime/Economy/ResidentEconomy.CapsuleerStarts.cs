using Eden.Data.World.Capsuleers;
using Eden.Data.World.Characters;
using Eden.Data.World.Docking;
using Eden.Data.World.Inventory;
using Eden.Data.World.Structures;
using Eden.Gameplay.Capsuleers;
using Eden.World.Capsuleers;
using Eden.World.Catalog;

namespace Eden.World.Runtime.Economy;

internal sealed partial class ResidentEconomy
{
    internal int AdmittedCapsuleerCount =>
        ((EconomyTable<SavedCapsuleerAgent, EconomySavedCapsuleerAgent>)_tables[typeof(SavedCapsuleerAgent)]).RowCount
        - ((EconomyTable<SavedCapsuleerSuspension, EconomySavedCapsuleerSuspension>)_tables[typeof(SavedCapsuleerSuspension)]).RowCount;

    // Use the committed job index without materializing pilot, ship or progress rows.
    internal IEnumerable<(long DueTicks, long Pilot)> CapsuleerStartCandidates()
    {
        var agents = (EconomyTable<SavedCapsuleerAgent, EconomySavedCapsuleerAgent>)_tables[typeof(SavedCapsuleerAgent)];
        var jobs = (EconomyTable<SavedCapsuleerJob, EconomySavedCapsuleerJob>)_tables[typeof(SavedCapsuleerJob)];
        var suspensions = _tables[typeof(SavedCapsuleerSuspension)];
        foreach (var key in agents.Indexed("Career", CapsuleerCareer.Mining).Concat(agents.Indexed("Career", CapsuleerCareer.Hauling)))
        {
            if (!suspensions.Contains(key) && jobs.Snapshot(key) is { } job)
            {
                yield return (job.DueTicks, job.PilotId);
            }
        }
    }

    // Follow current ship locations, not community homes. A ship in flight still has its last station.
    // Only use existing resident indexes, with no materialization or admission of distant crews.
    internal IEnumerable<(long DueTicks, long Pilot)> NearbyCapsuleerStarts(CatalogProvider catalog, CapsuleerRange range)
    {
        var agents = (EconomyTable<SavedCapsuleerAgent, EconomySavedCapsuleerAgent>)_tables[typeof(SavedCapsuleerAgent)];
        var jobs = (EconomyTable<SavedCapsuleerJob, EconomySavedCapsuleerJob>)_tables[typeof(SavedCapsuleerJob)];
        var suspensions = _tables[typeof(SavedCapsuleerSuspension)];
        var positions = (EconomyTable<FlightPosition, EconomyFlightPosition>)_tables[typeof(FlightPosition)];
        var ships = (EconomyTable<Ship, EconomyShip>)_tables[typeof(Ship)];
        var pilots = (EconomyTable<Pilot, EconomyPilot>)_tables[typeof(Pilot)];
        var structures = (EconomyTable<SavedStructure, EconomySavedStructure>)_tables[typeof(SavedStructure)];

        IEnumerable<EconomyKey> ShipKeys(int system)
        {
            foreach (var key in positions.Indexed(nameof(FlightPosition.SystemId), system))
            {
                yield return key;
            }
            foreach (var station in catalog.StationsInSystem(system))
            {
                foreach (var key in ships.Indexed(nameof(Ship.StationId), station.Id))
                {
                    if (positions.Snapshot(key)?.SystemId is null && ships.Snapshot(key)?.StructureId is null)
                    {
                        yield return key;
                    }
                }
            }
            foreach (var structure in structures.Indexed(nameof(SavedStructure.SystemId), system))
            {
                foreach (var key in ships.Indexed(nameof(Ship.StructureId), structure.Id))
                {
                    if (positions.Snapshot(key)?.SystemId is null)
                    {
                        yield return key;
                    }
                }
            }
        }

        foreach (int system in range.Systems)
        {
            if (range.Observed.Contains(system))
            {
                continue;
            }
            foreach (var ship in ShipKeys(system))
            {
                foreach (var key in pilots.Indexed(nameof(Pilot.ActiveShipId), ship.Id))
                {
                    if (agents.Contains(key) && !suspensions.Contains(key) && jobs.Snapshot(key) is { } job)
                    {
                        yield return (job.DueTicks, job.PilotId);
                    }
                }
            }
        }
    }

    internal IEnumerable<(long Pilot, int Destination)> SavedMercoxitExpeditions()
    {
        var communities = (EconomyTable<SavedCapsuleerCommunity, EconomySavedCapsuleerCommunity>)_tables[typeof(SavedCapsuleerCommunity)];
        foreach (var key in communities.Keys)
        {
            if (
                communities.Snapshot(key) is { PilotId: long pilot, Progress: { } progress }
                && Peek<SavedCapsuleerAgent>(pilot)?.Career == CapsuleerCareer.Mining
                && MinerCheckpoint.Read(progress)?.Mercoxit?.Systems is [.., int destination]
            )
            {
                yield return (pilot, destination);
            }
        }
    }
}
