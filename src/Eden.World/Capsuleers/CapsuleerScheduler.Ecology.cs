using System.Collections.Immutable;
using Eden.Gameplay.Capsuleers;
using Eden.World.Runtime;

namespace Eden.World.Capsuleers;

internal sealed partial class CapsuleerScheduler
{
    private readonly record struct Observation(
        long At, CapsuleerDuty Duty, bool Engaged, long? Shipment, long? Sighting, bool EmptyFreight
    );

    // Written only during a scheduler turn. Readers never acquire the world owner or hydrate workers.
    private readonly Dictionary<long, Observation> _observations = [];
    private readonly Queue<CapsuleerActivityEvent> _events = new(CapsuleerEcology.EventLimit);
    private CapsuleerEcology _ecology = CapsuleerEcology.Empty;
    private long? _ecologySample;

    public CapsuleerEcology ReadEcology() => Volatile.Read(ref _ecology);

    private void AddEvent(CapsuleerActivityEvent item)
    {
        if (_events.Count == CapsuleerEcology.EventLimit)
        {
            _events.Dequeue();
        }
        _events.Enqueue(item);
    }

    internal static CapsuleerDuty DutyOf(HaulerProgress work, long pilot)
    {
        if (work.Gang is { Phase: not RoamingGangPhase.Complete } gang)
        {
            foreach (var member in gang.Members)
            {
                if (member.PilotId == pilot && member.Status == RoamingGangMemberStatus.Active)
                {
                    if (gang.Phase == RoamingGangPhase.Forming)
                    {
                        return CapsuleerDuty.Rally;
                    }
                    if (gang.Regional?.Distress is not null)
                    {
                        return CapsuleerDuty.Response;
                    }
                    if (gang.Regional?.Objective == RegionalObjective.Escort)
                    {
                        return CapsuleerDuty.Escort;
                    }
                    return member.Role == PvpRole.Scout ? CapsuleerDuty.Scouting : CapsuleerDuty.Roaming;
                }
            }
        }
        return work switch
        {
            { Freight.MiningCargo: not null } => CapsuleerDuty.MiningFreight,
            { RegionalEscort: not null } => CapsuleerDuty.Freight,
            { MilitiaPatrol: not null } => CapsuleerDuty.Militia,
            { SovereigntyExpedition: not null } => CapsuleerDuty.Sovereignty,
            { HomeDefenseAllianceId: not null } => CapsuleerDuty.Defense,
            { Exploration: not null } => CapsuleerDuty.Exploration,
            { Ratting.Patrol.Kind: PatrolKind.Roam or PatrolKind.GateCamp } => CapsuleerDuty.Roaming,
            { Ratting: not null } or { Journey.NullsecWork: NullsecExpeditionWork.Ratting } => CapsuleerDuty.Ratting,
            { Journey.NullsecWork: NullsecExpeditionWork.Roaming } => CapsuleerDuty.Roaming,
            { Journey.Kind: TrafficJourneyKind.GangRally } => CapsuleerDuty.Rally,
            { Journey.Kind: TrafficJourneyKind.ReplacementShopping or TrafficJourneyKind.PvpShopping } => CapsuleerDuty.Replacement,
            { CorporationSupply: not null } or { FactorySupply: not null } => CapsuleerDuty.Supply,
            { PlanetaryProduction: not null } => CapsuleerDuty.Industry,
            { Freight: not null } => CapsuleerDuty.Freight,
            _ => CapsuleerDuty.Hauling,
        };
    }

    private static CapsuleerCargoSummary? CargoSummary(FreightManifest? manifest) =>
        manifest is { MiningCargo: { } contract, Stacks: [var item] }
            ? new(contract.MinerId, contract.RecipientId, contract.OriginStation, manifest.Destination, item.TypeId, item.Quantity)
            : null;

    private void AddDistress(long pilot, int system, long elapsed)
    {
        var observer = _observations.GetValueOrDefault(pilot);
        AddEvent(new(elapsed, pilot, system, system, observer.Duty, CapsuleerEventKind.Distress, observer.Shipment));
    }

