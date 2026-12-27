using Eden.Gameplay.Combat;
using Eden.Gameplay.Flight;

namespace Eden.World.Combat.Sandbox;

internal sealed partial class SandboxBattlefieldService
{
    private SandboxOrder _redOrder;
    private SandboxOrder _blueOrder;
    private readonly List<SandboxLogEntry> _highlights = [];

    public SandboxBattlefieldSnapshot Command(long matchId, SandboxTeam team, SandboxOrder order)
    {
        lock (_gate)
        {
            if (_matchId != matchId || _phase is not (SandboxMatchPhase.Deployed or SandboxMatchPhase.Running or SandboxMatchPhase.Paused))
            {
                throw new InvalidDataException("战场已切换或结束，请刷新后操作。");
            }
            if (!Enum.IsDefined(team) || !Enum.IsDefined(order.Priority))
            {
                throw new InvalidDataException("队伍或交战策略无效。");
            }
            string description = SandboxBattlefieldRules.PriorityLabel(order.Priority);
            if (order.FocusId is long id)
            {
                var target = _units.FirstOrDefault(u => u.Id == id && u.OnGrid && u.Team != team)
                    ?? throw new InvalidDataException("只能集火已落地且存活的敌舰。");
                description = $"集火 {target.Name}，击毁后恢复{description}";
            }
            if (team == SandboxTeam.Red)
            {
                _redOrder = order;
            }
            else
            {
                _blueOrder = order;
            }
            AddLogLocked($"{TeamName(team)}指令：{description}。", highlight: true);
            return BuildSnapshotLocked();
        }
    }

    private void ReleaseFocus(UnitState lost)
    {
        SandboxTeam team = lost.Team == SandboxTeam.Red ? SandboxTeam.Blue : SandboxTeam.Red;
        ref var order = ref (team == SandboxTeam.Red ? ref _redOrder : ref _blueOrder);
        if (order.FocusId == lost.Id)
        {
            order = order with { FocusId = null };
            AddLogLocked($"{TeamName(team)}集火目标已击毁，恢复{SandboxBattlefieldRules.PriorityLabel(order.Priority)}。", highlight: true);
        }
    }

    // Resolve a common primary once per team, before either side moves. Nearest is local to each ship.
    private static UnitState? Primary(SandboxOrder order, List<UnitState> allies, List<UnitState> enemies)
    {
        if (order.FocusId is long id)
        {
            return enemies.FirstOrDefault(e => e.Id == id);
        }
        if (allies.Count == 0 || order.Priority is SandboxPriority.Balanced or SandboxPriority.Nearest)
        {
            return null;
        }
        var center = allies.Aggregate(SpacePosition.Zero, (sum, u) => sum + u.Position) * (1.0 / allies.Count);
        UnitState? best = null;
        (double Health, double Distance) rank = default;
        foreach (var enemy in enemies)
        {
            bool matches = order.Priority switch
            {
                SandboxPriority.Logistics => enemy.Role == SandboxRole.Logistics,
                SandboxPriority.Tackle => enemy.Role == SandboxRole.Tackle,
                SandboxPriority.Cyno => enemy.BeaconWaveId.HasValue,
                _ => true,
            };
            if (!matches)
            {
                continue;
            }
            var score = (enemy.LayerFractions, center.DistanceTo(enemy.Position));
            if (best is null || score.CompareTo(rank) < 0)
            {
                best = enemy;
                rank = score;
            }
        }
        return best;
    }

    private static bool Evade(UnitState medic, UnitState anchor, List<UnitState> enemies, double dt)
    {
        var threat = enemies.MinBy(e => Separation(medic, e));
        if (threat is null || Separation(medic, threat) >= 18_000)
        {
            return false;
        }
        var away = medic.Position - threat.Position;
        if (away.Length < 1)
        {
            return false;
        }
        var velocity = away.Unit * medic.SpeedLimit;
        var next = medic.Position + velocity * dt;
        if (next.DistanceTo(anchor.Position) > medic.Definition.Entry.RepairRangeMeters * 0.75)
        {
            return false;
        }
        medic.Velocity = velocity;
        medic.Navigation = new(velocity, 1, 0, 0, next + away.Unit * 12_000);
        return true;
    }

    // Long points deny warp only. A short web reduces speed once, even if several ships apply it.
    private void UpdateTackle(double dt)
    {
        foreach (var unit in _units)
        {
            unit.IncomingPoint = false;
            unit.IncomingWeb = false;
        }
        foreach (var source in _units)
        {
            if (!source.OnGrid || source.Role != SandboxRole.Tackle || source.Target is not { OnGrid: true } victim)
            {
                continue;
            }
            var fit = source.Definition.Entry;
            double distance = Separation(source, victim);
            bool point = fit.TackleRangeMeters > 0 && distance <= fit.TackleRangeMeters;
            bool web = fit.WebRangeMeters > 0 && distance <= fit.WebRangeMeters;
            victim.IncomingPoint |= point;
            victim.IncomingWeb |= web;
            if (point || web)
            {
                source.ControlSeconds += dt;
            }
        }
        foreach (var unit in _units)
        {
            if (unit.IncomingPoint || unit.IncomingWeb)
            {
                unit.ControlledSeconds += dt;
            }
            if (unit.WarpDisrupted == unit.IncomingPoint && unit.Tackled == unit.IncomingWeb)
            {
                continue;
            }
            unit.WarpDisrupted = unit.IncomingPoint;
            unit.Tackled = unit.IncomingWeb;
            if (unit.Velocity.Length > unit.SpeedLimit)
            {
                unit.Velocity = unit.Velocity.Unit * unit.SpeedLimit;
                unit.Navigation = unit.Navigation with { Velocity = unit.Velocity };
            }
            string state = (unit.WarpDisrupted, unit.Tackled) switch
            {
                (true, true) => "被反跳并被网子减速 60%",
                (true, false) => "被反跳，航速正常",
                (false, true) => "被网子减速 60%",
                _ => "已脱离控制",
            };
            AddLogLocked($"{unit.Name} {state}。");
        }
    }
}
