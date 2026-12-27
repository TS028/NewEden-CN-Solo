using System.Text.Json;
using Eden.Data.World.Capsuleers;
using Eden.Data.World.Inventory;
using Eden.Gameplay.Capsuleers;
using Eden.Gameplay.Flight;
using Eden.Gameplay.Inventory;
using Eden.Server;
using Eden.Server.Maintenance;
using Eden.World.Capsuleers;
using Eden.World.Catalog;
using Eden.World.Docking;
using Eden.World.Runtime;
using Eden.World.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eden.Protocol.Tests.Capsuleers;

public sealed class CapsuleerMiningFreightTests
{
    private const int Source = 60015157;
    private const int Destination = 60003760;
    private const int Home = 30000141;
    private const int Neighbor = 30000142;
    private const int Ore = 1230;
    private const int Stock = 1000;

    private static WorldDatabase Prepare(CapsuleerHaulerTests.Fixture fixture, out long miner)
    {
        using (CatalogDbContext catalog = new(fixture.Database.CatalogPath, writable: true))
        {
            catalog.Database.ExecuteSqlRaw(
                """
                INSERT OR REPLACE INTO SourceRecord(Dataset,Key,Data) VALUES
                    ('client/solarsystemcontent','30000141',json_object('security',-0.5)),
                    ('client/solarsystemcontent','30000142',json_object('security',-0.3));
                """
            );
        }
        using (WorldDbContext setup = new(fixture.Database.Path))
        {
            miner = setup.Set<SavedCapsuleerAgent>().Single(a => a.Career == CapsuleerCareer.Mining).PilotId;
        }
        fixture.AddStock(miner, Stock);
        return new(fixture.Database.Path);
    }

    [Fact]
    public async Task NullsecMinerStockCrossesOneGateWithOneDeliveryAndOneOwner()
    {
        using CapsuleerHaulerTests.Fixture fixture = new(isolateRoute: true);
        var database = Prepare(fixture, out long miner);
        var founder = fixture.Founder();
        using var host = ServerServices.Build(database, fixture.Clock, liveWorld: true);
        using var home = host.GetRequiredService<IHumanPresence>().Select(90000001, Home);
        using var neighbor = host.GetRequiredService<IHumanPresence>().Select(90000002, Neighbor);
        var worker = host.GetRequiredService<CapsuleerMaintenance>();
        var live = host.GetRequiredService<LiveWorld>();
        var monitor = host.GetRequiredService<ICapsuleerDiagnostics>();
        FreightManifest? shipment = null;
        for (int i = 0; i < 1600; i++)
        {
            fixture.Clock.Seconds++;
            worker.Tick();
            if (live.HaulerCheckpoints.GetValueOrDefault(founder.PilotId)?.Work.Freight is { MiningCargo: not null } current)
            {
                shipment ??= current;
            }
            if (shipment is not null && monitor.ReadEcology().Events.Any(e =>
                e.PilotId == founder.PilotId && e.Kind == CapsuleerEventKind.Delivery && e.Shipment == shipment.Sequence))
            {
                break;
            }
        }
        Assert.NotNull(shipment);
        Assert.Equal(new MiningConsignment(miner, Source, miner), shipment.MiningCargo);
        Assert.Equal(Destination, shipment.Destination);
        var stack = Assert.Single(shipment.Stacks);
        Assert.Equal(Ore, stack.TypeId);
        Assert.InRange(stack.Quantity, 1, Stock / 2);
        var events = monitor.ReadEcology().Events.Where(e => e.PilotId == founder.PilotId && e.Shipment == shipment.Sequence);
        Assert.Single(events, e => e.Kind.HasFlag(CapsuleerEventKind.Gate) && e.SystemId == Neighbor);
        var delivery = Assert.Single(events, e => e.Kind == CapsuleerEventKind.Delivery && e.SystemId == Neighbor);
        Assert.Equal(CapsuleerDuty.MiningFreight, delivery.Duty);
        Assert.Equal(new CapsuleerCargoSummary(miner, miner, Source, Destination, Ore, stack.Quantity), delivery.MiningCargo);
        await live.FlushAsync();
        using WorldDbContext saved = new(database.Path);
        var delivered = saved.Set<OwnedItem>().Find(stack.ItemId)!;
        Assert.Equal((miner, (long)Destination, (int)InventoryFlag.Hangar, stack.Quantity),
            (delivered.OwnerId, delivered.LocationId, delivered.FlagId, delivered.Quantity));
    }

