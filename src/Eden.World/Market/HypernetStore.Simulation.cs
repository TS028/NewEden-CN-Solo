using System.Security.Cryptography;
using Eden.Data.World.Capsuleers;
using Eden.Data.World.Inventory;
using Eden.Data.World.Market;
using Eden.Gameplay.Capsuleers;
using Eden.Gameplay.Inventory;
using Eden.Gameplay.Market;
using Eden.Infrastructure.Registration;
using Eden.World.Catalog;
using Eden.World.Runtime.Economy;

namespace Eden.World.Market;

[Injectable(InjectionType.Singleton)]
internal sealed class HypernetSimulationState
{
    private const int MaximumTrackedBots = 512;
    private const int CoolOffAfterStreak = 8;

    private readonly object _gate = new();
    private readonly Dictionary<long, int> _lossStreaks = [];
    private int _burstWavesRemaining;
    private long _nextListingTicks;
    private long _nextPurchaseTicks;

    internal long NextListingTicks => Interlocked.Read(ref _nextListingTicks);
    internal long NextPurchaseTicks => Interlocked.Read(ref _nextPurchaseTicks);

    internal void ScheduleListing(long ticks) => Interlocked.Exchange(ref _nextListingTicks, ticks);

    internal void SchedulePurchase(long ticks) => Interlocked.Exchange(ref _nextPurchaseTicks, ticks);

    internal int GetLossStreak(long pilotId)
    {
        lock (_gate)
        {
            return _lossStreaks.GetValueOrDefault(pilotId);
        }
    }

    internal void RecordOutcome(long winnerId, IEnumerable<long> participants, HashSet<long> botSet)
    {
        lock (_gate)
        {
            foreach (long pilotId in participants)
            {
                if (!botSet.Contains(pilotId))
                {
                    continue;
                }
                if (pilotId == winnerId)
                {
                    _lossStreaks.Remove(pilotId);
                    continue;
                }
                int next = _lossStreaks.GetValueOrDefault(pilotId) + 1;
                if (next > CoolOffAfterStreak)
                {
                    _lossStreaks.Remove(pilotId);
                    continue;
                }
                if (_lossStreaks.Count >= MaximumTrackedBots && !_lossStreaks.ContainsKey(pilotId))
                {
                    long evict = _lossStreaks.Keys.First();
                    _lossStreaks.Remove(evict);
                }
                _lossStreaks[pilotId] = next;
            }
        }
    }

    internal long? PickTiltedBot(HashSet<long> botSet)
    {
        lock (_gate)
        {
            long[] tilted = _lossStreaks.Where(entry => entry.Value >= 2 && botSet.Contains(entry.Key)).Select(entry => entry.Key).ToArray();
            return tilted.Length == 0 ? null : tilted[RandomNumberGenerator.GetInt32(tilted.Length)];
        }
    }

    internal bool HasTiltedBot(HashSet<long> botSet)
    {
        lock (_gate)
        {
            return _lossStreaks.Any(entry => entry.Value >= 2 && botSet.Contains(entry.Key));
        }
    }

    internal bool ConsumeBurstWave()
    {
        lock (_gate)
        {
            if (_burstWavesRemaining <= 0)
            {
                return false;
            }
            _burstWavesRemaining--;
            return true;
        }
    }

    internal void StartBurstWaves(int waves)
    {
        lock (_gate)
        {
            _burstWavesRemaining = Math.Max(_burstWavesRemaining, waves);
        }
    }
}