    private void ObserveWork(
        CapsuleerJob job, int origin, int system, long elapsed, bool startedDocked, bool inSpace,
        MinerProgress? miner, HaulerProgress? hauler, (int TypeId, long Quantity) harvest, long? delivery,
        FreightManifest? deliveredCargo
    )
    {
        long id = job.PilotId;
        _observations.TryGetValue(id, out var prior);
        var duty = hauler is null ? CapsuleerDuty.Mining : DutyOf(hauler, id);
        var defense = hauler?.Defense ?? miner?.Defense;
        bool engaged = defense is { TargetId: > 0 } || defense is { RemoteRepairs.Length: > 0 }
            || hauler?.Ratting is { Phase: RattingPhase.Fighting, TargetId: > 0 };
        long? shipment = hauler?.Freight?.Sequence;
        long? sighting = duty == CapsuleerDuty.Scouting ? hauler?.Gang?.Sighting?.SeenAt : null;
        _observations[id] = new(elapsed, duty, engaged, shipment, sighting, hauler?.Freight is { Stacks.Length: 0 });

        var kind = CapsuleerEventKind.None;
        if (startedDocked && inSpace)
        {
            kind |= CapsuleerEventKind.Departure;
        }
        if (!startedDocked && !inSpace)
        {
            kind |= CapsuleerEventKind.Arrival;
        }
        if (origin != system && job.Action == CapsuleerAction.GateTransfer)
        {
            kind |= CapsuleerEventKind.Gate;
        }
        if (harvest.Quantity > 0)
        {
            kind |= CapsuleerEventKind.Mining;
        }
        if (sighting.HasValue && sighting != prior.Sighting)
        {
            kind |= CapsuleerEventKind.ScoutReport;
        }
        if (duty == CapsuleerDuty.Rally && prior.Duty != duty)
        {
            kind |= CapsuleerEventKind.Rally;
        }
        if (duty == CapsuleerDuty.Escort && prior.Duty != duty)
        {
            kind |= CapsuleerEventKind.Escort;
        }
        if (duty == CapsuleerDuty.Response && prior.Duty != duty)
        {
            kind |= CapsuleerEventKind.Responding;
        }
        if (engaged && !prior.Engaged)
        {
            kind |= CapsuleerEventKind.Combat;
        }
        if (delivery.HasValue)
        {
            var cargo = CargoSummary(deliveredCargo);
            AddEvent(new(elapsed, id, origin, system, cargo is null ? CapsuleerDuty.Freight : CapsuleerDuty.MiningFreight,
                CapsuleerEventKind.Delivery, delivery, MiningCargo: cargo));
        }
        if (shipment.HasValue && shipment != prior.Shipment && hauler?.Freight?.Stacks.Length > 0)
        {
            AddEvent(new(elapsed, id, system, system, duty, CapsuleerEventKind.Loaded, shipment,
                MiningCargo: CargoSummary(hauler.Freight)));
        }
        if (kind != CapsuleerEventKind.None)
        {
            long? carried = (kind & CapsuleerEventKind.Departure) != 0 ? shipment : shipment ?? prior.Shipment;
            AddEvent(new(elapsed, id, origin, system, duty, kind, carried, harvest.TypeId, harvest.Quantity));
        }
    }

