using Eden.Gameplay.Combat;
using Eden.Gameplay.Flight;
using Eden.Gameplay.Inventory;
using Eden.World.Catalog;

namespace Eden.World.Combat.Sandbox;

internal sealed partial class SandboxBattlefieldService
{
    // All deadlines are match time. No persisted fleet, beacon, travel or inventory records.
    private const int IgnitionSeconds = 3;
    private const int FirstJumpSeconds = 5;
    private const int FieldTailSeconds = 2;
    private const double WarpRunIn = 320_000;
    private readonly List<Wave> _waves = [];
    private long _nextWaveId = 1;

    private sealed class Wave(long id, SandboxWaveRequest request, List<SandboxNpcDefinition> ships, int readyAt)
    {
        public long Id { get; } = id;
        public SandboxWaveRequest Order { get; } = request;
        public List<SandboxNpcDefinition> Ships { get; } = ships;
        public int ReadyAt { get; } = readyAt;
        public UnitState? Scout { get; set; }
        public int? Started { get; set; }
        public List<UnitState>? Formation { get; set; }
        public int Sent { get; set; }
        public int Pending => Ships.Count - Sent;
        public SpacePosition Direction { get; set; } = SpacePosition.Zero;
        public int LastArrival { get; set; }
        public bool UsesField => Order.Entry is SandboxEntry.Cyno or SandboxEntry.Bridge or SandboxEntry.CovertBridge;
    }

    private static string TeamName(SandboxTeam team) => team == SandboxTeam.Red ? "红队" : "蓝队";

    private static void ValidateLayout(SandboxLayout? layout)
    {
        if (layout is not null && (!Enum.IsDefined(layout.Shape) || !double.IsFinite(layout.Spacing)
            || layout.Spacing is < 500 or > 10_000 || layout.Heading is < -180 or > 180))
        {
            throw new InvalidDataException("阵型参数无效，间距应为 0.5–10 km，朝向应为 -180° 至 180°。");
        }
    }

    private static SpacePosition Offset(
        SandboxLayout layout, SandboxTeam team, List<SandboxNpcDefinition> defs, int index, double spacing
    )
    {
        int count = defs.Count;
        int width = (int)Math.Ceiling(Math.Sqrt(count));
        double column = index % width - (width - 1) / 2d;
        double row = index / width - ((count - 1) / width) / 2d;
        double angle = index * Math.Tau / count;
        double ring = Math.Max(1, count / Math.Tau);
        double side = index % 2 == 0 ? 1 : -1;
        double rank = (index + 1) / 2;
        var fit = defs[index].Entry;
        bool support = fit.Role == SandboxRole.Logistics;
        (double forward, double across, double height) = layout.Shape switch
        {
            SandboxFormation.Line => (0d, index - (count - 1) / 2d, 0d),
            SandboxFormation.Wedge => (-rank, side * rank, 0d),
            SandboxFormation.Guard when support => (0d, column * 0.5, 0d),
            SandboxFormation.Guard => (ring * Math.Cos(angle), ring * Math.Sin(angle), 0d),
            SandboxFormation.Spread => (row * 1.5, column * 2, side * (1 + index % 3)),
            SandboxFormation.Tactical => (support ? -3d : fit.Role == SandboxRole.Tackle ? 2d :
                fit.Role == SandboxRole.Recon ? -2d : fit.Tactic == SandboxTactic.Kite ? -1d : 0d, column, row),
            _ => (0d, column, row),
        };
        var (sin, cos) = Math.SinCos(layout.Heading * Math.PI / 180);
        if (team == SandboxTeam.Blue)
        {
            // Rotate exactly 180 degrees so floating-point noise cannot break a nearest-target tie.
            sin = -sin;
            cos = -cos;
        }
        return new((forward * cos - across * sin) * spacing, (forward * sin + across * cos) * spacing, height * spacing);
    }

    private SpacePosition ClearLanding(SpacePosition point, float radius, List<UnitState>? others = null)
    {
        // Shift above each overlapping hull. Yields distinct positions even for multiple capitals at one beacon.
        bool moved;
        do
        {
            moved = false;
            foreach (var neighbor in others is null ? _units : _units.Concat(others))
            {
                if (!neighbor.OnGrid)
                {
                    continue;
                }
                double clearance = radius + neighbor.Definition.Radius + 100;
                if (point.DistanceTo(neighbor.Position) < clearance)
                {
                    point = new(point.X, point.Y, neighbor.Position.Z + clearance + 1);
                    moved = true;
                }
            }
        } while (moved);
        return point;
    }

