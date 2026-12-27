using Eden.Data.World.Capsuleers;
using Eden.Data.World.Corporations;
using Eden.Data.World.Inventory;
using Eden.Data.World.Market;
using Eden.Gameplay.Capsuleers;
using Eden.Gameplay.Combat;
using Eden.Gameplay.Corporations;
using Eden.Gameplay.Flight;
using Eden.Gameplay.Inventory;
using Eden.Gameplay.Market;
using Eden.Gameplay.Ships;
using Eden.Protocol.Tests.Fixtures;
using Eden.Server;
using Eden.World.Capsuleers;
using Eden.World.Catalog;
using Eden.World.Corporations;
using Eden.World.Docking;
using Eden.World.Runtime;
using Eden.World.Storage;
using Microsoft.Extensions.DependencyInjection;
using Ammo = Eden.Gameplay.Capsuleers.CapsuleerAmmunitionSupplyRules;

namespace Eden.Protocol.Tests.Capsuleers;

public sealed partial class CapsuleerAmmunitionSupplyTests
{
    [Fact]
    public void EcologyOreOrdersUseOneBatchForAllProductsAndRespectStock()
    {
        (long Required, long OnHand, long YieldPerPortion)[] needs = [(135, 0, 150), (105, 0, 110)];
        Assert.Equal(200, CapsuleerSupplyDemand.OreUnits(100, 0.5, 0, needs));
        Assert.Equal(100, CapsuleerSupplyDemand.OreUnits(100, 0.5, 100, needs));
        Assert.Equal(0, CapsuleerSupplyDemand.OreUnits(100, 0.5, 200, needs));
        Assert.Equal(0, CapsuleerSupplyDemand.OreUnits(100, 0, 0, needs));
        Assert.Equal(0, CapsuleerSupplyDemand.OreUnits(100, 0.5, 0, [(135, 135, 150), (90, 0, 0)]));
    }

    [Fact]
    public void EcologyMiningRecipientRejectsOtherCorporationsAndCountsOnlyRealInboundOre()
    {
        using CapsuleerHaulerTests.Fixture fixture = new(legacyFounders: false, isolateRoute: true);
        CapsuleerCorporationTests.PrepareExistingSave(fixture);
        PrepareCatalog(fixture);
        UseLocalOrders(fixture);
        WorldInitialization.Initialize(fixture.Database, fixture.Clock);
        using var host = ServerServices.Build(fixture.Database, fixture.Clock, liveWorld: true);
        var live = host.GetRequiredService<LiveWorld>();
        using CatalogDbContext catalog = new(fixture.Database.CatalogPath);
        using var world = live.Economy.Begin();
        var agents = world.Set<SavedCapsuleerAgent>().OrderBy(agent => agent.PilotId).ToArray();
        long miner = agents.Single(agent => agent.Career == CapsuleerCareer.Mining).PilotId;
        long hauler = agents.First(agent => agent.Career == CapsuleerCareer.Hauling).PilotId;
        var worker = world.Pilots.Find(miner)!;
        worker.ActiveShip.StationId = FactoryStation;
        int corporation = Charter(world, catalog, miner, "Ore Works", "OREW", fixture.Clock.Now);
        var courier = world.Pilots.Find(hauler)!;
        CorporationMembershipStore.Move(world, courier, corporation, fixture.Clock.Now);
        var frame = new NavigationState().Capture();
        var plan = new MinerProgress(MinerActivity.Docked, 0, 0, 0, 0, 0, 0, frame, worker.ActiveShipId)
        {
            FactorySupply = new(corporation, FactoryStation, null, [new(Tritanium, 135, 135, 135, 10), new(Pyerite, 105, 105, 105, 10)]),
        };
        live.MinerCheckpoints[miner] = new(miner, plan);
        Assert.Null(CapsuleerIndustry.MiningRecipient(world, catalog, corporation + 1, FactoryStation, Ore, fixture.Clock.Now));
        Assert.Null(CapsuleerIndustry.MiningRecipient(world, catalog, corporation, Depot, Ore, fixture.Clock.Now));
        var initial = Recipient();
        Assert.NotNull(initial);
        Assert.Equal(miner, initial.Value.PilotId);
        Assert.Equal(200, initial.Value.Quantity);
        AddStock(world, miner, FactoryStation, Ore, 100);
        Assert.Equal(100, Recipient()?.Quantity);
        // The founder may already have ore of the same type. Only the manifest's actual stack counts.
        var cargo = world.Add(
            new OwnedItem
            {
                Id = world.NextItemId(),
                OwnerId = hauler,
                LocationId = courier.ActiveShipId,
                TypeId = Ore,
                Quantity = 100,
                FlagId = (int)InventoryFlag.Cargo,
            }
        ).Entity;
        var trip = new HaulerProgress(HaulerActivity.Flying, 0, 0, courier.ActiveShipId, FactoryStation, 0, frame)
        {
            Freight = new(1, FactoryStation, [new(cargo.Id, Ore, 100)]) { MiningCargo = new(miner, Depot, miner) },
        };
        live.HaulerCheckpoints[hauler] = new(hauler, trip);
        Assert.Null(Recipient());
        world.Remove(cargo);
        Assert.Equal(100, Recipient()?.Quantity);
        AddStock(world, miner, FactoryStation, Tritanium, 135);
        AddStock(world, miner, FactoryStation, Pyerite, 105);
        Assert.Null(Recipient());

        (long PilotId, int Quantity)? Recipient() =>
            CapsuleerIndustry.MiningRecipient(world, catalog, corporation, FactoryStation, Ore, fixture.Clock.Now);
    }

