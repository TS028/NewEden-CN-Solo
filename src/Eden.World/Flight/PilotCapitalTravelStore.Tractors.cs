using Eden.Data.Catalog;
using Eden.Data.World.Characters;
using Eden.Data.World.Flight;
using Eden.Data.World.Inventory;
using Eden.Data.World.Loot;
using Eden.Gameplay.Agents;
using Eden.Gameplay.Docking;
using Eden.Gameplay.Dogma;
using Eden.Gameplay.Flight;
using Eden.Gameplay.Inventory;
using Eden.Gameplay.Loot;
using Eden.World.Catalog;
using Eden.World.Combat;
using Eden.World.Fittings;
using Eden.World.Inventory;
using Eden.World.Loot;
using Eden.World.Runtime;
using Eden.World.Runtime.Economy;
using Eden.World.Storage;

namespace Eden.World.Flight;

internal sealed partial class PilotCapitalTravelStore
{
    private sealed record TractorProfile(double Range, double Stop, double Velocity, long Cycle, double Capacity, double Access);

    private static readonly CatalogDefinition<TractorProfile> s_tractorProfiles = new("mobile-tractor", LoadTractorProfile);

    private static TractorProfile LoadTractorProfile(CatalogDbContext catalog, int typeId)
    {
        var type = catalog.RequireItem(typeId);
        var components = catalog.Require(CatalogData.Client.Spacecomponentsbytype, (long)typeId);
        double Read(string component, string key) =>
            components.GetValueOrDefault(component)?.GetValueOrDefault(key) switch
            {
                ClientSpacecomponentsbytypeValueValueChoiceLong value => value.Value,
                ClientSpacecomponentsbytypeValueValueChoiceDouble value => value.Value,
                _ => 0,
            };
        double seconds = Read("autoTractorBeam", "cycleTimeSeconds");
        double range = Read("autoTractorBeam", "maxRange");
        double stop = Read("autoTractorBeam", "minRange");
        double speed = catalog.FittingAttributes(typeId).GetValueOrDefault(DogmaAttributeId.MaxTractorVelocity);
        double access = Read("cargoBay", "accessRange");
        if (
            type.GroupId != MobileTractorRules.GroupId
            || type.Capacity is not > 0
            || !(range > stop && stop > 0 && speed > 0)
            || !(seconds >= 1 && seconds == Read("autoLooter", "cycleTimeSeconds") && access >= stop)
            || !components.ContainsKey("scoop")
        )
        {
            throw new InvalidDataException("The mobile tractor unit has an incomplete catalog profile.");
        }
        return new(range, stop, speed, checked((long)(seconds * TimeSpan.TicksPerSecond)), (double)type.Capacity, access);
    }

    internal static SavedCynoDeployable? Tractor(WorldAction world, long id) =>
        world.Set<SavedCynoDeployable>().Find(id) is { } row && MobileTractorRules.Supports(row.TypeId) ? row : null;

    public bool IsTractorUnit(long itemId) =>
        LiveWorld.Find(database.Path) is { Economy: var economy }
        && economy.MayHaveTractors
        && (economy.IsLoaded ? economy.Peek<SavedCynoDeployable>(itemId) : economy.Inspect(world => Tractor(world, itemId))) is { } row
        && MobileTractorRules.Supports(row.TypeId);

