using System.Security.Cryptography;
using Eden.Data.Catalog;
using Eden.Gameplay.Agents;
using Eden.Gameplay.Capsuleers;
using Eden.Gameplay.Fleets;
using Eden.Gameplay.Inventory;
using Eden.Gameplay.Market;
using Eden.World.Catalog;

namespace Eden.World.Market;

internal enum HypernetBotTier
{
    CommonRareShip,
    UltraRareShip,
    StandardCapital,
    Freighter,
    StandardSupercarrier,
    StandardTitan,
    FactionCapitalOrSupercap,
    CommonDeadspaceModule,
    TopDeadspaceModule,
    CommonOfficerModule,
    TopOfficerModule,
}

internal sealed record HypernetBotCandidate(int TypeId, HypernetBotTier Tier, int GroupId, long EstimatedValueIsk);

internal sealed record HypernetBotListing(HypernetBotCandidate Item, int StationId, int TicketCount, long TicketPriceIsk);

internal sealed class HypernetBotPool
{
    private const int TitanGroupId = 30;
    private const int DreadnoughtGroupId = 485;
    private const int FreighterGroupId = 513;
    private const int CarrierGroupId = 547;
    private const int SupercarrierGroupId = 659;
    private const int CapitalIndustrialGroupId = 883;
    private const int JumpFreighterGroupId = 902;
    private const int ForceAuxiliaryGroupId = 1538;
    private const int LancerDreadnoughtGroupId = 4594;
    private const int CommandCarrierGroupId = 5120;
    private const int CapsuleGroupId = 29;
    private const int ShuttleGroupId = 31;
    private const int CorvetteGroupId = 237;
    private const int WormholeSystemStart = 31_000_000;

    private static readonly int[] s_majorHighsecHubStations = [60003760, 60008494, 60011866, 60004588, 60005686];

    private static readonly int[] s_eligibilityLists =
    [
        HypernetRules.UntradableTypeList,
        HypernetRules.BlockedTypeList,
        HypernetRules.SoulboundTypeList,
    ];

    private static readonly CatalogDefinition<HypernetBotPool> s_pool = new("hypernet-bot-pool", Load);

    private readonly HypernetBotCandidate[] _commonRareShips;
    private readonly HypernetBotCandidate[] _ultraRareShips;
    private readonly HypernetBotCandidate[] _standardCapitals;
    private readonly HypernetBotCandidate[] _freighters;
    private readonly HypernetBotCandidate[] _standardSupercarriers;
    private readonly HypernetBotCandidate[] _standardTitans;
    private readonly HypernetBotCandidate[] _factionCapitals;
    private readonly HypernetBotCandidate[] _commonDeadspaceModules;
    private readonly HypernetBotCandidate[] _topDeadspaceModules;
    private readonly HypernetBotCandidate[] _commonOfficerModules;
    private readonly HypernetBotCandidate[] _topOfficerModules;
    private readonly IReadOnlyDictionary<int, long> _estimates;
    private readonly int[] _majorHighsecHubs;
    private readonly int[] _highsecStations;
    private readonly int[] _lowsecStations;
    private readonly int[] _nullsecStations;

    private HypernetBotPool(
        HypernetBotCandidate[] commonRareShips,
        HypernetBotCandidate[] ultraRareShips,
        HypernetBotCandidate[] standardCapitals,
        HypernetBotCandidate[] freighters,
        HypernetBotCandidate[] standardSupercarriers,
        HypernetBotCandidate[] standardTitans,
        HypernetBotCandidate[] factionCapitals,
        HypernetBotCandidate[] commonDeadspaceModules,
        HypernetBotCandidate[] topDeadspaceModules,
        HypernetBotCandidate[] commonOfficerModules,
        HypernetBotCandidate[] topOfficerModules,
        IReadOnlyDictionary<int, long> estimates,
        int[] majorHighsecHubs,
        int[] highsecStations,
        int[] lowsecStations,
        int[] nullsecStations
    )
    {
        _commonRareShips = commonRareShips;
        _ultraRareShips = ultraRareShips;
        _standardCapitals = standardCapitals;
        _freighters = freighters;
        _standardSupercarriers = standardSupercarriers;
        _standardTitans = standardTitans;
        _factionCapitals = factionCapitals;
        _commonDeadspaceModules = commonDeadspaceModules;
        _topDeadspaceModules = topDeadspaceModules;
        _commonOfficerModules = commonOfficerModules;
        _topOfficerModules = topOfficerModules;
        _estimates = estimates;
        _majorHighsecHubs = majorHighsecHubs;
        _highsecStations = highsecStations;
        _lowsecStations = lowsecStations;
        _nullsecStations = nullsecStations;
    }

