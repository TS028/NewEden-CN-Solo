using Eden.Data.World.Capsuleers;
using Eden.Data.World.Contracts;
using Eden.Data.World.Inventory;
using Eden.Gameplay.Capsuleers;
using Eden.Gameplay.Docking;
using Eden.Gameplay.Inventory;
using Eden.Gameplay.Market;
using Eden.Gameplay.Ships;
using Eden.World.Catalog;
using Eden.World.Industry;
using Eden.World.Inventory;
using Eden.World.Runtime;
using Eden.World.Runtime.Economy;

namespace Eden.World.Capsuleers;

internal sealed partial class CapsuleerHauler
{
    private FreightManifest? LoadMiningFreight(int destination, long sequence)
    {
        if (
            Pilot.ShipGroupId != (int)HullClass.Hauler
            || Pilot.InStructure
            || Work.Retreating
            || Work.CorporationSupply is not null
            || Work.RegionalEscort is not null
            || Live is not { } live
            || _operation.World is not EconomyTransaction world
            || _route.Systems.Length < 2
            || !_route.Systems.All(live.CapsuleerWithinRange)
        )
        {
            return null;
        }
        return CapsuleerMiningFreight.Load(world, _operation.Catalog, live, Pilot, destination, sequence, Now);
    }

    private void ReturnInterruptedMiningFreight()
    {
        if (
            Work.Freight is not { MiningCargo: { } cargo } freight
            || cargo.OriginStation != Pilot.StationId
            || freight.Destination == Pilot.StationId
        )
        {
            return;
        }
        CapsuleerMiningFreight.Unload(_operation.World, pilotId, Pilot.ShipId, Pilot.StationId, freight, returned: true);
        if (Work.RegionalEscort is { } escort)
        {
            RegionalConflictStore.Finish(_operation.World, escort.Operation.Key, false, "The shipment returned to its origin.");
        }
        _work = Work with
        {
            RegionalEscort = null,
            Freight = new(freight.Sequence, Pilot.StationId, []),
        };
    }
}

internal static class CapsuleerMiningFreight
{
    private sealed record Offer(long ItemId, long MinerId, long RecipientId, int Quantity, int Priority);

