using Eden.Gameplay.Flight;

namespace Eden.Gameplay.Combat;

public enum SandboxTeam
{
    Red = 1,
    Blue = 2,
}

public enum SandboxMatchPhase
{
    Idle = 0,
    Deployed = 1,
    Running = 2,
    Paused = 3,
    Finished = 4,
}

public enum SandboxRole
{
    Damage,
    Tackle,
    Logistics,
    Recon,
}

public enum SandboxPriority
{
    Balanced,
    Logistics,
    Tackle,
    Nearest,
    Weakest,
    Cyno,
}

public readonly record struct SandboxOrder(SandboxPriority Priority, long? FocusId = null);

public enum SandboxTactic
{
    Orbit,
    Kite,
    Brawl,
}

public enum SandboxRepair
{
    None,
    Shield,
    Armor,
}

public sealed record SandboxFleetEntry(int TypeId, int Count, string? SquadKey = null);

public sealed record SandboxSquad(string Key, string Label, string Callsign, IReadOnlyList<SandboxFleetEntry> Fleet);

public sealed record SandboxSquadOptions(IReadOnlyList<SandboxSquad> Squads, IReadOnlyList<SandboxNpcCatalogEntry> Hulls);

public enum SandboxFormation
{
    Grid,
    Line,
    Wedge,
    Guard,
    Spread,
    Tactical,
}

public enum SandboxEntry
{
    Direct,
    Warp,
    Cyno,
    Bridge,
    CovertBridge,
}

public enum SandboxBearing
{
    Rear,
    EnemyRear,
    Left,
    Right,
    Center,
    Random,
}

public enum SandboxTrigger
{
    Timer,
    LossPercent,
    Survivors,
    EnemyCapital,
}

public sealed record SandboxLayout(SandboxFormation Shape = SandboxFormation.Grid, double Spacing = 1500, int Heading = 0);

public sealed record SandboxWaveRequest(
    long MatchId,
    SandboxTeam Team,
    IReadOnlyList<SandboxFleetEntry> Fleet,
    SandboxEntry Entry = SandboxEntry.Warp,
    SandboxBearing Bearing = SandboxBearing.Rear,
    double RangeMeters = 40_000,
    SandboxLayout? Layout = null,
    int DelaySeconds = 0,
    SandboxTrigger Trigger = SandboxTrigger.Timer,
    int Threshold = 50,
    long? ScoutId = null,
    bool Stagger = true
);

public sealed record SandboxWaveSnapshot(
    long Id, SandboxTeam Team, SandboxEntry Entry, int Pending, string Status, long? ScoutId
);

public sealed record SandboxDeployRequest(
    int SystemId,
    SpacePosition Center,
    double SeparationMeters,
    IReadOnlyList<SandboxFleetEntry> RedFleet,
    IReadOnlyList<SandboxFleetEntry> BlueFleet,
    int MaxDurationSeconds = 900,
    SandboxLayout? RedLayout = null,
    SandboxLayout? BlueLayout = null,
    SandboxPriority RedPriority = SandboxPriority.Balanced,
    SandboxPriority BluePriority = SandboxPriority.Balanced
);

public sealed record SandboxNpcCatalogEntry(
    int TypeId,
    string Name,
    int GroupId,
    string GroupName,
    string FactionKey,
    string FactionLabel,
    double TotalHp,
    double EstimatedDps,
    double EffectiveRangeMeters,
    double MaxSpeed,
    bool UsesMissiles,
    int GraphicId = 0,
    string ShipClassKey = "other_ship",
    string ShipClassLabel = "其他 / 特种",
    bool IsCurated = true,
    int VariantCount = 1,
    SandboxRole Role = SandboxRole.Damage,
    SandboxTactic Tactic = SandboxTactic.Orbit,
    SandboxRepair Repair = SandboxRepair.None,
    double RepairAmount = 0,
    double RepairCycleMs = 0,
    double RepairRangeMeters = 0,
    double TackleRangeMeters = 0,
    bool EstimatedFit = false,
    double WebRangeMeters = 0
);