    internal static HypernetBotPool Get(CatalogDbContext catalog) => catalog.GlobalDefinition(s_pool);

    internal long EstimateValueIsk(CatalogDbContext catalog, int typeId)
    {
        if (_estimates.TryGetValue(typeId, out long cached))
        {
            return cached;
        }
        var refPrices = MarketValuations.ReferencePrices(catalog);
        if (refPrices.TryGetValue(typeId, out decimal reference) && reference >= HypernetRules.MinimumPriceIsk)
        {
            return ClampPrice((long)decimal.Round(reference));
        }
        var type = catalog.Read(CatalogData.Client.Types, (long)typeId);
        if (type?.BasePrice is double basePrice and >= HypernetRules.MinimumPriceIsk)
        {
            return ClampPrice((long)Math.Round(basePrice));
        }
        return 0;
    }

    internal HypernetBotListing? PickListing(CapsuleerHypernetPolicy policy)
    {
        List<(HypernetBotCandidate[] Pool, int Weight)> weighted = [];
        void Add(bool enabled, HypernetBotCandidate[] pool, int weight)
        {
            if (enabled && pool.Length > 0)
            {
                weighted.Add((pool, weight));
            }
        }

        Add(policy.IncludeRareShips, _commonRareShips, 29);
        Add(policy.IncludeRareShips, _ultraRareShips, 1);
        Add(policy.IncludeCapitals, _standardCapitals, 14);
        Add(policy.IncludeCapitals, _freighters, 4);
        Add(policy.IncludeCapitals, _standardSupercarriers, 9);
        Add(policy.IncludeCapitals, _standardTitans, 3);
        Add(policy.IncludeCapitals, _factionCapitals, 1);
        Add(policy.IncludeDeadspaceModules, _commonDeadspaceModules, 20);
        Add(policy.IncludeDeadspaceModules, _topDeadspaceModules, 6);
        Add(policy.IncludeOfficerModules, _commonOfficerModules, 11);
        Add(policy.IncludeOfficerModules, _topOfficerModules, 2);

        if (weighted.Count == 0)
        {
            return null;
        }

        HypernetBotCandidate item = PickWeightedItem(weighted);
        int stationId = PickStation(item, policy.IncludeLowsecAndNullsecStations);
        if (stationId == 0)
        {
            return null;
        }

        // Price between 95% and 125% of estimated market value.
        int multiplierPercent = RandomNumberGenerator.GetInt32(95, 126);
        long targetTotal = ClampPrice((long)decimal.Round(item.EstimatedValueIsk * (multiplierPercent / 100m)));
        int ticketCount = PickTicketCount(targetTotal);
        long ticketPrice = Math.Max(1, (targetTotal + ticketCount - 1) / ticketCount);
        if (ticketPrice > HypernetRules.MaximumPriceIsk / ticketCount)
        {
            ticketPrice = HypernetRules.MaximumPriceIsk / ticketCount;
        }
        return ticketPrice * ticketCount < HypernetRules.MinimumPriceIsk
            ? new(item, stationId, ticketCount, (HypernetRules.MinimumPriceIsk + ticketCount - 1) / ticketCount)
            : new(item, stationId, ticketCount, ticketPrice);
    }

    private static HypernetBotCandidate PickWeightedItem(List<(HypernetBotCandidate[] Pool, int Weight)> weighted)
    {
        int total = weighted.Sum(entry => entry.Weight);
        int roll = RandomNumberGenerator.GetInt32(total);
        foreach (var (pool, weight) in weighted)
        {
            if (roll < weight)
            {
                return pool[RandomNumberGenerator.GetInt32(pool.Length)];
            }
            roll -= weight;
        }
        var last = weighted[^1].Pool;
        return last[RandomNumberGenerator.GetInt32(last.Length)];
    }