    internal static FreightManifest? Load(
        EconomyTransaction world,
        CatalogDbContext catalog,
        LiveWorld live,
        DockedPilot courier,
        int destination,
        long sequence,
        long now
    )
    {
        var policy = world.Settings.Capsuleers;
        if (
            !policy.Enabled
            || !policy.Miners
            || !policy.MiningRoutine.MineOre
            || !policy.TradeGoodsFreight
            || courier.Position is not null
            || courier.InStructure
            || courier.StationId == destination
            || courier.ShipGroupId != (int)HullClass.Hauler
            || !CapsuleerTrafficRoutes.IsNullsec(catalog.Definitions, courier.SystemId)
            || !catalog.Definitions.Stations.TryGetValue(destination, out var target)
            || !CapsuleerTrafficRoutes.IsNullsec(catalog.Definitions, target.SolarSystemId)
            || world.Set<SavedCapsuleerAgent>().Find(courier.PilotId)?.Career != CapsuleerCareer.Hauling
            || world.Pilots.Find(courier.PilotId)?.ActiveShipId != courier.ShipId
            || world.Ships.Find(courier.ShipId)?.DockedLocationId != courier.StationId
            || world.Positions.Find(courier.ShipId) is not null
        )
        {
            return null;
        }

        var items = (EconomySet<OwnedItem, EconomyOwnedItem>)world.Set<OwnedItem>();
        var agents = (EconomySet<SavedCapsuleerAgent, EconomySavedCapsuleerAgent>)world.Set<SavedCapsuleerAgent>();
        var community = agents.IndexedSnapshots(nameof(SavedCapsuleerAgent.CommunitySystemId), courier.SystemId);
        var miners = community
            .Where(a => a.Career == CapsuleerCareer.Mining && a.CommunitySystemId == courier.SystemId)
            .OrderBy(a => a.Slot)
            .Take(CapsuleerMiningRules.MaximumCrew)
            .ToArray();
        if (miners.Length == 0)
        {
            return null;
        }
        var pending = community
            .Where(a => a.Career == CapsuleerCareer.Hauling && a.CommunitySystemId == courier.SystemId)
            .Select(a => live.HaulerCheckpoints.GetValueOrDefault(a.PilotId)?.Work.Freight)
            .OfType<FreightManifest>()
            .Where(f => f.MiningCargo?.OriginStation == courier.StationId && f.Destination == destination)
            .ToArray();
        double? free = null;
        Offer? best = null;
        var permitted = policy.Freight.TypeIds();
        foreach (var member in miners)
        {
            long miner = member.PilotId;
            if (
                world.Set<SavedCapsuleerSuspension>().Find(miner) is not null
                || !CapsuleerCorporations.CanFlyTogether(live, courier, miner)
                || pending.Any(f => f.MiningCargo!.MinerId == miner)
                || live.MinerCheckpoints.GetValueOrDefault(miner)?.Work is { FactorySupply: not null } or { FactoryStage: not null }
            )
            {
                continue;
            }
            var stocks = items.IndexedSnapshots(nameof(OwnedItem.OwnerId), miner);
            foreach (var stock in stocks)
            {
                if (
                    stock.LocationId != courier.StationId
                    || stock.OwnerId != miner
                    || stock.FlagId != (int)InventoryFlag.Hangar
                    || stock.Quantity < 2
                    || stock.Singleton
                    || stock.Online
                    || stock.VolumeOverride.HasValue
                    || stock.CrystalDamage != 0
                    || !CapsuleerProvisioningCatalog.SupportedOre(catalog, stock.TypeId)
                    || world.Set<SavedContractEscrow>().Find(stock.Id) is not null
                    || PilotIndustryStore.IsInstalled(world, stock.Id)
                    || permitted.Length != 0 && !permitted.Contains(stock.TypeId)
                )
                {
                    continue;
                }
                free ??= PilotInventoryStore.HoldCapacity(world, catalog, courier.PilotId, courier.ShipId, (int)InventoryFlag.Cargo)
                    - InventoryPersistence.UsedVolume(world, catalog, courier.PilotId, courier.ShipId, (int)InventoryFlag.Cargo);
                double volume = PilotInventoryStore.Volume(catalog, stock.TypeId);
                // Keep at least half the local stack for the miner's own production.
                int available = (int)Math.Min(stock.Quantity / 2, Math.Floor(Math.Max(0, free.Value) / volume));
                if (available <= 0)
                {
                    continue;
                }
                var industry = CapsuleerIndustry.Employer(world, miner, courier.CorpId) is not null
                    ? CapsuleerIndustry.MiningRecipient(world, catalog, courier.CorpId, destination, stock.TypeId, now)
                    : null;
                Offer candidate;
                if (industry is { Quantity: > 0 } request)
                {
                    candidate = new(stock.Id, miner, request.PilotId, Math.Min(available, request.Quantity), 2);
                }
                else
                {
                    // An empty neighboring depot may take one reserve. Existing inventory offsets open demand.
                    long stored = stocks
                        .Where(i => i.LocationId == destination && i.FlagId == (int)InventoryFlag.Hangar && i.TypeId == stock.TypeId)
                        .Sum(i => (long)i.Quantity);
                    int demand = world.StationPersonalOrders(destination, stock.TypeId)
                        .Where(o => o.Bid && o.Status == PersonalOrderStatus.Open && o.Expires > now && o.PilotId != miner)
                        .Select(o => o.Remaining)
                        .DefaultIfEmpty()
                        .Max();
                    if (stored > 0 && stored >= demand)
                    {
                        continue;
                    }
                    int quantity = demand > 0 ? (int)Math.Min(available, demand - stored) : available;
                    candidate = new(stock.Id, miner, miner, quantity, demand > 0 ? 1 : 0);
                }
                if (
                    best is null
                    || candidate.Priority > best.Priority
                    || candidate.Priority == best.Priority
                        && (candidate.Quantity > best.Quantity || candidate.Quantity == best.Quantity && candidate.ItemId < best.ItemId)
                )
                {
                    best = candidate;
                }
            }
        }
        if (best is null || items.Find(best.ItemId) is not { } source || source.Quantity < best.Quantity)
        {
            return null;
        }

        source.Quantity -= best.Quantity;
        var cargo = world.Add(new OwnedItem
        {
            Id = world.NextItemId(),
            LocationId = courier.ShipId,
            OwnerId = courier.PilotId,
            FlagId = (int)InventoryFlag.Cargo,
            TypeId = source.TypeId,
            Quantity = best.Quantity,
        }).Entity;
        world.SaveChanges();
        return new(sequence, destination, [new(cargo.Id, cargo.TypeId, cargo.Quantity)])
        {
            MiningCargo = new(best.MinerId, courier.StationId, best.RecipientId),
        };
    }

    internal static bool Unload(WorldAction world, long pilot, long ship, int station, FreightManifest freight, bool returned)
    {
        if (
            freight.MiningCargo is not { } cargo
            || station != (returned ? cargo.OriginStation : freight.Destination)
            || world.Pilots.Find(pilot)?.ActiveShipId != ship
            || world.Ships.Find(ship)?.DockedLocationId != station
            || world.Positions.Find(ship) is not null
            || freight.Stacks is not [var stack]
            || world.Set<OwnedItem>().Find(stack.ItemId) is not { Quantity: > 0 } item
            || item.OwnerId != pilot
            || item.LocationId != ship
            || item.FlagId != (int)InventoryFlag.Cargo
            || item.TypeId != stack.TypeId
            || stack.Quantity <= 0
        )
        {
            return false;
        }
        long recipient = world.PilotExists(cargo.MinerId) ? cargo.MinerId : pilot;
        if (
            !returned
            && recipient == cargo.MinerId
            && cargo.RecipientId != cargo.MinerId
            && world.Pilots.Find(cargo.MinerId) is { } miner
            && CapsuleerIndustry.Employer(world, miner.Id, miner.CorporationId) is not null
            && CapsuleerIndustry.Employer(world, cargo.RecipientId, miner.CorporationId) is not null
        )
        {
            recipient = cargo.RecipientId;
        }

        // Move the original cargo identity. A replay or a wreck cannot deliver the same item twice.
        if (item.Quantity > stack.Quantity)
        {
            world.Add(new OwnedItem
            {
                Id = world.NextItemId(),
                OwnerId = pilot,
                LocationId = ship,
                FlagId = (int)InventoryFlag.Cargo,
                TypeId = item.TypeId,
                Quantity = item.Quantity - stack.Quantity,
            });
            item.Quantity = stack.Quantity;
        }
        item.OwnerId = recipient;
        item.LocationId = station;
        item.FlagId = (int)InventoryFlag.Hangar;
        world.SaveChanges();
        return true;
    }
}