    [Fact]
    public void AbortedWreckedOrRolledBackShipmentCannotCreateASecondStack()
    {
        using CapsuleerHaulerTests.Fixture fixture = new(isolateRoute: true);
        var database = Prepare(fixture, out long miner);
        var founder = fixture.Founder();
        using var host = ServerServices.Build(database, fixture.Clock, liveWorld: true);
        using CatalogDbContext catalog = new(database.CatalogPath);
        var live = host.GetRequiredService<LiveWorld>();
        var pilot = host.GetRequiredService<SqliteWorld>().FindPilot(CapsuleerCommunityStore.MinerAccountId, founder.PilotId)!;
        FreightManifest manifest;
        using (var rollback = live.Economy.Begin())
        {
            Assert.NotNull(CapsuleerMiningFreight.Load(rollback, catalog, live, pilot, Destination, 1, fixture.Clock.Now));
        }
        using (var load = live.Economy.Begin())
        {
            var stocks = load.Filter<OwnedItem>(item => item.OwnerId == miner && item.LocationId == Source && item.TypeId == Ore);
            Assert.Equal(Stock, stocks.Sum(item => item.Quantity));
            manifest = Assert.IsType<FreightManifest>(
                CapsuleerMiningFreight.Load(load, catalog, live, pilot, Destination, 1, fixture.Clock.Now)
            );
            load.Commit();
        }
        var stacks = Assert.Single(manifest.Stacks);
        var saved = JsonSerializer.Serialize(manifest, CapsuleerCheckpointJson.Options);
        var restored = JsonSerializer.Deserialize<FreightManifest>(saved, CapsuleerCheckpointJson.Options)!;
        Assert.Equal(manifest.MiningCargo, restored.MiningCargo);
        Assert.Equal(stacks, Assert.Single(restored.Stacks));
        using (var interrupted = live.Economy.Begin())
        {
            CapsuleerFreight.Deliver(interrupted, pilot.PilotId, pilot.ShipId, Source, restored, () => Assert.Fail("Wrong port."));
            var item = interrupted.Set<OwnedItem>().Find(stacks.ItemId)!;
            Assert.Equal(pilot.ShipId, item.LocationId);
            Assert.True(CapsuleerMiningFreight.Unload(interrupted, pilot.PilotId, pilot.ShipId, Source, restored, returned: true));
            Assert.False(CapsuleerMiningFreight.Unload(interrupted, pilot.PilotId, pilot.ShipId, Source, restored, returned: true));
            interrupted.Commit();
        }
        using (var lost = live.Economy.Begin())
        {
            var stocks = lost.Filter<OwnedItem>(item => item.OwnerId == miner && item.LocationId == Source && item.TypeId == Ore);
            Assert.Equal(Stock, stocks.Sum(item => item.Quantity));
            var retry = Assert.IsType<FreightManifest>(
                CapsuleerMiningFreight.Load(lost, catalog, live, pilot, Destination, 2, fixture.Clock.Now)
            );
            var damaged = lost.Set<OwnedItem>().Find(Assert.Single(retry.Stacks).ItemId)!;
            damaged.Quantity = 0;
            lost.Remove(damaged);
            lost.SaveChanges();
            Assert.False(CapsuleerMiningFreight.Unload(lost, pilot.PilotId, pilot.ShipId, Source, retry, returned: true));
            lost.Commit();
        }
        using var check = live.Economy.Begin();
        var remaining = check.Filter<OwnedItem>(item => item.OwnerId == miner && item.LocationId == Source && item.TypeId == Ore);
        Assert.InRange(remaining.Sum(item => item.Quantity), 1, Stock - 1);
    }
}