    private int PickStation(HypernetBotCandidate item, bool includeLowAndNull)
    {
        int roll = RandomNumberGenerator.GetInt32(100);
        if (
            item.Tier
            is HypernetBotTier.StandardCapital
                or HypernetBotTier.StandardSupercarrier
                or HypernetBotTier.StandardTitan
                or HypernetBotTier.FactionCapitalOrSupercap
        )
        {
            if (includeLowAndNull)
            {
                if (roll < 70 && _lowsecStations.Length > 0)
                {
                    return RandomElement(_lowsecStations);
                }
                if (_nullsecStations.Length > 0)
                {
                    return RandomElement(_nullsecStations);
                }
                if (_lowsecStations.Length > 0)
                {
                    return RandomElement(_lowsecStations);
                }
            }
            return PickAnyHighsec();
        }
        if (item.Tier == HypernetBotTier.Freighter)
        {
            if (includeLowAndNull && item.GroupId == JumpFreighterGroupId && roll < 25 && _lowsecStations.Length > 0)
            {
                return RandomElement(_lowsecStations);
            }
            return roll < 65 && _majorHighsecHubs.Length > 0 ? RandomElement(_majorHighsecHubs) : PickAnyHighsec();
        }
        if (includeLowAndNull)
        {
            if (roll < 45 && _majorHighsecHubs.Length > 0)
            {
                return RandomElement(_majorHighsecHubs);
            }
            if (roll < 70 && _highsecStations.Length > 0)
            {
                return RandomElement(_highsecStations);
            }
            if (roll < 90 && _lowsecStations.Length > 0)
            {
                return RandomElement(_lowsecStations);
            }
            if (_nullsecStations.Length > 0)
            {
                return RandomElement(_nullsecStations);
            }
        }
        return roll < 60 && _majorHighsecHubs.Length > 0 ? RandomElement(_majorHighsecHubs) : PickAnyHighsec();
    }

    private int PickAnyHighsec() =>
        _highsecStations.Length > 0 ? RandomElement(_highsecStations)
        : _majorHighsecHubs.Length > 0 ? RandomElement(_majorHighsecHubs)
        : _lowsecStations.Length > 0 ? RandomElement(_lowsecStations)
        : _nullsecStations.Length > 0 ? RandomElement(_nullsecStations)
        : 0;

    private static int RandomElement(int[] values) => values[RandomNumberGenerator.GetInt32(values.Length)];

    private static int PickTicketCount(long totalIsk)
    {
        int roll = RandomNumberGenerator.GetInt32(2);
        return totalIsk switch
        {
            < 500_000_000L => roll == 0 ? 8 : 16,
            < 5_000_000_000L => roll == 0 ? 16 : 48,
            _ => roll == 0 ? 48 : 512,
        };
    }

    private static long ClampPrice(long value) => Math.Clamp(value, HypernetRules.MinimumPriceIsk, HypernetRules.MaximumPriceIsk);

    private static long DefaultFallbackValue(HypernetBotTier tier, int groupId) =>
        tier switch
        {
            HypernetBotTier.FactionCapitalOrSupercap => groupId == TitanGroupId ? 250_000_000_000L
            : groupId == SupercarrierGroupId ? 120_000_000_000L
            : 18_000_000_000L,
            HypernetBotTier.StandardTitan => 110_000_000_000L,
            HypernetBotTier.StandardSupercarrier => 35_000_000_000L,
            HypernetBotTier.StandardCapital => 4_500_000_000L,
            HypernetBotTier.Freighter => groupId == JumpFreighterGroupId ? 10_000_000_000L : 2_500_000_000L,
            HypernetBotTier.UltraRareShip => 8_000_000_000L,
            HypernetBotTier.CommonRareShip => 180_000_000L,
            HypernetBotTier.TopDeadspaceModule => 650_000_000L,
            HypernetBotTier.CommonDeadspaceModule => 150_000_000L,
            HypernetBotTier.TopOfficerModule => 8_000_000_000L,
            HypernetBotTier.CommonOfficerModule => 1_800_000_000L,
            _ => 100_000_000L,
        };

