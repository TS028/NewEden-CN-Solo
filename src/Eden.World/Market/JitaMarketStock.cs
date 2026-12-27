using System.Text.Json;
using Eden.Data.World.Market;
using Eden.Gameplay.Market;
using Eden.World.Catalog;
using Eden.World.Inventory;
using Eden.World.Runtime.Economy;
using Eden.World.Storage;
using Microsoft.EntityFrameworkCore;

namespace Eden.World.Market;

internal static class JitaMarketStock
{
    internal const int StationId = 60003760;
    private const long ManifestId = -2;
    private const string ManifestName = "jita_full_market";

    internal static Dictionary<int, double>? Read(WorldAction world) =>
        Types(CustomItemOverrideStore.Read(world, ManifestId));

    private static Dictionary<int, double>? Types(CustomItemOverridePayload? payload) =>
        payload is { CustomName: ManifestName, Attributes.Count: > 0 } ? payload.Attributes : null;

    internal static void Save(WorldAction world, Dictionary<int, double>? types) =>
        CustomItemOverrideStore.Save(world, ManifestId, types is { Count: > 0 } ? new(ManifestName, types) : null);

    internal static Dictionary<int, double>? Read(WorldDbContext world) =>
        Types(CustomItemOverrideStore.Read(world, ManifestId));

    // Older saves retained the GM manifest and prices but retired non-catalog asks on first market access.
    // Repair in one statement while stopped, before building resident indexes or admitting players.
    internal static void Restore(WorldDbContext world, WorldDatabase database, long now)
    {
        if (database.Settings.Economy.StandardMarket || Read(world) is not { } types)
        {
            return;
        }
        var economy = world.Set<SavedWorldEconomy>().Find(WorldEconomySettings.SingletonId)!;
        if (economy.TestingMarket && database.Settings.Economy.ProgressiveMarkets != true)
        {
            return;
        }
        foreach (var skill in database.PublishedSkills.Values)
        {
            if (skill.Deleted || !skill.Definition.Published)
            {
                types.Remove(skill.Definition.TypeId);
            }
        }
        int stock = economy.InstitutionalStock;
        NpcSupplyRules.ValidateStock(stock);
        long cutoff = now - TimeSpan.FromDays(MarketDefinitions.NpcOrderDays).Ticks;
        string ids = JsonSerializer.Serialize(types.Keys);
        world.Database.ExecuteSql(
            $"""
            UPDATE WorldMarketOrder
            SET Remaining = {stock}, Entered = {stock}, Issued = {now}
            WHERE StationId = {StationId} AND Kind = {(int)NpcMarketKind.Institutional} AND Bid = 0 AND SourceOrderId = 0
              AND (Issued <= {cutoff} OR Remaining <= 0) AND PriceCents > 0
              AND TypeId IN (SELECT value FROM json_each({ids}))
            """
        );
    }
}

internal sealed partial class PilotMarketStore
{
    // A GM may have stocked Jita before the first natural NPC seed. Those shared offers belong to the station.
    internal HashSet<int> JitaInstitutionalSells(CatalogDbContext catalog) =>
        InstitutionalOffers(catalog, catalog.RequireStation(JitaMarketStock.StationId))
            .Where(offer => !offer.Bid)
            .Select(offer => offer.TypeId)
            .ToHashSet();
}