    private void PublishEcology(HumanActivitySnapshot activity, long now)
    {
        if (_ecologySample is long previous && _ecology.Active == activity.Active
            && clock.GetElapsedTime(previous, now) < TimeSpan.FromSeconds(CapsuleerEcology.SampleSeconds))
        {
            return;
        }

        var live = Live;
        live?.DrainDistress(AddDistress);
        var jobs = live?.CapsuleerJobs ?? _jobs;
        var pilots = ImmutableArray.CreateBuilder<CapsuleerActivityRow>(_registrations.Count);
        foreach (var (id, registration) in _registrations)
        {
            int system = _locations.GetValueOrDefault(id);
            bool known = _observations.TryGetValue(id, out var observed);
            var job = jobs.GetValueOrDefault(id);
            bool running = activity.Active && _running.Contains(id);
            bool starting = _resuming.TryGetValue(id, out long entry);
            long? due = running ? starting ? entry : job?.DueTicks : null;
            var state = !running ? CapsuleerRunState.Standby : starting ? CapsuleerRunState.Starting
                : due <= activity.ElapsedTicks ? CapsuleerRunState.Due : CapsuleerRunState.Waiting;
            string? reason = null;
            if (running && !starting && _blocked.TryGetValue(id, out var problem))
            {
                (state, reason) = DescribeWait(problem, _activeFailures.ContainsKey(id));
            }
            var duty = known ? observed.Duty : registration.Career == CapsuleerCareer.Mining ? CapsuleerDuty.Mining
                : live?.HaulerCheckpoints.GetValueOrDefault(id)?.Work is { } work ? DutyOf(work, id) : CapsuleerDuty.Unknown;
            pilots.Add(new(id, system, registration.Career, duty, state, job?.Action, due, known ? observed.At : null,
                activity.ActiveSystems.Contains(system), reason, observed.Shipment, observed.EmptyFreight));
        }

        var slow = live is null ? ImmutableArray<CapsuleerSlowAction>.Empty
            : live.TrafficActions.SlowActions.TakeLast(12).Reverse().Select(item => new CapsuleerSlowAction(
                item.Job.PilotId, item.Systems.FirstOrDefault(), item.Job.Action, item.Total.Elapsed.TotalMilliseconds,
                item.Total.Commands, item.Total.SqlMilliseconds, item.GcPause.TotalMilliseconds, item.CheckpointOverlap)).ToImmutableArray();
        var snapshot = new CapsuleerEcology(clock.GetUtcNow(), activity.ElapsedTicks, activity.Active,
            pilots.MoveToImmutable(), _events.Reverse().OrderByDescending(e => e.ElapsedTicks).ToImmutableArray(),
            slow, live?.LastSlowTrafficHold)
        {
            RadiusJumps = _range.Radius,
            NearbySystems = _range.Systems.Count - _range.Observed.Count,
            PendingStarts = _waitingBackground.Count,
            DormantPilots = live is null ? 0 : Math.Max(0, live.Economy.AdmittedCapsuleerCount - _running.Count - _waitingBackground.Count),
        };
        Volatile.Write(ref _ecology, snapshot);
        _ecologySample = now;
    }

    // Never publish raw exception text, paths or arbitrary worker messages.
    internal static (CapsuleerRunState State, string Reason) DescribeWait(string reason, bool failure)
    {
        if (failure)
        {
            return (CapsuleerRunState.Failed, "执行异常，等待重试");
        }
        if (reason == CapsuleerWorkRegions.TransitOnlyReason)
        {
            return (CapsuleerRunState.Blocked, "此星系只允许通行");
        }
        if (reason.Contains("route", StringComparison.OrdinalIgnoreCase) || reason.Contains("reachable", StringComparison.OrdinalIgnoreCase))
        {
            return (CapsuleerRunState.Blocked, "航线或目的地不可用");
        }
        if (reason.Contains("replacement ship", StringComparison.OrdinalIgnoreCase))
        {
            return (CapsuleerRunState.Blocked, "缺少替换舰船");
        }
        if (reason.Contains("cargo hold", StringComparison.OrdinalIgnoreCase) || reason.Contains("scanner probes", StringComparison.OrdinalIgnoreCase))
        {
            return (CapsuleerRunState.Blocked, "货舱或物资不足");
        }
        if (reason.Contains("gang", StringComparison.OrdinalIgnoreCase) || reason.Contains("regroup", StringComparison.OrdinalIgnoreCase))
        {
            return (CapsuleerRunState.Waiting, "小队集结或整备");
        }
        if (reason.Contains("order", StringComparison.OrdinalIgnoreCase) || reason.Contains("shipment", StringComparison.OrdinalIgnoreCase))
        {
            return (CapsuleerRunState.Waiting, "等待订单或货运");
        }
        if (reason.Contains("production", StringComparison.OrdinalIgnoreCase) || reason.Contains("reload", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("preparing", StringComparison.OrdinalIgnoreCase) || reason.Contains("standing by", StringComparison.OrdinalIgnoreCase))
        {
            return (CapsuleerRunState.Waiting, "生产、整备或待命");
        }
        return (CapsuleerRunState.Waiting, "其他等待条件");
    }
}