    private static HypernetBotPool Load(CatalogDbContext catalog, int unused)
    {
        List<InventoryTypeList> blockedLists = [];
        foreach (int listId in s_eligibilityLists)
        {
            if (catalog.Read(CatalogData.Client.Typelist, (long)listId) is not null)
            {
                blockedLists.Add(CatalogTypeLists.Read(catalog, listId));
            }
        }
        var refPrices = MarketValuations.ReferencePrices(catalog);

        var items = catalog
            .Definitions.Items.Values.Where(item => item.CategoryId is (int)InventoryCategory.Ship or (int)InventoryCategory.Module)
            .ToArray();
        var clientTypes = catalog.ReadMany(CatalogData.Client.Types, items.Select(item => (long)item.Id));

        List<HypernetBotCandidate> commonRareShips = [];
        List<HypernetBotCandidate> ultraRareShips = [];
        List<HypernetBotCandidate> standardCapitals = [];
        List<HypernetBotCandidate> freighters = [];
        List<HypernetBotCandidate> standardSupercarriers = [];
        List<HypernetBotCandidate> standardTitans = [];
        List<HypernetBotCandidate> factionCapitals = [];
        List<HypernetBotCandidate> commonDeadspaceModules = [];
        List<HypernetBotCandidate> topDeadspaceModules = [];
        List<(HypernetBotCandidate Candidate, long? MetaLevel)> rawOfficers = [];
        Dictionary<int, long> estimates = [];

        foreach (var item in items)
        {
            if (RetiredMiningForemanLinks.IsRetired(item.Id))
            {
                continue;
            }
            if (!clientTypes.TryGetValue(item.Id, out var type) || type.Published != 1)
            {
                continue;
            }
            if (blockedLists.Any(list => list.Contains(item.Id, item.GroupId, item.CategoryId)))
            {
                continue;
            }

            HypernetBotTier? tier = Classify(item, type, refPrices.ContainsKey(item.Id));
            if (tier is null)
            {
                continue;
            }

            long estimated = ResolveEstimate(item.Id, item.GroupId, tier.Value, refPrices, type.BasePrice);
            HypernetBotCandidate candidate = new(item.Id, tier.Value, item.GroupId, estimated);
            estimates[item.Id] = estimated;
            switch (tier.Value)
            {
                case HypernetBotTier.CommonRareShip:
                    commonRareShips.Add(candidate);
                    break;
                case HypernetBotTier.UltraRareShip:
                    ultraRareShips.Add(candidate);
                    break;
                case HypernetBotTier.StandardCapital:
                    standardCapitals.Add(candidate);
                    break;
                case HypernetBotTier.Freighter:
                    freighters.Add(candidate);
                    break;
                case HypernetBotTier.StandardSupercarrier:
                    standardSupercarriers.Add(candidate);
                    break;
                case HypernetBotTier.StandardTitan:
                    standardTitans.Add(candidate);
                    break;
                case HypernetBotTier.FactionCapitalOrSupercap:
                    factionCapitals.Add(candidate);
                    break;
                case HypernetBotTier.CommonDeadspaceModule:
                    commonDeadspaceModules.Add(candidate);
                    break;
                case HypernetBotTier.TopDeadspaceModule:
                    topDeadspaceModules.Add(candidate);
                    break;
                case HypernetBotTier.CommonOfficerModule:
                case HypernetBotTier.TopOfficerModule:
                    rawOfficers.Add((candidate, type.MetaLevel));
                    break;
            }
        }

        List<HypernetBotCandidate> commonOfficers = [];
        List<HypernetBotCandidate> topOfficers = [];
        SplitOfficers(rawOfficers, commonOfficers, topOfficers);

        List<int> majorHubs = [];
        List<int> highsec = [];
        List<int> lowsec = [];
        List<int> nullsec = [];
        HashSet<int> hubSet = [.. s_majorHighsecHubStations];
        foreach (var station in catalog.Stations())
        {
            if (station.SolarSystemId >= WormholeSystemStart)
            {
                continue;
            }
            var politics = catalog.SystemPolitics(station.SolarSystemId);
            if (politics.FactionId == (long)AgentStandingFaction.Triglavian)
            {
                continue;
            }
            double security = catalog.SystemContentSecurity(station.SolarSystemId) ?? politics.Security ?? 0;
            if (security >= 0.45)
            {
                highsec.Add(station.Id);
                if (hubSet.Contains(station.Id))
                {
                    majorHubs.Add(station.Id);
                }
            }
            else if (security >= 0.05)
            {
                lowsec.Add(station.Id);
            }
            else
            {
                nullsec.Add(station.Id);
            }
        }

        return new(
            [.. commonRareShips],
            [.. ultraRareShips],
            [.. standardCapitals],
            [.. freighters],
            [.. standardSupercarriers],
            [.. standardTitans],
            [.. factionCapitals],
            [.. commonDeadspaceModules],
            [.. topDeadspaceModules],
            [.. commonOfficers],
            [.. topOfficers],
            estimates,
            [.. majorHubs],
            [.. highsec],
            [.. lowsec],
            [.. nullsec]
        );
    }