    private static Pilot RequireTractorAccess(
        WorldAction world,
        CatalogDbContext catalog,
        long pilotId,
        SavedCynoDeployable unit,
        long now,
        bool scoop = false
    )
    {
        var pilot = world.Pilots.Find(pilotId);
        if (
            unit.PilotId != pilotId
            || unit.ExpiresAt <= now
            || !scoop && unit.OnlineAt > now
            || pilot?.ActiveShip.Position is not { } point
            || pilot.ActiveShip.OwnerId != pilotId
            || CrimewatchPersistence.System(catalog, pilot.ActiveShip) != unit.SystemId
        )
        {
            throw new InvalidDataException("Choose your own available tractor unit in this solar system.");
        }
        world.RequireUncloaked(pilot.ActiveShipId);
        double radii = (catalog.RequireItem(pilot.ActiveShip.TypeId).Radius ?? 0) + (catalog.RequireItem(unit.TypeId).Radius ?? 0);
        double range = catalog.Definition(s_tractorProfiles, unit.TypeId).Access;
        if (MobilePosition(unit).DistanceTo(new(point.X, point.Y, point.Z)) > range + radii)
        {
            throw new InvalidDataException("Approach your tractor unit before accessing it.");
        }
        return pilot;
    }

    internal static WreckInventory ReadTractor(
        WorldAction world,
        CatalogDbContext catalog,
        long pilotId,
        SavedCynoDeployable unit,
        long now
    )
    {
        RequireTractorAccess(world, catalog, pilotId, unit, now);
        var type = catalog.RequireItem(unit.TypeId);
        var item = new InventoryItem(
            unit.Id,
            type.Id,
            pilotId,
            unit.SystemId,
            (int)InventoryFlag.None,
            1,
            type.GroupId,
            type.CategoryId,
            PilotInventoryStore.Volume(catalog, type.Id),
            Singleton: true
        );
        return new(
            item,
            PilotInventoryStore.List(world, catalog, pilotId, unit.Id),
            catalog.Definition(s_tractorProfiles, unit.TypeId).Capacity
        );
    }

    internal static IReadOnlyList<InventoryChange> TakeTractor(
        WorldAction world,
        CatalogDbContext catalog,
        long pilotId,
        long shipId,
        SavedCynoDeployable unit,
        IReadOnlyList<long> itemIds,
        int? quantity,
        InventoryFlag hold,
        long now
    )
    {
        var pilot = RequireTractorAccess(world, catalog, pilotId, unit, now);
        var changes = SpaceLootTransfer.Take(world, catalog, pilot, shipId, unit.Id, itemIds, quantity, hold);
        unit.ExpiresAt = checked(now + catalog.Definition(s_mobileProfiles, unit.TypeId).Lifetime);
        return changes;
    }

    public InventoryChange ScoopTractor(long pilotId, long shipId, long itemId, InventoryFlag hold)
    {
        using var world = Live.Economy.Begin(new(pilots: [pilotId], ships: [shipId]));
        using CatalogDbContext catalog = new(database.CatalogPath);
        long now = Now;
        var pilot = ActivePilot(world, pilotId, shipId);
        var unit = Tractor(world, itemId) ?? throw new InvalidDataException("Choose a deployed tractor unit.");
        RequireTractorAccess(world, catalog, pilotId, unit, now, scoop: true);
        RequireReady(world, catalog, pilot, now, allowSkyhookRaidLink: true);
        var item = new OwnedItem
        {
            Id = itemId,
            TypeId = unit.TypeId,
            OwnerId = pilotId,
            LocationId = shipId,
            FlagId = (int)hold,
            Quantity = 1,
            Singleton = true,
        };
        var inventory = PilotInventoryStore.Read(catalog, item);
        if (
            hold is not (InventoryFlag.Cargo or InventoryFlag.FleetHangar)
            || ShipHoldRules.Definition((int)hold)?.Allows(inventory) != true
            || world.Set<OwnedItem>().Find(itemId) is not null
        )
        {
            throw new InvalidDataException("Choose your ship's cargo or fleet hangar for this tractor unit.");
        }
        double used = InventoryPersistence.UsedVolume(world, catalog, pilotId, shipId, (int)hold);
        double capacity = PilotInventoryStore.HoldCapacity(world, catalog, pilotId, shipId, (int)hold);
        ItemSpawnRules.CheckCapacity(inventory.Volume, 1, used, capacity);
        ReleaseTractorCargo(world, unit, now, destroyed: false);
        world.Remove(unit);
        world.Add(item);
        world.Commit();
        return new(inventory, null);
    }