    [Fact]
    public void EcologyRegionalCourierUsesLocalSellStockAndRechecksDemandBeforeSpending()
    {
        const int gun = (int)CombatWeaponType.GatlingRailgun75mm;
        const int high = (int)InventoryFlag.HighSlot0;
        using CapsuleerHaulerTests.Fixture fixture = new(legacyFounders: false, isolateRoute: true);
        CapsuleerCorporationTests.PrepareExistingSave(fixture);
        PassiveCatalogFixture.LoadStarterProduction(fixture.Database.CatalogPath);
        PrepareCatalog(fixture);
        PassiveCatalogFixture.LoadUtilityHulls(fixture.Database.CatalogPath, new HashSet<int> { (int)FreightHull.Tayra });
        UseLocalOrders(fixture);
        WorldInitialization.Initialize(fixture.Database, fixture.Clock);
        using var host = ServerServices.Build(fixture.Database, fixture.Clock, liveWorld: true);
        var live = host.GetRequiredService<LiveWorld>();
        using CatalogDbContext catalog = new(fixture.Database.CatalogPath);
        Assert.Equal(catalog.RequireStation(Depot).RegionId, catalog.RequireStation(FactoryStation).RegionId);
        long courier;
        int buyer;
        long listing;
        using (var setup = live.Economy.Begin())
        {
            setup.Set<SavedWorldEconomy>().Find(WorldEconomySettings.SingletonId)!.TestingMarket = false;
            var carriers = setup.Set<SavedCapsuleerAgent>()
                .Where(a => a.Career == CapsuleerCareer.Hauling)
                .OrderBy(a => a.PilotId)
                .ToArray();
            courier = carriers[0].PilotId;
            long patrol = carriers[1].PilotId;
            setup.Pilots.Find(courier)!.ActiveShip.StationId = Depot;
            setup.Pilots.Find(courier)!.ActiveShip.TypeId = (int)FreightHull.Tayra;
            var escort = setup.Pilots.Find(patrol)!;
            escort.ActiveShip.StationId = Depot;
            buyer = Charter(setup, catalog, courier, "Local Patrol", "LPAT", fixture.Clock.Now);
            CorporationMembershipStore.Move(setup, escort, buyer, fixture.Clock.Now);
            setup.RemoveRange(setup.Filter<OwnedItem>(item => item.OwnerId == patrol).ToArray());
            TrafficFitting.Apply(
                setup,
                catalog,
                patrol,
                escort.ActiveShipId,
                TrafficSnapshotTests.Profile() with
                {
                    HullTypeId = (int)TechOneHullType.Merlin,
                    Equipment =
                    [
                        new(gun, high, 1),
                        new(Ammo.ChargeType, high, 200),
                        new(gun, high + 1, 1),
                        new(Ammo.ChargeType, high + 1, 200),
                    ],
                },
                fixture.Clock.Now
            );
            setup.Set<SavedCorporation>().Find(buyer)!.BalanceCents = 100_000_000L * MarketDefinitions.CentsPerIsk;
            setup.Pilots.Find(Customer)!.ActiveShip.StationId = FactoryStation;
            setup.Add(new PilotWallet { PilotId = Customer, Cents = 10 * PersonalMarketRules.MinimumBrokerFeeCents });
            AddStock(setup, Customer, FactoryStation, gun, 1);
            listing = setup.Filter<OwnedItem>(item => item.OwnerId == Customer)
                .Single(item => item.TypeId == gun && item.LocationId == FactoryStation).Id;
            setup.Commit();
        }
        host.GetRequiredService<IPersonalMarket>().PlaceSell(Customer, [new(listing, FactoryStation, gun, 100, 1)], 1);
        using var world = live.Economy.Begin();
        var industry = host.GetRequiredService<CapsuleerIndustry>();
        var corporation = world.Set<SavedCorporation>().Find(buyer)!;
        var ships = host.GetRequiredService<SqliteWorld>();
        var ship = ships.FindPilot(world, -1, courier)!;
        var plan = industry.PlanRegionalStock(world, catalog, live, ship, new HashSet<int>(), fixture.Clock.Now);
        Assert.NotNull(plan);
        var trip = Assert.IsType<RegionalStockTrip>(plan.Run.RegionalStock);
        Assert.Equal(FactoryStation, trip.Supplier);
        Assert.Equal(new MarketPurchase(gun, 100, 1), Assert.Single(trip.Purchases));

        AddStock(world, buyer, Depot, gun, 2);
        world.Filter<OwnedItem>(item => item.OwnerId == buyer).Single().FlagId = CorporationStorageRules.MarketDeliveriesFlag;
        Assert.Null(industry.PlanRegionalStock(world, catalog, live, ship, new HashSet<int>(), fixture.Clock.Now));
        long balance = corporation.BalanceCents;
        world.Pilots.Find(courier)!.ActiveShip.StationId = FactoryStation;
        var docked = ships.FindPilot(world, -1, courier)!;
        Assert.Empty(industry.PlaceRegionalStockBids(world, catalog, docked, corporation, trip, fixture.Clock.Now));
        Assert.Equal(balance, corporation.BalanceCents);
        Assert.Empty(world.Filter<SavedPersonalOrder>(order => order.CorporationId == buyer));
    }
}