    private static void SplitOfficers(
        List<(HypernetBotCandidate Candidate, long? MetaLevel)> rawOfficers,
        List<HypernetBotCandidate> commonOfficers,
        List<HypernetBotCandidate> topOfficers
    )
    {
        if (rawOfficers.Count == 0)
        {
            return;
        }
        bool hasVariedMeta = rawOfficers.Select(entry => entry.MetaLevel).Distinct().Count() > 1;
        if (hasVariedMeta)
        {
            foreach (var (candidate, metaLevel) in rawOfficers)
            {
                if (metaLevel is >= 14)
                {
                    topOfficers.Add(candidate with { Tier = HypernetBotTier.TopOfficerModule });
                }
                else
                {
                    commonOfficers.Add(candidate with { Tier = HypernetBotTier.CommonOfficerModule });
                }
            }
            return;
        }

        // Fallback when officer metaLevel isn't differentiated: top 25% by estimated price are rare officers.
        var ordered = rawOfficers.Select(entry => entry.Candidate).OrderBy(entry => entry.EstimatedValueIsk).ToArray();
        int splitIndex = (int)Math.Ceiling(ordered.Length * 0.75);
        for (int i = 0; i < ordered.Length; i++)
        {
            if (i < splitIndex)
            {
                commonOfficers.Add(ordered[i] with { Tier = HypernetBotTier.CommonOfficerModule });
            }
            else
            {
                topOfficers.Add(ordered[i] with { Tier = HypernetBotTier.TopOfficerModule });
            }
        }
    }

    private static HypernetBotTier? Classify(CatalogItemDefinition item, ClientTypes type, bool hasRefPrice)
    {
        if (item.CategoryId == (int)InventoryCategory.Ship)
        {
            if (item.GroupId == SupercarrierGroupId)
            {
                return type.MetaGroupID is null or 1
                    ? HypernetBotTier.StandardSupercarrier
                    : HypernetBotTier.FactionCapitalOrSupercap;
            }
            if (item.GroupId == TitanGroupId)
            {
                return type.MetaGroupID is null or 1
                    ? HypernetBotTier.StandardTitan
                    : HypernetBotTier.FactionCapitalOrSupercap;
            }
            if (
                item.GroupId
                is DreadnoughtGroupId
                    or LancerDreadnoughtGroupId
                    or CarrierGroupId
                    or ForceAuxiliaryGroupId
                    or CapitalIndustrialGroupId
                    or CommandCarrierGroupId
            )
            {
                bool standardOrNavy =
                    type.MetaGroupID is null or 1 or 2 || (type.MetaGroupID == 4 && type.MarketGroupID is > 0);
                return standardOrNavy ? HypernetBotTier.StandardCapital : HypernetBotTier.FactionCapitalOrSupercap;
            }
            if (item.GroupId is FreighterGroupId or JumpFreighterGroupId)
            {
                return HypernetBotTier.Freighter;
            }
            if (item.GroupId is not (CapsuleGroupId or ShuttleGroupId or CorvetteGroupId) && type.MetaGroupID is 3 or 4)
            {
                if (type.MarketGroupID is > 0)
                {
                    return HypernetBotTier.CommonRareShip;
                }
                if (hasRefPrice || type.BasePrice is > 0)
                {
                    return HypernetBotTier.UltraRareShip;
                }
            }
            return null;
        }
        if (item.CategoryId == (int)InventoryCategory.Module)
        {
            return type.MetaGroupID switch
            {
                6 => type.MetaLevel is >= 14 ? HypernetBotTier.TopDeadspaceModule : HypernetBotTier.CommonDeadspaceModule,
                5 => type.MetaLevel is >= 14 ? HypernetBotTier.TopOfficerModule : HypernetBotTier.CommonOfficerModule,
                _ => null,
            };
        }
        return null;
    }

    private static long ResolveEstimate(
        int typeId,
        int groupId,
        HypernetBotTier tier,
        IReadOnlyDictionary<int, decimal> refPrices,
        double? basePrice
    )
    {
        if (refPrices.TryGetValue(typeId, out decimal reference) && reference >= 10_000m)
        {
            return ClampPrice((long)decimal.Round(reference));
        }
        if (basePrice is double bp and >= 10_000)
        {
            return ClampPrice((long)Math.Round(bp));
        }
        return ClampPrice(DefaultFallbackValue(tier, groupId));
    }
}
