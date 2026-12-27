using System.Diagnostics;
using System.Security.Cryptography;
using Eden.Gameplay.Agents;
using Eden.Gameplay.Combat;
using Eden.Gameplay.Dogma;
using Eden.Gameplay.Flight;
using Eden.Gameplay.Inventory;
using Eden.Infrastructure.Registration;
using Eden.World.Capsuleers;
using Eden.World.Catalog;
using Eden.World.Storage;

namespace Eden.World.Combat.Sandbox;

[Injectable(InjectionType.Singleton)]
internal sealed partial class SandboxBattlefieldService(WorldDatabase database, TimeProvider clock) : ISandboxBattlefield
{
    private const int WormholeSystemStart = 31_000_000;
    private const int MaxLogEntries = 80;

    private sealed class UnitState
    {
        public required long Id { get; init; }
        public required SandboxTeam Team { get; init; }
        public required SandboxNpcDefinition Definition { get; init; }
        public required string Name { get; init; }
        public required SpacePosition Position { get; set; }
        public SpacePosition Velocity { get; set; } = SpacePosition.Zero;
        public required ShipHealth Health { get; set; }
        public long HealthRevision { get; set; }
        public bool Alive { get; set; } = true;
        public UnitState? Target { get; set; }
        public double LayerFractions { get; set; }
        public NpcNavigationContact Navigation { get; set; } = new(SpacePosition.Zero, 0, 0, 0, null, NpcNavigationState.Idle);
        public NpcWeaponContact? Weapon { get; set; }
        public long WeaponReadyAt { get; set; }
        public long MissileReadyAt { get; set; }
        public int SpoolCycles { get; set; }
        public long? LastSpoolTargetId { get; set; }
        public double DamageDealt { get; set; }
        public int Kills { get; set; }
        public double Repaired { get; set; }
        public long RepairReadyAt { get; set; }
        public bool Tackled { get; set; }
        public bool WarpDisrupted { get; set; }
        public bool IncomingPoint { get; set; }
        public bool IncomingWeb { get; set; }
        public double ControlSeconds { get; set; }
        public double ControlledSeconds { get; set; }
        public double DamageTaken { get; set; }
        public double RepairReceived { get; set; }
        public bool ShieldRepaired { get; set; }
        public bool ArmorRepaired { get; set; }
        public int Attackers { get; set; }
        public int? DestroyedAt { get; set; }
        public long? BeaconWaveId { get; set; }
        public StaticSpaceObject? Beacon { get; set; }
        public WarpCourse? Transit { get; set; }
        public long EnteredAt { get; set; }
        public bool Jumped { get; set; }
        public bool OnGrid => Alive && Transit is null;
        public float SpeedLimit => BeaconWaveId.HasValue ? 0 : Definition.MaxSpeed * (Tackled ? 0.4f : 1);
        public SandboxRole Role => Definition.Entry.Role;
        public bool Clone => Definition.Type.CategoryId == (int)InventoryCategory.Ship;
    }

    private static readonly NpcStandingThresholds RedThresholds = new(11, 11);
    private static readonly NpcStandingThresholds BlueThresholds = new(-11, -11);
    private readonly object _gate = new();
    private readonly List<UnitState> _units = [];
    private readonly HashSet<long> _destroyedIds = [];
    private readonly List<SandboxLogEntry> _logs = [];
    private NpcContact[] _snapshotContacts = [];
    private SandboxDeployRequest? _lastRequest;
    private Func<int, string>? _lastDisplayName;
    private long _nextMatchId = 1;
    private long _matchId;
    private long _nextNpcId = SandboxBattlefieldRules.FirstSandboxNpcId;
    private int _activeSystemId;
    private SpacePosition _center = SpacePosition.Zero;
    private SandboxMatchPhase _phase = SandboxMatchPhase.Idle;
    private SandboxTeam? _winner;
    private string _endReason = "";
    private long _elapsedTicks;
    private long _lastTickAt;
    private int _maxDurationSeconds = 900;

    public IReadOnlyList<SandboxNpcCatalogEntry> CatalogEntries()
    {
        using CatalogDbContext catalog = new(database.CatalogPath);
        return SandboxNpcCatalog.Get(catalog).Entries;
    }

    public SandboxSquadOptions SquadOptions()
    {
        using CatalogDbContext catalog = new(database.CatalogPath);
        return SandboxNpcCatalog.Get(catalog).Options;
    }

    public bool IsEligibleNullsec(int systemId, out string reason)
    {
        using CatalogDbContext catalog = new(database.CatalogPath);
        var system = catalog.Definitions.Systems.GetValueOrDefault(systemId);
        if (system is null)
        {
            reason = "未知星系。";
            return false;
        }
        if (systemId >= WormholeSystemStart)
        {
            reason = "沙盒战场第一版不支持虫洞星系，请前往普通 0.0 星系深空。";
            return false;
        }
        if (system.RegionId == Eden.Gameplay.Characters.HomeStationRules.PochvenRegion)
        {
            reason = "沙盒战场第一版不支持波赫文（三神裔）星系，请前往普通 0.0 星系。";
            return false;
        }
        if (!catalog.Definitions.CanEnter(systemId))
        {
            reason = "该星系当前不可进入，请选择普通 0.0 星系。";
            return false;
        }
        var politics = catalog.SystemPolitics(systemId);
        if (politics.FactionId == (long)AgentStandingFaction.Triglavian)
        {
            reason = "沙盒战场第一版不支持波赫文（三神裔）星系，请前往普通 0.0 星系。";
            return false;
        }
        double security = catalog.SystemContentSecurity(systemId) ?? politics.Security ?? 1.0;
        if (security > 0.04)
        {
            reason = $"当前星系安全等级为 {security:F2}（非普通 0.0）。请先前往普通 0.0 星系深空。";
            return false;
        }
        reason = "";
        return true;
    }

