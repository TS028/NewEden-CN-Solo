using Eden.Data.Catalog;
using Eden.Data.World.Characters;
using Eden.Data.World.Inventory;
using Eden.Gameplay.Capsuleers;
using Eden.Gameplay.Inventory;
using Eden.World.Catalog;
using Eden.World.Reprocessing;
using Eden.World.Runtime;
using Eden.World.Runtime.Economy;

namespace Eden.World.Capsuleers;

internal sealed partial class CapsuleerIndustry
{
    // Only inspect already resident workers. Looking for a buyer must never resume a distant factory.
    internal static (long PilotId, int Quantity)? MiningRecipient(
        EconomyTransaction world,
        CatalogDbContext catalog,
        int corporationId,
        int destination,
        int typeId,
        long now
    )
    {
        var policy = world.Settings.Capsuleers.IndustryRoutine;
        if (
            !policy.FactoryMaterialSupply
            || !policy.Reprocessing
            || LiveWorld.Find(world.WorldPath) is not { } live
            || catalog.Definitions.Items.GetValueOrDefault(typeId)?.CategoryId != (int)InventoryCategory.Asteroid
            || catalog.Definitions.Find(CatalogData.Client.Types, (long)typeId)?.PortionSize is not long portion
            || portion is <= 0 or > int.MaxValue
            || catalog.Definitions.Find(CatalogData.Client.Typematerials, (long)typeId)?.Materials is not { Length: > 0 } yields
            || !PilotReprocessingStore.SupportsNpcReprocessing(catalog, destination)
        )
        {
            return null;
        }

        var members = world.Filter<Pilot>(p => p.CorporationId == corporationId).OrderBy(p => p.Id).ToArray();
        foreach (var producer in members)
        {
            long id = producer.Id;
            var resident = live.MinerCheckpoints.GetValueOrDefault(id)?.Work.FactorySupply
                ?? live.HaulerCheckpoints.GetValueOrDefault(id)?.Work.FactorySupply;
            if (
                resident?.StationId != destination
                || CurrentFactoryRequest(world, live, id, corporationId, now) is not { } request
                || request.StationId != destination
                || request.Refinery is not null
                || request.MoonSupply is not null
                || request.ResearchDatacores
                || request.Mercoxit
            )
            {
                continue;
            }

            var hangar = Hangar(world, id, destination).Where(item => !item.Singleton).ToLookup(item => item.TypeId);
            long held = hangar[typeId].Sum(item => (long)item.Quantity);
            bool assigned = false;
            foreach (var member in members)
            {
                var flight = live.HaulerCheckpoints.GetValueOrDefault(member.Id)?.Work;
                if (flight is null || flight.ShipId != member.ActiveShipId)
                {
                    continue;
                }
                if (flight.CorporationSupply?.FactorySupply?.ManufacturerId == id)
                {
                    assigned = true;
                    break;
                }
                if (
                    flight.Freight is { MiningCargo: { } consignment } cargo
                    && cargo.Destination == destination
                    && consignment.RecipientId == id
                )
                {
                    foreach (var stack in cargo.Stacks)
                    {
                        if (
                            stack.TypeId == typeId
                            && world.Set<OwnedItem>().Find(stack.ItemId) is { Quantity: > 0, FlagId: (int)InventoryFlag.Cargo } actual
                            && actual.TypeId == typeId
                            && actual.OwnerId == member.Id
                            && actual.LocationId == flight.ShipId
                        )
                        {
                            held += Math.Min(stack.Quantity, actual.Quantity);
                        }
                    }
                }
            }
            if (assigned)
            {
                continue;
            }

            var inputs = request.Materials.Select(need =>
            {
                long available = hangar[need.TypeId].Sum(item => (long)item.Quantity);
                long missing = Math.Clamp(Math.Min(need.RequiredQuantity, need.HangarTarget) - available, 0, need.PlannedUnits);
                long yield = yields.Where(output => output.MaterialTypeID == need.TypeId).Sum(output => output.Quantity ?? 0);
                return (Required: missing, OnHand: 0L, YieldPerPortion: yield);
            }).Where(item => item.Required > 0 && item.YieldPerPortion > 0).ToArray();
            if (inputs.Length == 0)
            {
                continue;
            }
            double efficiency = PilotReprocessingStore.FactoryOreEfficiency(world, catalog, id, destination, typeId, now);
            int quantity = CapsuleerSupplyDemand.OreUnits((int)portion, efficiency, held, inputs);
            if (quantity > 0)
            {
                return (id, quantity);
            }
        }
        return null;
    }
}