    public SandboxBattlefieldSnapshot Reinforce(SandboxWaveRequest request, Func<int, string>? displayName = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateLayout(request.Layout);
        if (!Enum.IsDefined(request.Entry) || !Enum.IsDefined(request.Team) || !Enum.IsDefined(request.Trigger)
            || !Enum.IsDefined(request.Bearing) || !double.IsFinite(request.RangeMeters)
            || request.RangeMeters is < 0 or > 150_000 || request.DelaySeconds is < 0 or > 3600
            || request.Trigger == SandboxTrigger.LossPercent && request.Threshold is < 1 or > 100
            || request.Trigger == SandboxTrigger.Survivors && request.Threshold is < 1 or > SandboxBattlefieldRules.MaxUnitsPerTeam)
        {
            throw new InvalidDataException("增援方式、落点、延迟或触发条件无效。");
        }
        if (ValidateFleet(request.Fleet, "增援") == 0)
        {
            throw new InvalidDataException("请至少选择一艘增援舰。");
        }
        request = request with { Fleet = request.Fleet.ToArray() };
        using CatalogDbContext catalog = new(database.CatalogPath);
        var defs = ResolveFleet(SandboxNpcCatalog.Get(catalog), request.Fleet, "增援");
        lock (_gate)
        {
            if (_matchId != request.MatchId || _phase is not (SandboxMatchPhase.Running or SandboxMatchPhase.Deployed or SandboxMatchPhase.Paused))
            {
                throw new InvalidDataException("战场已切换或结束，请刷新后操作。");
            }
            int reserved = _waves.Where(w => w.Order.Team == request.Team).Sum(w => w.Pending);
            int active = _units.Count(u => u.Alive && u.Team == request.Team);
            if (active + reserved + defs.Count > SandboxBattlefieldRules.MaxUnitsPerTeam)
            {
                throw new InvalidDataException($"在场 {active} 艘、待命 {reserved} 艘，增援后每队最多 25 艘。");
            }
            Wave wave = new(_nextWaveId++, request, defs, ElapsedSecondsLocked + request.DelaySeconds);
            if (wave.UsesField)
            {
                wave.Scout = _units.FirstOrDefault(u => u.OnGrid && u.Team == request.Team && u.Role == SandboxRole.Recon
                    && (request.ScoutId is null || u.Id == request.ScoutId)
                    && !_waves.Any(w => w.Scout == u));
                if (wave.Scout is null)
                {
                    throw new InvalidDataException("该队需要一艘在场、存活且未被其他波次占用的长剑级侦察舰。");
                }
            }
            _waves.Add(wave);
            AddLogLocked($"{TeamName(request.Team)}增援 #{wave.Id} 已排队，共 {defs.Count} 艘。", highlight: true);
            if (_phase == SandboxMatchPhase.Running)
            {
                AdvanceWaves();
                AdvanceTransits();
                RebuildSnapshotLocked();
            }
            return BuildSnapshotLocked();
        }
    }

    public SandboxBattlefieldSnapshot CancelWave(long matchId, long waveId)
    {
        lock (_gate)
        {
            if (_matchId != matchId || _waves.FirstOrDefault(w => w.Id == waveId) is not { } wave)
            {
                throw new InvalidDataException("波次不存在或已完成。");
            }
            ReleaseWave(wave, "已取消，已出发的舰船保留");
            RebuildSnapshotLocked();
            return BuildSnapshotLocked();
        }
    }

    private SandboxWaveSnapshot WaveSnapshot(Wave wave)
    {
        var order = wave.Order;
        string stage = wave.ReadyAt > ElapsedSecondsLocked ? $"等待 {wave.ReadyAt - ElapsedSecondsLocked} 秒"
            : wave.Started is null ? order.Trigger switch
            {
                SandboxTrigger.LossPercent => $"等待损失 {order.Threshold}%",
                SandboxTrigger.Survivors => $"等待剩余 ≤ {order.Threshold} 艘",
                SandboxTrigger.EnemyCapital => "等待敌方旗舰",
                _ => "待出发",
            }
            : wave.UsesField && wave.Scout?.Beacon is null ? "诱导预热"
            : wave.UsesField ? "诱导已点亮" : "分批出发";
        return new(wave.Id, order.Team, order.Entry, wave.Pending, stage, wave.Scout?.Id);
    }

    private bool Ready(Wave wave)
    {
        if (ElapsedSecondsLocked < wave.ReadyAt)
        {
            return false;
        }
        var order = wave.Order;
        int total = _units.Count(u => u.Team == order.Team);
        int alive = _units.Count(u => u.Team == order.Team && u.Alive);
        return order.Trigger switch
        {
            SandboxTrigger.LossPercent => (total - alive) * 100 >= order.Threshold * total,
            SandboxTrigger.Survivors => alive <= order.Threshold,
            SandboxTrigger.EnemyCapital => _units.Any(u => u.OnGrid && u.Team != order.Team && u.Definition.Entry.ShipClassKey == "capital"),
            _ => true,
        };
    }

    private void ReleaseWave(Wave wave, string reason)
    {
        if (wave.Scout is { } scout)
        {
            scout.BeaconWaveId = null;
            scout.Beacon = null;
        }
        _waves.Remove(wave);
        AddLogLocked($"{TeamName(wave.Order.Team)}增援 #{wave.Id} {reason}，已出发 {wave.Sent} 艘。", highlight: true);
    }