    public SandboxBattlefieldSnapshot Snapshot()
    {
        lock (_gate)
        {
            return BuildSnapshotLocked();
        }
    }

    public SandboxBattlefieldSnapshot Deploy(SandboxDeployRequest request, Func<int, string>? displayName = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!IsEligibleNullsec(request.SystemId, out string reason))
        {
            throw new InvalidDataException(reason);
        }
        int redTotal = ValidateFleet(request.RedFleet, "红队");
        int blueTotal = ValidateFleet(request.BlueFleet, "蓝队");
        if (redTotal == 0 || blueTotal == 0)
        {
            throw new InvalidDataException("红队和蓝队都至少需要添加 1 艘舰船。");
        }

        ValidateLayout(request.RedLayout);
        ValidateLayout(request.BlueLayout);
        if (!Enum.IsDefined(request.RedPriority) || !Enum.IsDefined(request.BluePriority))
        {
            throw new InvalidDataException("交战策略无效。");
        }
        if (!double.IsFinite(request.SeparationMeters))
        {
            throw new InvalidDataException("舰队间距无效。");
        }
        double separation = Math.Clamp(
            request.SeparationMeters,
            SandboxBattlefieldRules.MinSeparationMeters,
            SandboxBattlefieldRules.MaxSeparationMeters
        );
        int maxDuration = Math.Clamp(request.MaxDurationSeconds, 30, SandboxBattlefieldRules.MaxDurationSeconds);

        using CatalogDbContext catalog = new(database.CatalogPath);
        var npcCatalog = SandboxNpcCatalog.Get(catalog);
        var redDefs = ResolveFleet(npcCatalog, request.RedFleet, "红队");
        var blueDefs = ResolveFleet(npcCatalog, request.BlueFleet, "蓝队");