public sealed record SandboxUnitSnapshot(
    long Id,
    SandboxTeam Team,
    int TypeId,
    string Name,
    bool Alive,
    double ShieldPercent,
    double ArmorPercent,
    double StructurePercent,
    long? TargetId,
    double DamageDealt,
    int Kills,
    SandboxRole Role,
    double TotalRepaired,
    bool Tackled,
    double SpeedLimit,
    SandboxTactic Tactic,
    bool InWarp,
    bool LightingCyno,
    bool WarpDisrupted,
    double DamageTaken,
    double RepairReceived,
    double ControlSeconds,
    double ControlledSeconds,
    int? DestroyedAt,
    SpacePosition Position
);

public sealed record SandboxTeamSummary(
    SandboxTeam Team,
    int InitialCount,
    int AliveCount,
    int DestroyedCount,
    double TotalDamageDealt
);

public sealed record SandboxLogEntry(string ElapsedText, string Message);

public readonly record struct SandboxPerformance(
    int TotalTicks,
    int Samples,
    double LastMilliseconds,
    double AverageMilliseconds,
    double P95Milliseconds,
    double PeakMilliseconds,
    double AverageAllocatedBytes,
    int Volleys,
    int Repairs
);

public sealed record SandboxBattlefieldSnapshot(
    long MatchId,
    SandboxMatchPhase Phase,
    int SystemId,
    SpacePosition Center,
    SandboxTeam? Winner,
    string EndReason,
    int ElapsedSeconds,
    int MaxDurationSeconds,
    SandboxTeamSummary Red,
    SandboxTeamSummary Blue,
    IReadOnlyList<SandboxUnitSnapshot> Units,
    IReadOnlyList<SandboxLogEntry> Logs,
    IReadOnlyList<SandboxWaveSnapshot> Waves,
    SandboxOrder RedOrder,
    SandboxOrder BlueOrder,
    IReadOnlyList<SandboxLogEntry> Highlights,
    SandboxPerformance Performance = default
);

public interface ISandboxBattlefield
{
    IReadOnlyList<SandboxNpcCatalogEntry> CatalogEntries();
    SandboxSquadOptions SquadOptions();
    bool IsEligibleNullsec(int systemId, out string reason);
    SandboxBattlefieldSnapshot Snapshot();
    SandboxBattlefieldSnapshot Deploy(SandboxDeployRequest request, Func<int, string>? displayName = null);
    SandboxBattlefieldSnapshot Reinforce(SandboxWaveRequest request, Func<int, string>? displayName = null);
    SandboxBattlefieldSnapshot CancelWave(long matchId, long waveId);
    SandboxBattlefieldSnapshot Command(long matchId, SandboxTeam team, SandboxOrder order);
    SandboxBattlefieldSnapshot Start();
    SandboxBattlefieldSnapshot Pause();
    SandboxBattlefieldSnapshot Resume();
    SandboxBattlefieldSnapshot Rematch(Func<int, string>? displayName = null);
    SandboxBattlefieldSnapshot Clear();
    int Advance(long? nowOverride = null);
    IReadOnlyList<NpcContact> ReadContacts(int systemId, SpacePosition viewerPosition, long now);
    bool WasDestroyed(long npcId);
}

public static class SandboxBattlefieldRules
{
    public static string PriorityLabel(SandboxPriority priority) => priority switch
    {
        SandboxPriority.Logistics => "后勤优先",
        SandboxPriority.Tackle => "反跳优先",
        SandboxPriority.Nearest => "最近目标",
        SandboxPriority.Weakest => "残血优先",
        SandboxPriority.Cyno => "诱导舰优先",
        _ => "自主选敌",
    };

    public const long FirstSandboxNpcId = 8_900_000_000_000L;
    public const int ReconTypeId = 11963; // Build 3662168 Rapier, force recon cruiser.
    public const int PerformanceWindow = 60;
    public const int MaxUnitsPerTeam = 25;
    public const int MaxDurationSeconds = 3600;
    public const double MinSeparationMeters = 5_000;
    public const double MaxSeparationMeters = 150_000;
    public const double VisibilityRangeMeters = 500_000;
}