    private void InterruptLostScouts()
    {
        foreach (var wave in _waves.Where(w => w.Scout is { Alive: false }).ToArray())
        {
            ReleaseWave(wave, "诱导舰被击毁，后续增援中断");
        }
    }

    private void AdvanceWaves()
    {
        foreach (var wave in _waves.ToArray())
        {
            var order = wave.Order;
            if (wave.Started is null)
            {
                if (!Ready(wave))
                {
                    continue;
                }
                wave.Started = ElapsedSecondsLocked;
                if (wave.Scout is { } light)
                {
                    light.BeaconWaveId = wave.Id;
                    light.Target = null;
                    light.Weapon = null;
                    light.Velocity = SpacePosition.Zero;
                    light.Navigation = new(SpacePosition.Zero, 0, 0, 0, null, NpcNavigationState.Idle);
                    AddLogLocked($"{light.Name} 停船，正在准备诱导。", highlight: true);
                }
            }
            int age = ElapsedSecondsLocked - wave.Started.Value;
            if (wave.Scout is { } scout)
            {
                if (age >= IgnitionSeconds && scout.Beacon is null)
                {
                    bool covert = order.Entry == SandboxEntry.CovertBridge;
                    scout.Beacon = new(
                        _nextNpcId++, covert ? CapitalTravelRules.CovertField : CapitalTravelRules.StandardField,
                        covert ? CapitalTravelRules.CovertFieldGroup : CapitalTravelRules.FieldGroup,
                        (int)InventoryCategory.Celestial, 0, scout.Position, 250
                    )
                    {
                        Solid = false,
                        IsGlobal = false,
                        Name = $"{TeamName(order.Team)} · {(covert ? "隐秘诱导" : "诱导信标")}",
                    };
                    AddLogLocked($"{scout.Name} 已点亮诱导，可被敌方集火。", highlight: true);
                }
                age -= FirstJumpSeconds;
            }
            if (age < 0)
            {
                continue;
            }
            if (wave.Formation is null)
            {
                double side = order.Team == SandboxTeam.Red ? -1 : 1;
                var bearing = order.Bearing == SandboxBearing.Random ? (SandboxBearing)Random.Shared.Next(4) : order.Bearing;
                wave.Direction = bearing switch
                {
                    SandboxBearing.EnemyRear => new(-side, 0, 0),
                    SandboxBearing.Left => new(0, side, 0),
                    SandboxBearing.Right => new(0, -side, 0),
                    _ => new(side, 0, 0),
                };
                var origin = wave.Scout?.Position ?? (bearing == SandboxBearing.Center ? _center : _center + wave.Direction * order.RangeMeters);
                wave.Formation = Formation(order.Team, wave.Ships, order.Fleet, order.Layout, origin, _lastDisplayName);
            }
            while (wave.Pending > 0 && (!order.Stagger || wave.Sent <= age))
            {
                var unit = wave.Formation[wave.Sent++];
                var landing = ClearLanding(unit.Position, unit.Definition.Radius);
                unit.EnteredAt = _elapsedTicks;
                unit.Position = landing;
                if (order.Entry == SandboxEntry.Warp)
                {
                    unit.Position = landing + wave.Direction * WarpRunIn;
                    unit.Transit = new(unit.Position, landing, 0, 3, 0);
                }
                unit.Jumped = wave.UsesField;
                _units.Add(unit);
                wave.LastArrival = ElapsedSecondsLocked;
                AddLogLocked($"{unit.Name} {(wave.UsesField ? "跳入" : unit.Transit is null ? "部署完成" : "开始跃迁")}。");
            }
            if (wave.Pending == 0 && (!wave.UsesField || ElapsedSecondsLocked - wave.LastArrival >= FieldTailSeconds))
            {
                ReleaseWave(wave, "已完成");
            }
        }
    }

    private void AdvanceTransits()
    {
        foreach (var unit in _units)
        {
            if (unit.Transit is not { } course)
            {
                continue;
            }
            double elapsed = (_elapsedTicks - unit.EnteredAt) / (double)TimeSpan.TicksPerSecond;
            var sample = course.SampleElapsed(elapsed, Math.Min(100, unit.Definition.MaxSpeed / 2));
            if (sample.Exited)
            {
                unit.Position = ClearLanding(course.Destination, unit.Definition.Radius);
                unit.Transit = null;
                unit.Velocity = SpacePosition.Zero;
                unit.Navigation = new(SpacePosition.Zero, 0, 0, 0, null, NpcNavigationState.Idle);
                AddLogLocked($"{unit.Name} 已脱离跃迁，加入战斗。");
            }
            else
            {
                unit.Transit = new(course.Origin, course.Destination, -(int)elapsed, 3, 0);
                unit.Position = sample.Position;
                unit.Velocity = sample.Velocity;
                unit.Navigation = new(unit.Velocity, 1, 0, 0, course.Destination, NpcNavigationState.Warping);
            }
        }
    }
}
