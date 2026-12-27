using Eden.Data.World.Market;
using Eden.Gameplay.Market;
using Eden.Server;
using Eden.World.Catalog;
using Eden.World.Market;
using Eden.World.Runtime;
using Eden.World.Runtime.Economy;
using Eden.World.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eden.Protocol.Tests.Market;

public sealed class JitaStockTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyStockSurvivesRestartAndStationReconciliation(bool resident)
    {
        using TestWorld fixture = new();
        WorldDatabase database = new(fixture.Path);
        using (CatalogDbContext catalog = new(database.CatalogPath, writable: true))
        {
            catalog.Database.ExecuteSqlRaw(
                """INSERT OR REPLACE INTO SourceRecord VALUES ('client/stationoperations','14','{{"services":[7]}}')"""
            );
        }
        long now = DateTime.UtcNow.ToFileTimeUtc();
        using (WorldActionScope scope = new(database, TransactionParticipants.None))
        {
            var world = scope.World;
            world.Set<SavedWorldEconomy>().Find(WorldEconomySettings.SingletonId)!.TestingMarket = false;
            JitaMarketStock.Save(world, new() { [3651] = 1 });
            world.Add(Order(3651));
            world.Add(Order(3651, bid: true));
            world.Add(Order(3651, station: JitaMarketStock.StationId + 1));
            world.Add(Order(3638, issued: now));
            world.SaveChanges();
            scope.Commit();
        }

        long id = 0;
        long issued = 0;
        for (int pass = 0; pass < 2; pass++)
        {
            WorldInitialization.Initialize(database);
            using (WorldDbContext startup = new(database.Path))
            {
                var asks = startup.Set<NpcMarketOrder>().Where(o => o.TypeId == 3651 && !o.Bid && o.StationId == JitaMarketStock.StationId);
                var ask = Assert.Single(asks);
                Assert.True(ask.Issued > 0);
                Assert.Equal(startup.Set<SavedWorldEconomy>().Single().InstitutionalStock, ask.Remaining);
                Assert.Equal(12345, ask.PriceCents);
                if (pass == 0)
                {
                    id = ask.Id;
                    issued = ask.Issued;
                }
                Assert.Equal(id, ask.Id);
                Assert.Equal(issued, ask.Issued);
                Assert.All(startup.Set<NpcMarketOrder>().Where(o => o.TypeId == 3651 && o.Id != id), o => Assert.Equal(0, o.Issued));
            }
            if (resident)
            {
                using var services = ServerServices.Build(database, TimeProvider.System, liveWorld: true);
                var market = services.GetRequiredService<IPilotMarket>();
                var pilot = fixture.Store.FindPilot(1000001)!;
                var asks = market.BestAsks(pilot.PilotId, MarketScope.Station);
                Assert.Contains(asks, o => o.TypeId == 3651 && o.PriceCents == 12345);
                await services.GetRequiredService<LiveWorld>().FlushAsync();
            }
            else
            {
                using WorldDbContext sql = new(database.Path);
                using CatalogDbContext catalog = new(database.CatalogPath);
                var market = new PilotMarketStore(database, TimeProvider.System, new MarketChangeSignal());
                var asks = market.SupplyOrders(sql, catalog, JitaMarketStock.StationId, [3651]);
                Assert.Contains(asks, o => o.TypeId == 3651 && o.PriceCents == 12345);
            }
            using WorldDbContext saved = new(database.Path);
            Assert.Equal(issued, saved.Set<NpcMarketOrder>().Single(o => o.Id == id).Issued);
            Assert.Equal(0, saved.Set<NpcMarketOrder>().Single(o => o.TypeId == 3638 && o.Kind == NpcMarketKind.Institutional).Issued);
        }
    }

    private static NpcMarketOrder Order(int type, bool bid = false, int station = JitaMarketStock.StationId, long issued = 0) =>
        new()
        {
            Kind = NpcMarketKind.Institutional,
            StationId = station,
            SystemId = 30000142,
            RegionId = 10000002,
            OwnerId = 1000035,
            TypeId = type,
            PriceCents = 12345,
            Entered = 1000,
            Remaining = issued == 0 ? 0 : 1000,
            Issued = issued,
            Bid = bid,
        };
}