    private static void ReleaseTractorCargo(WorldAction world, SavedCynoDeployable unit, long now, bool destroyed)
    {
        SavedJetcan? can = null;
        foreach (var item in world.Filter<OwnedItem>(item => item.LocationId == unit.Id).ToArray())
        {
            // Build 3662168 cargoBay.lootDropPercentage is 50 for all five units. Scooping preserves every stack.
            if (destroyed && Random.Shared.Next(2) == 0)
            {
                world.Remove(item);
                continue;
            }
            can ??= JetcanStore.Create(
                world,
                world.Pilots.Find(unit.PilotId)!,
                unit.SystemId,
                MobilePosition(unit),
                checked(now + JetcanRules.Lifetime),
                abandoned: false
            );
            item.LocationId = can.Id;
            item.FlagId = (int)InventoryFlag.None;
        }
    }

    internal void AdvanceTractors(long now)
    {
        if (LiveWorld.Find(database.Path) is not { Economy: var economy } live || !economy.MayHaveTractors)
        {
            return;
        }
        var due = economy.Inspect(world =>
            world
                .Filter<SavedCynoDeployable>(row => MobileTractorRules.Types.Contains(row.TypeId))
                .AsEnumerable()
                .Where(row => row.NextDecloakPingAt <= now || row.ExpiresAt <= now)
                .OrderBy(row => row.Id)
                .Select(row => (row.Id, row.PilotId, row.SystemId))
                .ToArray()
        );
        if (due.Length == 0)
        {
            return;
        }
        using CatalogDbContext catalog = new(database.CatalogPath);
        HashSet<long> moved = [];
        foreach (var entry in due)
        {
            using var world = economy.Begin(new(pilots: [entry.PilotId], systems: [entry.SystemId]));
            if (Tractor(world, entry.Id) is not { } unit)
            {
                continue;
            }
            if (unit.ExpiresAt <= now)
            {
                foreach (var cargo in world.Filter<OwnedItem>(item => item.LocationId == unit.Id).ToArray())
                {
                    world.Remove(cargo);
                }
                world.Remove(unit);
                world.Commit();
                continue;
            }
            if (unit.OnlineAt > now || unit.NextDecloakPingAt > now)
            {
                continue;
            }
            var profile = catalog.Definition(s_tractorProfiles, unit.TypeId);
            // Resume at the current cycle after a checkpoint. Never replay hours of unattended pulls.
            long elapsed = now - unit.OnlineAt;
            unit.NextDecloakPingAt = checked(now + profile.Cycle - elapsed % profile.Cycle);
            List<InventoryChange> changes = [];
            if (
                world.Pilots.Find(unit.PilotId) is { } pilot
                && pilot.ActiveShip.Position is not null
                && CrimewatchPersistence.System(catalog, pilot.ActiveShip) == unit.SystemId
                && presence.FindOnline(unit.SystemId, pilot.ActiveShipId) is not null
            )
            {
                TractorCycle(world, catalog, live, pilot, unit, profile, now, elapsed >= profile.Cycle, moved, changes);
            }
            world.Commit();
            if (changes.Count != 0)
            {
                inventoryEvents.Publish(entry.PilotId, changes);
            }
        }
    }

    private sealed record TractorTarget(long Id, SpacePosition Point, double Distance, WorldWreck? Wreck, SavedJetcan? Can);