internal sealed partial class HypernetStore
{
    public int Simulate()
    {
        var capsuleers = database.Settings.Capsuleers;
        var policy = capsuleers.Hypernet;
        if (!capsuleers.Enabled || !policy.Enabled)
        {
            return 0;
        }
        long nowTicks = clock.GetUtcNow().UtcDateTime.Ticks;
        bool listingDue = nowTicks >= _simulation.NextListingTicks && policy.TargetActiveOffers > 0;
        bool purchaseDue = nowTicks >= _simulation.NextPurchaseTicks;
        if (!listingDue && !purchaseDue)
        {
            return 0;
        }

        using CatalogDbContext catalog = new(database.CatalogPath);
        var pool = HypernetBotPool.Get(catalog);
        using WorldActionScope transaction = new(database);
        var world = transaction.World;
        long[] botIds = world
            .Set<SavedCapsuleerAgent>()
            .Select(agent => agent.PilotId)
            .AsEnumerable()
            .Where(id => world.Set<SavedCapsuleerSuspension>().Find(id) is null && world.PilotExists(id))
            .ToArray();
        if (botIds.Length == 0)
        {
            return 0;
        }

        HashSet<long> botSet = [.. botIds];
        long nowFileTime = clock.GetUtcNow().UtcDateTime.ToFileTimeUtc();
        int actions = 0;

        if (listingDue)
        {
            _simulation.ScheduleListing(NextIntervalTicks(nowTicks, policy.ListingIntervalSeconds));
            if (TryCreateBotListing(world, catalog, pool, policy, botIds, botSet, nowFileTime))
            {
                actions++;
            }
        }

        if (purchaseDue)
        {
            bool hasTilted = _simulation.HasTiltedBot(botSet);
            bool inBurst = _simulation.ConsumeBurstWave();
            if (!inBurst && RandomNumberGenerator.GetInt32(100) < (hasTilted ? 50 : 30))
            {
                _simulation.StartBurstWaves(RandomNumberGenerator.GetInt32(1, 3));
                inBurst = true;
            }
            int purchaseAttempts = inBurst ? RandomNumberGenerator.GetInt32(2, 5) : 1;
            int bought = TryBuyBotTicketsWave(world, catalog, pool, policy, botIds, botSet, nowFileTime, purchaseAttempts);
            actions += bought;
            if (inBurst && bought > 0)
            {
                // Short follow-up wave across random offers (2-5 seconds).
                _simulation.SchedulePurchase(checked(nowTicks + RandomNumberGenerator.GetInt32(2, 6) * TimeSpan.TicksPerSecond));
            }
            else
            {
                _simulation.SchedulePurchase(NextIntervalTicks(nowTicks, policy.PurchaseIntervalSeconds));
            }
        }

        if (actions > 0)
        {
            transaction.Commit();
        }
        return actions;
    }

    private bool TryCreateBotListing(
        WorldAction world,
        CatalogDbContext catalog,
        HypernetBotPool pool,
        CapsuleerHypernetPolicy policy,
        long[] botIds,
        HashSet<long> botSet,
        long nowFileTime
    )
    {
        int activeBotOffers = world
            .Filter<SavedHypernetOffer>(row => row.Status == HypernetStatus.Running)
            .Where(row => row.ExpiresAt > nowFileTime && botSet.Contains(row.OwnerId))
            .AsEnumerable()
            .Select(Snapshot)
            .Count(offer => !offer.Draft.Private);
        if (activeBotOffers >= policy.TargetActiveOffers)
        {
            return false;
        }
        var listing = pool.PickListing(policy);
        if (listing is null)
        {
            return false;
        }

        long sellerId = botIds[RandomNumberGenerator.GetInt32(botIds.Length)];
        long totalIsk = listing.TicketPriceIsk * listing.TicketCount;
        int requiredCores = RequiredCores(catalog, totalIsk);

        long itemId = world.NextItemId();
        world.Add(
            new OwnedItem
            {
                Id = itemId,
                TypeId = listing.Item.TypeId,
                Quantity = 1,
                Singleton = false,
                OwnerId = sellerId,
                LocationId = listing.StationId,
                FlagId = (int)InventoryFlag.Hangar,
            }
        );
        long coreId = world.NextItemId();
        world.Add(
            new OwnedItem
            {
                Id = coreId,
                TypeId = HypernetRules.CoreTypeId,
                Quantity = requiredCores,
                Singleton = false,
                OwnerId = sellerId,
                LocationId = listing.StationId,
                FlagId = (int)InventoryFlag.Hangar,
            }
        );

        HypernetDraft draft = new(
            sellerId,
            itemId,
            listing.Item.TypeId,
            listing.StationId,
            coreId,
            listing.StationId,
            listing.TicketCount,
            listing.TicketPriceIsk,
            false
        );
        var action = CreateOffer(world, catalog, sellerId, draft, nowFileTime);
        Publish(world, HypernetUpdateKind.Created, action);
        return true;
    }

