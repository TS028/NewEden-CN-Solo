using Eden.Data.World.Market;
using Eden.Gameplay.Market;
using Eden.Server.Administration;
using Eden.World.Market;
using Eden.World.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Eden.Protocol.Tests.Administration;

public sealed partial class AdministrationTests
{
    [Fact]
    public async Task JitaStockWithdrawalSurvivesRestartAndRestockReusesTheOriginalOrder()
    {
        await using Fixture fixture = new(liveWorld: false);
        var principal = fixture.Accounts.Authenticate("Corey", Password)!;
        using var scope = fixture.App.Services.CreateScope();
        var operations = scope.ServiceProvider.GetRequiredService<AdministrationOperations>();
        var database = new WorldDatabase(fixture.World.Path);
        using (WorldDbContext initial = new(database.Path))
        {
            initial.Set<SavedWorldEconomy>().Single().TestingMarket = false;
            initial.SaveChanges();
        }
        await operations.StockJitaFourFourMarket(principal, "fixed", 125m, 1000, false);
        long id;
        using (WorldDbContext stocked = new(database.Path))
        {
            var ask = stocked.Set<NpcMarketOrder>().Single(o => o.TypeId == 3651 && o.Kind == NpcMarketKind.Institutional && !o.Bid);
            id = ask.Id;
            Assert.Equal(12500, ask.PriceCents);
            Assert.True(JitaMarketStock.Read(stocked)!.ContainsKey(3651));
            stocked.Add(new NpcMarketOrder
            {
                StationId = ask.StationId,
                SystemId = ask.SystemId,
                RegionId = ask.RegionId,
                OwnerId = ask.OwnerId,
                TypeId = ask.TypeId,
                Kind = NpcMarketKind.Regional,
                PriceCents = 200,
                Remaining = 8,
                Entered = 8,
                Issued = ask.Issued,
            });
            stocked.SaveChanges();
        }
        await operations.ClearGmJitaMarketOrders(principal);
        WorldInitialization.Initialize(database);
        using (WorldDbContext cleared = new(database.Path))
        {
            Assert.Null(JitaMarketStock.Read(cleared));
            var retired = cleared.Set<NpcMarketOrder>().Single(o => o.Id == id);
            Assert.Equal(0, retired.Issued);
            Assert.Equal(0, retired.Remaining);
            Assert.Equal(8, cleared.Set<NpcMarketOrder>().Single(o => o.TypeId == 3651 && o.Kind == NpcMarketKind.Regional).Remaining);
        }
        await operations.StockJitaFourFourMarket(principal, "fixed", 130m, 1000, false);
        await operations.StockJitaFourFourMarket(principal, "fixed", 250m, 1000, false);
        using WorldDbContext restored = new(database.Path);
        var original = restored.Set<NpcMarketOrder>().Single(o => o.TypeId == 3651 && o.Kind == NpcMarketKind.Institutional && !o.Bid);
        Assert.Equal(id, original.Id);
        Assert.Equal(13000, original.PriceCents);
        Assert.True(original.Issued > 0);
        Assert.True(JitaMarketStock.Read(restored)!.ContainsKey(3651));
    }
}