    private void TractorCycle(
        WorldAction world,
        CatalogDbContext catalog,
        LiveWorld live,
        Pilot owner,
        SavedCynoDeployable unit,
        TractorProfile profile,
        long now,
        bool pull,
        HashSet<long> moved,
        List<InventoryChange> changes
    )
    {
        int system = unit.SystemId;
        var origin = MobilePosition(unit);
        TractorTarget? nearest = null;
        double free = profile.Capacity - InventoryPersistence.UsedVolume(world, catalog, owner.Id, unit.Id, (int)InventoryFlag.Cargo);

        void Consider(long id, SpacePosition point, LootRights rights, WorldWreck? wreck, SavedJetcan? can)
        {
            double distance = origin.DistanceTo(point);
            if (distance > profile.Range || moved.Contains(id) || !SpaceLootRights.CanTake(world, owner, system, rights, now, fleets))
            {
                return;
            }
            if (distance <= profile.Stop + 0.001)
            {
                Collect(id, can);
            }
            else if (pull && (nearest is null || distance < nearest.Distance || distance == nearest.Distance && id < nearest.Id))
            {
                nearest = new(id, point, distance, wreck, can);
            }
        }

        void Collect(long id, SavedJetcan? can)
        {
            var items = world.Filter<OwnedItem>(item => item.LocationId == id).OrderBy(item => item.Id).ToArray();
            foreach (var item in items)
            {
                if (item.Quantity <= 0 || item.Online || world.ContainedInventoryIds(item.Id).Count != 0)
                {
                    continue;
                }
                var before = PilotInventoryStore.Read(catalog, item);
                double volume = before.Volume;
                if (!double.IsFinite(volume) || volume < 0)
                {
                    continue;
                }
                int amount =
                    volume == 0
                        ? item.Quantity
                        : (int)Math.Clamp(Math.Floor((free + InventoryDefinitions.ResourceTolerance) / volume), 0, item.Quantity);
                if (amount <= 0 || item.Singleton && amount != item.Quantity)
                {
                    continue;
                }
                if (amount < item.Quantity)
                {
                    var split = InventoryPersistence.SplitTransfer(world, catalog, item, before, unit.Id, (int)InventoryFlag.Cargo, amount);
                    var portion = world.Set<OwnedItem>().Find(split[1].Item.Id)!;
                    portion.OwnerId = owner.Id;
                    changes.Add(split[0]);
                    changes.Add(new(PilotInventoryStore.Read(catalog, portion), null));
                }
                else
                {
                    item.OwnerId = owner.Id;
                    item.LocationId = unit.Id;
                    item.FlagId = (int)InventoryFlag.Cargo;
                    changes.Add(new(PilotInventoryStore.Read(catalog, item), before));
                }
                free -= amount * volume;
            }
            if (can is not null && items.Length > 0 && items.All(item => item.LocationId != id))
            {
                world.Remove(can);
            }
        }

        foreach (var wreck in world.Filter<WorldWreck>(wreck => wreck.SystemId == system && wreck.ExpiresAt > now).ToArray())
        {
            if (!MissionSalvageRules.IsWreck(wreck.Id) && live.Tractors.Position(wreck.Id) is null)
            {
                Consider(wreck.Id, new(wreck.X, wreck.Y, wreck.Z), new(wreck.OwnerId, wreck.CorporationId, wreck.Abandoned), wreck, null);
            }
        }
        foreach (var can in world.Filter<SavedJetcan>(can => can.SystemId == system && can.ExpiresAt > now).ToArray())
        {
            Consider(can.Id, new(can.X, can.Y, can.Z), new(can.OwnerId, can.CorporationId, can.Abandoned), null, can);
        }
        if (nearest is not { } target)
        {
            return;
        }
        moved.Add(target.Id);
        double remaining = Math.Max(profile.Stop, target.Distance - profile.Velocity * TimeSpan.FromTicks(profile.Cycle).TotalSeconds);
        var next = origin + (target.Point - origin) * (remaining / target.Distance);
        if (target.Wreck is { } w)
        {
            (w.X, w.Y, w.Z) = (next.X, next.Y, next.Z);
        }
        else if (target.Can is { } can)
        {
            (can.X, can.Y, can.Z) = (next.X, next.Y, next.Z);
        }
        if (remaining <= profile.Stop)
        {
            Collect(target.Id, target.Can);
        }
    }
}