    private int TryBuyBotTicketsWave(
        WorldAction world,
        CatalogDbContext catalog,
        HypernetBotPool pool,
        CapsuleerHypernetPolicy policy,
        long[] botIds,
        HashSet<long> botSet,
        long nowFileTime,
        int purchaseAttempts
    )
    {
        int executed = 0;
        for (int attempt = 0; attempt < purchaseAttempts; attempt++)
        {
            var openOffers = world
                .Filter<SavedHypernetOffer>(row => row.Status == HypernetStatus.Running)
                .Where(row => row.ExpiresAt > nowFileTime)
                .AsEnumerable()
                .Select(row => (Row: row, Offer: Snapshot(row)))
                .Where(entry => !entry.Offer.Draft.Private && entry.Offer.Tickets.Count < entry.Offer.Draft.TicketCount)
                .ToArray();
            if (openOffers.Length == 0)
            {
                break;
            }

            long buyerId = PickBuyer(botIds, botSet, sellerId: null);
            int streak = _simulation.GetLossStreak(buyerId);
            int markupLimit = streak switch
            {
                >= 4 => Math.Min(500, policy.MaximumAcceptedMarkupPercent + 25),
                >= 2 => Math.Min(500, policy.MaximumAcceptedMarkupPercent + 10),
                _ => policy.MaximumAcceptedMarkupPercent,
            };

            List<(SavedHypernetOffer Row, HypernetOffer Offer, int Weight)> candidates = [];
            foreach (var (row, offer) in openOffers)
            {
                long listedTotal = offer.Draft.TicketPriceIsk * offer.Draft.TicketCount;
                long estimated = pool.EstimateValueIsk(catalog, offer.Draft.TypeId);
                if (estimated > 0 && listedTotal * 100m > estimated * markupLimit)
                {
                    continue;
                }
                int weight = botSet.Contains(offer.Draft.OwnerId) ? 10 : 30;
                int remaining = offer.Draft.TicketCount - offer.Tickets.Count;
                if (remaining <= Math.Max(2, offer.Draft.TicketCount / 4))
                {
                    weight *= 2;
                }
                if (streak >= 2 && offer.Tickets.Any(t => t.OwnerId == buyerId))
                {
                    // Tilted bots chase offers they already bought into.
                    weight *= 2;
                }
                if (estimated > 0 && listedTotal * 100m <= estimated * 105m)
                {
                    weight = weight * 3 / 2;
                }
                candidates.Add((row, offer, Math.Max(1, weight)));
            }
            if (candidates.Count == 0)
            {
                continue;
            }

            var chosen = PickWeightedOffer(candidates);
            if (buyerId == chosen.Offer.Draft.OwnerId && botIds.Length > 1)
            {
                buyerId = PickAlternateBuyer(botIds, buyerId);
                streak = _simulation.GetLossStreak(buyerId);
            }
            int left = chosen.Offer.Draft.TicketCount - chosen.Offer.Tickets.Count;
            int maxBuy = Math.Min(left, policy.MaximumTicketsPerPurchase);
            int count = PickPurchaseCount(maxBuy, left, streak);
            long costCents = Cost(chosen.Offer, count);
            EnsureBotWallet(world, buyerId, costCents);

            var action = BuyTickets(world, buyerId, chosen.Row, chosen.Offer, count, null, nowFileTime);
            var settled = action.Offer;
            if (settled.Status == HypernetStatus.Unclaimed && settled.Winner is { } winner)
            {
                long[] participants = settled.Tickets.Select(t => t.OwnerId).Distinct().ToArray();
                long winnerId = winner.OwnerId;
                world.AfterCommit(() => _simulation.RecordOutcome(winnerId, participants, botSet));
                if (botSet.Contains(winnerId))
                {
                    var item = Release(world, catalog, settled, winnerId);
                    if (item is not null && world.Set<OwnedItem>().Find(item.Id) is { } owned)
                    {
                        world.Remove(owned);
                    }
                    settled = settled with { Status = HypernetStatus.Delivered };
                    Save(chosen.Row, settled);
                }
            }
            executed++;
        }
        return executed;
    }