        separation = Math.Max(separation, redDefs.Max(d => d.Radius) + blueDefs.Max(d => d.Radius) + 100);
        long now = clock.GetUtcNow().UtcDateTime.ToFileTimeUtc();
        lock (_gate)
        {
            _units.Clear();
            _waves.Clear();
            _destroyedIds.Clear();
            _logs.Clear();
            _highlights.Clear();
            _ticks.Reset();
            _redOrder = new(request.RedPriority);
            _blueOrder = new(request.BluePriority);
            _matchId = _nextMatchId++;
            _activeSystemId = request.SystemId;
            _center = request.Center;
            _phase = SandboxMatchPhase.Deployed;
            _winner = null;
            _endReason = "";
            _elapsedTicks = 0;
            _lastTickAt = now;
            _maxDurationSeconds = maxDuration;
            _lastRequest = request with
            {
                SeparationMeters = separation,
                MaxDurationSeconds = maxDuration,
                RedFleet = request.RedFleet.ToArray(),
                BlueFleet = request.BlueFleet.ToArray(),
            };
            _lastDisplayName = displayName;

            _units.AddRange(Formation(SandboxTeam.Red, redDefs, request.RedFleet, request.RedLayout,
                request.Center + new SpacePosition(-separation / 2.0, 0, 0), displayName));
            _units.AddRange(Formation(SandboxTeam.Blue, blueDefs, request.BlueFleet, request.BlueLayout,
                request.Center + new SpacePosition(separation / 2.0, 0, 0), displayName));
            AddLogLocked($"已部署舰队：红队 {redDefs.Count} 艘 vs 蓝队 {blueDefs.Count} 艘（间距 {separation / 1000:F0} km）。");
            RebuildSnapshotLocked();
            return BuildSnapshotLocked();
        }
    }

    public SandboxBattlefieldSnapshot Start()
    {
        long now = clock.GetUtcNow().UtcDateTime.ToFileTimeUtc();
        lock (_gate)
        {
            if (_phase != SandboxMatchPhase.Deployed)
            {
                throw new InvalidDataException("请先部署红蓝舰队后再开始交战。");
            }
            _phase = SandboxMatchPhase.Running;
            _lastTickAt = now;
            foreach (var unit in _units)
            {
                unit.WeaponReadyAt = now;
                unit.MissileReadyAt = now;
            }
            AddLogLocked($"交战开始，红队{SandboxBattlefieldRules.PriorityLabel(_redOrder.Priority)}，"
                + $"蓝队{SandboxBattlefieldRules.PriorityLabel(_blueOrder.Priority)}。", highlight: true);
            RebuildSnapshotLocked();
            return BuildSnapshotLocked();
        }
    }

    public SandboxBattlefieldSnapshot Pause()
    {
        lock (_gate)
        {
            if (_phase == SandboxMatchPhase.Running)
            {
                _phase = SandboxMatchPhase.Paused;
                foreach (var unit in _units.Where(u => u.Alive))
                {
                    unit.Velocity = SpacePosition.Zero;
                    unit.Tackled = false;
                    unit.WarpDisrupted = false;
                    unit.Weapon = null;
                    unit.Navigation = new(SpacePosition.Zero, 0, 0, 0, null, NpcNavigationState.Idle);
                }
                AddLogLocked("已暂停交战。");
                RebuildSnapshotLocked();
            }
            return BuildSnapshotLocked();
        }
    }

    public SandboxBattlefieldSnapshot Resume()
    {
        long now = clock.GetUtcNow().UtcDateTime.ToFileTimeUtc();
        lock (_gate)
        {
            if (_phase == SandboxMatchPhase.Paused)
            {
                long pause = Math.Max(0, now - _lastTickAt);
                foreach (var unit in _units.Where(u => u.Alive))
                {
                    unit.WeaponReadyAt += pause;
                    unit.MissileReadyAt += pause;
                    unit.RepairReadyAt += pause;
                }
                _phase = SandboxMatchPhase.Running;
                _lastTickAt = now;
                AdvanceTransits();
                AddLogLocked("继续交战。");
                RebuildSnapshotLocked();
            }
            return BuildSnapshotLocked();
        }
    }

    public SandboxBattlefieldSnapshot Rematch(Func<int, string>? displayName = null)
    {
        SandboxDeployRequest? req;
        Func<int, string>? names;
        lock (_gate)
        {
            req = _lastRequest;
            names = displayName ?? _lastDisplayName;
        }
        if (req is null)
        {
            throw new InvalidDataException("还没有可重开的舰队配置，请先部署一场对战。");
        }
        return Deploy(req, names);
    }

    public SandboxBattlefieldSnapshot Clear()
    {
        lock (_gate)
        {
            _units.Clear();
            _waves.Clear();
            _destroyedIds.Clear();
            _logs.Clear();
            _highlights.Clear();
            _ticks.Reset();
            _redOrder = default;
            _blueOrder = default;
            _snapshotContacts = [];
            _activeSystemId = 0;
            _phase = SandboxMatchPhase.Idle;
            _lastRequest = null;
            _lastDisplayName = null;
            _center = SpacePosition.Zero;
            _matchId = 0;
            _lastTickAt = 0;
            _winner = null;
            _endReason = "";
            _elapsedTicks = 0;
            return BuildSnapshotLocked();
        }
    }

    public int Advance(long? nowOverride = null)
    {
        lock (_gate)
        {
            if (_phase != SandboxMatchPhase.Running || _units.Count == 0)
            {
                return 0;
            }
            long started = Stopwatch.GetTimestamp();
            long allocated = GC.GetAllocatedBytesForCurrentThread();
            long now = nowOverride ?? clock.GetUtcNow().UtcDateTime.ToFileTimeUtc();
            double dt = Math.Clamp((now - _lastTickAt) / (double)TimeSpan.TicksPerSecond, 0.25, 2.0);
            _lastTickAt = now;
            _elapsedTicks = checked(_elapsedTicks + (long)(dt * TimeSpan.TicksPerSecond));

            AdvanceWaves();
            AdvanceTransits();
            int actions = 0;
            List<UnitState> redAlive = new(SandboxBattlefieldRules.MaxUnitsPerTeam);
            List<UnitState> blueAlive = new(SandboxBattlefieldRules.MaxUnitsPerTeam);
            foreach (var unit in _units)
            {
                if (!unit.OnGrid)
                {
                    continue;
                }
                var hp = unit.Health.Remaining.Fractions(unit.Health.Defense);
                unit.LayerFractions = hp.Shield + hp.Armor + hp.Structure;
                unit.Attackers = 0;
                unit.ShieldRepaired = false;
                unit.ArmorRepaired = false;
                (unit.Team == SandboxTeam.Red ? redAlive : blueAlive).Add(unit);
            }

            // Choose focus and support anchors from the same pre-move positions.
            var redPrimary = Primary(_redOrder, redAlive, blueAlive);
            var bluePrimary = Primary(_blueOrder, blueAlive, redAlive);
            foreach (var unit in _units)
            {
                if (!unit.OnGrid || unit.BeaconWaveId.HasValue)
                {
                    continue;
                }
                var allies = unit.Team == SandboxTeam.Red ? redAlive : blueAlive;
                var enemies = unit.Team == SandboxTeam.Red ? blueAlive : redAlive;
                bool support = unit.Role == SandboxRole.Logistics;
                var primary = unit.Team == SandboxTeam.Red ? redPrimary : bluePrimary;
                var order = unit.Team == SandboxTeam.Red ? _redOrder : _blueOrder;
                var target = support ? Anchor(unit, allies) : primary ?? (enemies.Count == 0 ? null : PickTarget(unit, enemies, order.Priority));
                unit.Target = target;
                if (target is null)
                {
                    unit.Velocity = SpacePosition.Zero;
                    unit.Weapon = null;
                    unit.Navigation = new(SpacePosition.Zero, 0, 0, 0, null, NpcNavigationState.Idle);
                }
            }
            foreach (var unit in _units)
            {
                if (unit.OnGrid && !unit.BeaconWaveId.HasValue && unit.Target is { } target)
                {
                    if (unit.Role != SandboxRole.Logistics)
                    {
                        target.Attackers++;
                        Move(unit, target, dt);
                    }
                    else if (!Evade(unit, target, unit.Team == SandboxTeam.Red ? blueAlive : redAlive, dt))
                    {
                        Move(unit, target, dt);
                    }
                    actions++;
                }
            }
            // Every ship plots against the same start-of-tick positions, including evasive logistics.
            foreach (var unit in _units)
            {
                if (unit.OnGrid && !unit.BeaconWaveId.HasValue)
                {
                    unit.Position += unit.Velocity * dt;
                }
            }
            UpdateTackle(dt);

            // Resolve both sides' volleys together. A lethal shot cannot cancel an enemy shot already due.
            List<(UnitState Attacker, UnitState Target, DamageVector Damage)> volleys = [];
            foreach (var unit in _units)
            {
                if (!unit.OnGrid || unit.BeaconWaveId.HasValue || unit.Role == SandboxRole.Logistics || unit.Target is not { OnGrid: true } target)
                {
                    continue;
                }

                double range = Math.Max(0, unit.Position.DistanceTo(target.Position) - unit.Definition.Radius - target.Definition.Radius);
                double maxFireRange = Math.Max(unit.Definition.Entry.EffectiveRangeMeters * 1.35, 10_000);
                if (range > maxFireRange)
                {
                    unit.Weapon = null;
                    continue;
                }

                bool fired = false;
                if (unit.Definition.HasDirectWeapon && now >= unit.WeaponReadyAt)
                {
                    volleys.Add((unit, target, FireDirect(unit, target, range, now)));
                    fired = true;
                    actions++;
                }
                if (unit.Definition.HasMissileWeapon && unit.Definition.MissileWarhead is not null && now >= unit.MissileReadyAt)
                {
                    volleys.Add((unit, target, FireMissile(unit, target, now)));
                    fired = true;
                    actions++;
                }
                if (!fired && unit.Weapon is not null && unit.Weapon.TargetId != target.Id)
                {
                    unit.Weapon = null;
                }
            }

            foreach (var volley in volleys)
            {
                if (volley.Target.Alive)
                {
                    ApplyDamage(volley.Attacker, volley.Target, volley.Damage, now);
                }
            }
            int repairs = 0;
            foreach (var unit in _units)
            {
                if (unit.OnGrid && unit.Role == SandboxRole.Logistics
                    && RepairAlly(unit, unit.Team == SandboxTeam.Red ? redAlive : blueAlive, now))
                {
                    actions++;
                    repairs++;
                }
            }
            // A destroyed interceptor cannot hold its target for another tick.
            if (redAlive.Count + blueAlive.Count != _units.Count(u => u.OnGrid))
            {
                UpdateTackle(0);
            }

            InterruptLostScouts();
            // 3. Check end conditions.
            int remainingRed = _units.Count(u => u.Alive && u.Team == SandboxTeam.Red);
            int remainingBlue = _units.Count(u => u.Alive && u.Team == SandboxTeam.Blue);
            if (remainingRed == 0 || remainingBlue == 0)
            {
                _phase = SandboxMatchPhase.Finished;
                _winner = remainingRed > 0 ? SandboxTeam.Red : remainingBlue > 0 ? SandboxTeam.Blue : null;
                _endReason = _winner switch
                {
                    SandboxTeam.Red => "红队全歼蓝队，获得胜利！",
                    SandboxTeam.Blue => "蓝队全歼红队，获得胜利！",
                    _ => "双方同归于尽。",
                };
                StopSurvivorsLocked();
                AddLogLocked(_endReason, highlight: true);
            }
            else if (ElapsedSecondsLocked >= _maxDurationSeconds)
            {
                _phase = SandboxMatchPhase.Finished;
                _winner = remainingRed > remainingBlue ? SandboxTeam.Red : remainingBlue > remainingRed ? SandboxTeam.Blue : null;
                _endReason = _winner switch
                {
                    SandboxTeam.Red => "已达时长上限，红队存活数领先获胜。",
                    SandboxTeam.Blue => "已达时长上限，蓝队存活数领先获胜。",
                    _ => "已达时长上限，双方平局。",
                };
                StopSurvivorsLocked();
                AddLogLocked(_endReason, highlight: true);
            }

            RebuildSnapshotLocked();
            _ticks.Record(started, allocated, volleys.Count, repairs);
            return actions;
        }
    }

    public IReadOnlyList<NpcContact> ReadContacts(int systemId, SpacePosition viewerPosition, long now)
    {
        var snapshot = Volatile.Read(ref _snapshotContacts);
        if (snapshot.Length == 0 || Volatile.Read(ref _activeSystemId) != systemId)
        {
            return [];
        }
        return snapshot
            .Where(contact => viewerPosition.DistanceTo(contact.Position) <= SandboxBattlefieldRules.VisibilityRangeMeters)
            .ToArray();
    }

    public bool WasDestroyed(long npcId)
    {
        lock (_gate)
        {
            return _destroyedIds.Contains(npcId);
        }
    }

    private static UnitState? Anchor(UnitState support, List<UnitState> allies) =>
        allies.Where(a => a != support && a.Alive)
            .MinBy(a => (a.Role == SandboxRole.Damage ? 0 : 100_000) + support.Position.DistanceTo(a.Position));

    private static double Separation(UnitState a, UnitState b) =>
        Math.Max(0, a.Position.DistanceTo(b.Position) - a.Definition.Radius - b.Definition.Radius);

    private static void Move(UnitState unit, UnitState target, double dt)
    {
        var fit = unit.Definition.Entry;
        double desired = fit.Role switch
        {
            SandboxRole.Tackle => Math.Min(5500, (fit.WebRangeMeters > 0 ? fit.WebRangeMeters : fit.TackleRangeMeters) * 0.55),
            SandboxRole.Logistics => Math.Min(14_000, fit.RepairRangeMeters * 0.45),
            _ when fit.Tactic == SandboxTactic.Kite => Math.Clamp(unit.Definition.Optimal * 0.92, 25_000, 45_000),
            _ when fit.Tactic == SandboxTactic.Brawl => Math.Min(8000, fit.EffectiveRangeMeters * 0.5),
            _ => Math.Clamp(fit.EffectiveRangeMeters * 0.72, 2500, 45_000),
        };
        var delta = target.Position - unit.Position;
        var radial = delta.Length > 1 ? delta.Unit : new SpacePosition(1, 0, 0);
        // Mirror the formation's half-turn around Z, including the orbit and pole fallback.
        var tangent = radial.Cross(new(0, 0, 1));
        if (tangent.Length < 0.01)
        {
            tangent = radial.Cross(new(0, unit.Team == SandboxTeam.Red ? 1 : -1, 0));
        }
        double range = Separation(unit, target);
        double speed = unit.SpeedLimit;
        double correction = Math.Clamp((range - desired) / Math.Max(1, dt * speed * 1.7), -1, 1);
        bool closing = correction >= 1;
        double orbit = Math.Sqrt(Math.Max(0, 1 - correction * correction));
        unit.Velocity = (radial * correction + tangent.Unit * orbit) * speed;
        unit.Navigation = new(unit.Velocity, 1, target.Id, desired, null,
            closing ? NpcNavigationState.Pursuing : NpcNavigationState.Orbiting);
    }

    private bool RepairAlly(UnitState medic, List<UnitState> allies, long now)
    {
        if (now < medic.RepairReadyAt)
        {
            return false;
        }
        var fit = medic.Definition.Entry;
        bool shield = fit.Repair == SandboxRepair.Shield;
        UnitState? patient = null;
        double best = double.PositiveInfinity;
        double restored = 0;
        foreach (var other in allies)
        {
            if (other == medic || !other.Alive || Separation(medic, other) > fit.RepairRangeMeters)
            {
                continue;
            }
            var health = other.Health;
            double max = shield ? health.Defense.Shield : health.Defense.Armor;
            double current = shield ? health.Remaining.Shield : health.Remaining.Armor;
            if (max <= 0 || current >= max)
            {
                continue;
            }
            // Split same-layer reps unless a patient is critical. Use the updated HP after each actual transfer.
            double fraction = current / max;
            double score = fraction - Math.Min(other.Attackers, 4) * 0.04;
            // A second ready medic cannot repair itself. Cover it first when both patients are equally exposed.
            if (other.Role == SandboxRole.Logistics && other.Definition.Entry.Repair == fit.Repair && now >= other.RepairReadyAt)
            {
                score -= 0.05;
            }
            if (fraction > 0.25 && (shield ? other.ShieldRepaired : other.ArmorRepaired))
            {
                score += 1;
            }
            if (score < best)
            {
                patient = other;
                best = score;
                restored = Math.Min(fit.RepairAmount, max - current);
            }
        }
        if (patient is null)
        {
            medic.Weapon = null;
            return false;
        }
        var hp = patient.Health.Remaining;
        var updated = shield ? hp with { Shield = hp.Shield + restored } : hp with { Armor = hp.Armor + restored };
        patient.Health = patient.Health with { Remaining = updated };
        patient.HealthRevision++;
        patient.ShieldRepaired |= shield;
        patient.ArmorRepaired |= !shield;
        patient.RepairReceived += restored;
        medic.RepairReadyAt = checked(now + (long)(fit.RepairCycleMs * TimeSpan.TicksPerMillisecond));
        medic.Weapon = new(patient.Id, shield ? 3608 : 26914, now, fit.RepairCycleMs)
        {
            Visual = shield ? NpcWeaponVisual.ShieldTransfer : NpcWeaponVisual.ArmorTransfer,
        };
        medic.Repaired += restored;
        AddLogLocked($"{medic.Name} 为 {patient.Name} 修复{(shield ? "护盾" : "装甲")} {restored:N0}，累计 {medic.Repaired:N0}。");
        return true;
    }

    private static DamageVector FireDirect(UnitState attacker, UnitState target, double range, long now)
    {
        var def = attacker.Definition;
        var (spoolMult, nextCycles) = NpcDirectWeaponRules.Disintegrator(
            def.Attributes,
            attacker.SpoolCycles,
            attacker.LastSpoolTargetId,
            target.Id,
            attacker.WeaponReadyAt,
            now
        );
        attacker.SpoolCycles = nextCycles;
        attacker.LastSpoolTargetId = target.Id;

        double roll = attacker.Clone ? 0 : RandomNumberGenerator.GetInt32(1_000_000) / 1_000_000.0;
        double quality;
        if (attacker.Clone)
        {
            double bands = Math.Max(0, range - def.Optimal) / Math.Max(1, def.Falloff);
            double application = Math.Clamp(target.Definition.SignatureRadius / (0.04 * target.Velocity.Length + 1), 0.45, 1);
            quality = Math.Pow(0.5, bands * bands) * application;
        }
        else if (
            def.Attributes.GetValueOrDefault(DogmaAttributeId.TrackingSpeed) <= 0
            && NpcDirectWeaponRules.ChainLightning(def.Attributes) is null
        )
        {
            // Some NPC hulls omit explicit tracking; apply clean range falloff so combat never stalls at 0%.
            double optimal = Math.Max(5_000, def.Entry.EffectiveRangeMeters * 0.8);
            double chance = range <= optimal ? 0.85 : Math.Max(0.2, 0.85 * (optimal / range));
            quality = CombatDamage.ShotQuality(chance, roll);
        }
        else
        {
            quality = NpcDirectWeaponRules.Quality(
                def.Attributes,
                range,
                CombatDamage.AngularVelocity(target.Position - attacker.Position, target.Velocity - attacker.Velocity),
                target.Definition.SignatureRadius,
                target.Velocity.Length,
                roll
            );
        }

        DamageVector incoming = def.DirectDamage.Scale(spoolMult * quality);
        attacker.WeaponReadyAt = checked(now + (long)(def.DirectCycleMs * TimeSpan.TicksPerMillisecond));
        attacker.Weapon = new(target.Id, def.TurretTypeId, now, def.DirectCycleMs)
        {
            Visual = !attacker.Clone ? NpcWeaponVisual.Default : def.TurretTypeId switch
            {
                47914 or 47922 => NpcWeaponVisual.Disintegrator,
                3041 or 3520 => NpcWeaponVisual.Default,
                _ => NpcWeaponVisual.Projectile,
            },
        };
        return incoming;
    }

    private DamageVector FireMissile(UnitState attacker, UnitState target, long now)
    {
        var def = attacker.Definition;
        var warhead = def.MissileWarhead!;
        double factor = MissileRules.Application(warhead, target.Definition.SignatureRadius, target.Velocity.Length);
        DamageVector incoming = warhead.Damage.Scale(factor);
        attacker.MissileReadyAt = checked(now + (long)(def.MissileCycleMs * TimeSpan.TicksPerMillisecond));
        attacker.Weapon = new(target.Id, def.TurretTypeId, now, def.MissileCycleMs)
        {
            Visual = def.ChargeGroupId > 0 ? NpcWeaponVisual.Missile : NpcWeaponVisual.Default,
            MissileId = _nextNpcId++,
            ChargeTypeId = def.ChargeTypeId,
            ChargeGroupId = def.ChargeGroupId,
        };
        return incoming;
    }

    private void ApplyDamage(UnitState attacker, UnitState target, DamageVector incoming, long now)
    {
        var result = CombatDamage.Apply(target.Health.Remaining, target.Health.Defense, incoming, target.Id, now);
        attacker.DamageDealt += result.Applied;
        target.DamageTaken += result.Applied;
        target.Health = target.Health with { Remaining = result.Remaining };
        target.HealthRevision++;
        if (result.Remaining.Destroyed)
        {
            target.Alive = false;
            target.Target = null;
            target.Velocity = SpacePosition.Zero;
            target.Weapon = null;
            _destroyedIds.Add(target.Id);
            attacker.Kills++;
            target.Tackled = false;
            target.WarpDisrupted = false;
            target.DestroyedAt = ElapsedSecondsLocked;
            AddLogLocked($"{attacker.Name} 击毁了 {target.Name}，累计输出 {attacker.DamageDealt:N0}，击杀 {attacker.Kills}。", highlight: true);
            ReleaseFocus(target);
            foreach (var other in _units)
            {
                if (other.Target == target)
                {
                    other.Target = null;
                    other.Navigation = new(SpacePosition.Zero, 0, 0, 0, null, NpcNavigationState.Idle);
                }
                if (other.Weapon?.TargetId == target.Id)
                {
                    other.Weapon = null;
                }
            }
        }
    }

    private static UnitState PickTarget(UnitState attacker, List<UnitState> enemies, SandboxPriority priorityMode)
    {
        bool nearest = priorityMode == SandboxPriority.Nearest;
        bool squad = attacker.Clone || attacker.Role == SandboxRole.Tackle;
        var existing = !nearest && !squad && attacker.Target is { OnGrid: true } current ? current : null;
        UnitState best = enemies[0];
        double minimum = double.PositiveInfinity;
        foreach (var enemy in enemies)
        {
            if (!nearest && enemy.BeaconWaveId.HasValue && Separation(attacker, enemy) < 55_000)
            {
                return enemy;
            }
            if (existing is not null)
            {
                continue;
            }
            double score;
            if (nearest)
            {
                score = Separation(attacker, enemy);
            }
            else if (squad)
            {
                double priority = enemy.Role == SandboxRole.Logistics ? -9_000 : enemy.Role == SandboxRole.Tackle ? 4_000 : 0;
                score = enemy.LayerFractions * 13_000 + priority + attacker.Position.DistanceTo(enemy.Position) * 0.35;
            }
            else
            {
                score = attacker.Position.DistanceTo(enemy.Position) * (0.65 + 0.35 * (enemy.LayerFractions / 3.0));
            }
            if (score < minimum)
            {
                best = enemy;
                minimum = score;
            }
        }
        return existing ?? best;
    }

    private List<UnitState> Formation(
        SandboxTeam team, List<SandboxNpcDefinition> defs, IReadOnlyList<SandboxFleetEntry> fleet,
        SandboxLayout? requested, SpacePosition origin, Func<int, string>? displayName
    )
    {
        List<UnitState> result = [];
        var layout = requested ?? new();
        if (layout.Shape is SandboxFormation.Tactical or SandboxFormation.Guard)
        {
            defs = defs.OrderBy(d => d.Entry.Role == SandboxRole.Logistics ? 3 :
                d.Entry.Role == SandboxRole.Recon ? 2 : d.Entry.Role == SandboxRole.Tackle ? 0 : 1).ToList();
        }
        int ordinal = _units.Count(u => u.Team == team);
        string prefix = team == SandboxTeam.Red ? "[红队]" : "[蓝队]";
        Dictionary<int, int> counts = defs.GroupBy(d => d.Entry.TypeId).ToDictionary(g => g.Key, g => g.Count());
        Dictionary<int, int> seen = [];
        double spacing = Math.Max(layout.Spacing, defs.Max(d => d.Radius) * 2 + 100);
        for (int i = 0; i < defs.Count; i++)
        {
            var def = defs[i];
            var pos = origin + Offset(layout, team, defs, i, spacing);
            pos = ClearLanding(pos, def.Radius, result);

            string baseName = displayName?.Invoke(def.Entry.TypeId) ?? def.Entry.Name;
            int index = seen.GetValueOrDefault(def.Entry.TypeId) + 1;
            seen[def.Entry.TypeId] = index;
            string name = counts[def.Entry.TypeId] > 1 ? $"{prefix} {baseName} #{index}" : $"{prefix} {baseName}";

            if (def.Type.CategoryId == (int)InventoryCategory.Ship)
            {
                var key = fleet.First(e => e.TypeId == def.Entry.TypeId).SquadKey;
                var squad = SandboxFleetFits.Squads.FirstOrDefault(s => s.Key == key);
                string color = team == SandboxTeam.Red ? "红队" : "蓝队";
                name = $"[{color}·{squad?.Callsign ?? "游击队"}] {def.Entry.Name} · 飞行员#{ordinal + i + 1}";
            }
            long id = _nextNpcId++;
            result.Add(
                new UnitState
                {
                    Id = id,
                    Team = team,
                    Definition = def,
                    Name = name,
                    Position = pos,
                    Health = new(id, def.Defense, def.Defense.Undamaged),
                }
            );
        }
        return result;
    }

    private static int ValidateFleet(IReadOnlyList<SandboxFleetEntry>? fleet, string label)
    {
        if (fleet is null)
        {
            return 0;
        }
        int total = 0;
        foreach (var entry in fleet)
        {
            if (entry.Count < 0)
            {
                throw new InvalidDataException($"{label}舰船数量不能为负数。");
            }
            if (entry.Count > SandboxBattlefieldRules.MaxUnitsPerTeam - total)
            {
                throw new InvalidDataException($"{label}最多同时部署 {SandboxBattlefieldRules.MaxUnitsPerTeam} 艘舰船。");
            }
            total += entry.Count;
        }
        return total;
    }

    private static List<SandboxNpcDefinition> ResolveFleet(SandboxNpcCatalog catalog, IReadOnlyList<SandboxFleetEntry> fleet, string label)
    {
        List<SandboxNpcDefinition> result = [];
        foreach (var entry in fleet)
        {
            if (entry.Count == 0)
            {
                continue;
            }
            var def = catalog.Find(entry.TypeId)
                ?? throw new InvalidDataException($"{label}包含不支持对战的 TypeID：{entry.TypeId}。");
            for (int i = 0; i < entry.Count; i++)
            {
                result.Add(def);
            }
        }
        return result;
    }

    private void StopSurvivorsLocked()
    {
        _waves.Clear();
        _units.RemoveAll(u => u.Transit is not null);
        foreach (var unit in _units)
        {
            string role = unit.Role switch
            {
                SandboxRole.Logistics => "后勤",
                SandboxRole.Recon => "侦察",
                SandboxRole.Tackle => "反跳",
                _ => "输出",
            };
            unit.BeaconWaveId = null;
            unit.Beacon = null;
            unit.Jumped = false;
            AddLogLocked($"[{role}] {unit.Name} · 伤害 {unit.DamageDealt:N0} · 维修 {unit.Repaired:N0} · 击杀 {unit.Kills}");
            unit.Velocity = SpacePosition.Zero;
            unit.Weapon = null;
            unit.Tackled = false;
            unit.WarpDisrupted = false;
            unit.Target = null;
            unit.Navigation = new(SpacePosition.Zero, 0, 0, 0, null, NpcNavigationState.Idle);
        }
    }

    private void RebuildSnapshotLocked()
    {
        int nowStamp = 0;
        _snapshotContacts = _units
            .Where(u => u.Alive)
            .Select(u => new NpcContact(
                u.Id,
                u.Definition.Type.Id,
                u.Definition.Type.GroupId,
                u.Definition.Type.CategoryId,
                u.Definition.CorporationId,
                u.Name,
                _activeSystemId,
                u.Position,
                u.Definition.Mass,
                u.Definition.Radius,
                u.SpeedLimit,
                u.Definition.Agility,
                u.Health,
                u.Weapon,
                u.Navigation,
                nowStamp,
                false,
                u.Team == SandboxTeam.Red ? NpcRole.Pirate : NpcRole.Navy,
                u.Definition.FactionId,
                u.HealthRevision
            )
            {
                StandingThresholds = u.Team == SandboxTeam.Red ? RedThresholds : BlueThresholds,
                BountyCents = 0,
                Warp = _phase == SandboxMatchPhase.Paused ? null : u.Transit,
                SandboxBeacon = u.Beacon,
                SandboxJumpIn = u.Jumped && _elapsedTicks - u.EnteredAt < 2 * TimeSpan.TicksPerSecond,
            })
            .ToArray();
    }

    private int ElapsedSecondsLocked => (int)(_elapsedTicks / TimeSpan.TicksPerSecond);

    private void AddLogLocked(string message, bool highlight = false)
    {
        int secs = ElapsedSecondsLocked;
        SandboxLogEntry entry = new($"{secs / 60:00}:{secs % 60:00}", message);
        _logs.Insert(0, entry);
        if (highlight)
        {
            _highlights.Insert(0, entry);
            if (_highlights.Count > MaxLogEntries)
            {
                _highlights.RemoveAt(MaxLogEntries);
            }
        }
        if (_logs.Count > MaxLogEntries)
        {
            _logs.RemoveRange(MaxLogEntries, _logs.Count - MaxLogEntries);
        }
    }

    private SandboxBattlefieldSnapshot BuildSnapshotLocked()
    {
        int redCount = 0;
        int redAlive = 0;
        int blueAlive = 0;
        double redDamage = 0;
        double blueDamage = 0;
        foreach (var unit in _units)
        {
            if (unit.Team == SandboxTeam.Red)
            {
                redCount++;
                redAlive += unit.Alive ? 1 : 0;
                redDamage += unit.DamageDealt;
            }
            else
            {
                blueAlive += unit.Alive ? 1 : 0;
                blueDamage += unit.DamageDealt;
            }
        }
        int blueCount = _units.Count - redCount;
        var unitSnapshots = _units
            .Select(u =>
            {
                var frac = u.Health.Remaining.Fractions(u.Health.Defense);
                return new SandboxUnitSnapshot(
                    u.Id,
                    u.Team,
                    u.Definition.Type.Id,
                    u.Name,
                    u.Alive,
                    Math.Round(frac.Shield * 100, 1),
                    Math.Round(frac.Armor * 100, 1),
                    Math.Round(frac.Structure * 100, 1),
                    u.Role == SandboxRole.Logistics ? u.Weapon?.TargetId : u.Target?.Id,
                    Math.Round(u.DamageDealt),
                    u.Kills,
                    u.Role,
                    Math.Round(u.Repaired, 1),
                    u.Tackled,
                    u.SpeedLimit,
                    u.Definition.Entry.Tactic,
                    u.Transit is not null,
                    u.BeaconWaveId.HasValue,
                    u.WarpDisrupted,
                    Math.Round(u.DamageTaken),
                    Math.Round(u.RepairReceived, 1),
                    Math.Round(u.ControlSeconds, 1),
                    Math.Round(u.ControlledSeconds, 1),
                    u.DestroyedAt,
                    u.Position
                );
            })
            .ToArray();

        return new(
            _matchId,
            _phase,
            _activeSystemId,
            _center,
            _winner,
            _endReason,
            ElapsedSecondsLocked,
            _maxDurationSeconds,
            new(SandboxTeam.Red, redCount, redAlive, redCount - redAlive, Math.Round(redDamage)),
            new(SandboxTeam.Blue, blueCount, blueAlive, blueCount - blueAlive, Math.Round(blueDamage)),
            unitSnapshots,
            _logs.ToArray(),
            _waves.Select(WaveSnapshot).ToArray(),
            _redOrder,
            _blueOrder,
            _highlights.ToArray(),
            _ticks.Read()
        );
    }
}