    private static (SavedHypernetOffer Row, HypernetOffer Offer) PickWeightedOffer(
        List<(SavedHypernetOffer Row, HypernetOffer Offer, int Weight)> candidates
    )
    {
        int total = candidates.Sum(entry => entry.Weight);
        int roll = RandomNumberGenerator.GetInt32(total);
        foreach (var (row, offer, weight) in candidates)
        {
            if (roll < weight)
            {
                return (row, offer);
            }
            roll -= weight;
        }
        var last = candidates[^1];
        return (last.Row, last.Offer);
    }

    internal static int PickPurchaseCount(int maxBuy, int remaining, int lossStreak)
    {
        if (maxBuy <= 1)
        {
            return 1;
        }
        if (lossStreak >= 4)
        {
            // Full tilt: rage-buy 30%-65% of remaining tickets (clamped to maxBuy).
            int minTilt = Math.Min(maxBuy, Math.Max(3, maxBuy / 2));
            int pct = RandomNumberGenerator.GetInt32(30, 66);
            int target = Math.Max(minTilt, (int)Math.Ceiling(remaining * (pct / 100.0)));
            return Math.Clamp(target, 1, maxBuy);
        }
        if (lossStreak >= 2)
        {
            // Chasing losses: buy 2 to half of maxBuy.
            int upper = Math.Max(2, maxBuy / 2);
            return Math.Min(maxBuy, RandomNumberGenerator.GetInt32(2, upper + 1));
        }
        // Calm: favor 1-2 tickets while occasionally buying larger bursts up to maxBuy.
        return RandomNumberGenerator.GetInt32(100) < 65
            ? Math.Min(maxBuy, RandomNumberGenerator.GetInt32(1, 3))
            : RandomNumberGenerator.GetInt32(1, maxBuy + 1);
    }

    private long PickBuyer(long[] botIds, HashSet<long> botSet, long? sellerId)
    {
        if (botIds.Length == 1)
        {
            return botIds[0];
        }
        if (RandomNumberGenerator.GetInt32(100) < 45 && _simulation.PickTiltedBot(botSet) is { } tilted && tilted != sellerId)
        {
            return tilted;
        }
        long candidate = botIds[RandomNumberGenerator.GetInt32(botIds.Length)];
        return sellerId.HasValue && candidate == sellerId.Value ? PickAlternateBuyer(botIds, candidate) : candidate;
    }

    private static long PickAlternateBuyer(long[] botIds, long excluded) =>
        botIds[(Array.IndexOf(botIds, excluded) + 1) % botIds.Length];

    private static void EnsureBotWallet(WorldAction world, long buyerId, long costCents)
    {
        var wallet = world.Set<PilotWallet>().Find(buyerId);
        if (wallet is null)
        {
            world.Add(new PilotWallet { PilotId = buyerId, Cents = costCents });
        }
        else if (wallet.Cents < costCents)
        {
            wallet.Cents = checked(wallet.Cents + costCents);
        }
    }

    private static long NextIntervalTicks(long nowTicks, int intervalSeconds)
    {
        double jitter = RandomNumberGenerator.GetInt32(75, 126) / 100.0;
        long deltaSeconds = Math.Max(1, (long)Math.Round(intervalSeconds * jitter));
        return checked(nowTicks + deltaSeconds * TimeSpan.TicksPerSecond);
    }
}
