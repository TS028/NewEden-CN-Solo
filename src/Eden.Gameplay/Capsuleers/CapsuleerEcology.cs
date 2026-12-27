using System.Collections.Immutable;

namespace Eden.Gameplay.Capsuleers;

public enum CapsuleerDuty
{
    Unknown,
    Mining,
    Hauling,
    Freight,
    Exploration,
    Ratting,
    Scouting,
    Rally,
    Roaming,
    Escort,
    Militia,
    Defense,
    Industry,
    Supply,
    Replacement,
    Sovereignty,
    Response,
    MiningFreight,
}

public enum CapsuleerRunState
{
    Standby,
    Starting,
    Waiting,
    Due,
    Blocked,
    Failed,
}

[Flags]
public enum CapsuleerEventKind
{
    None = 0,
    Departure = 1,
    Arrival = 2,
    Gate = 4,
    Mining = 8,
    Delivery = 16,
    ScoutReport = 32,
    Rally = 64,
    Combat = 128,
    Escort = 256,
    Failure = 512,
    Loaded = 1024,
    Distress = 2048,
    Responding = 4096,
}

public readonly record struct CapsuleerActivityRow(
    long PilotId,
    int SystemId,
    CapsuleerCareer Career,
    CapsuleerDuty Duty,
    CapsuleerRunState State,
    CapsuleerAction? NextAction,
    long? DueTicks,
    long? LastActionTicks,
    bool ObservedSystem,
    string? Reason,
    long? Shipment,
    bool EmptyFreight = false
);

public readonly record struct CapsuleerActivityEvent(
    long ElapsedTicks,
    long PilotId,
    int FromSystem,
    int SystemId,
    CapsuleerDuty Duty,
    CapsuleerEventKind Kind,
    long? Shipment,
    int OreTypeId = 0,
    long MinedQuantity = 0,
    CapsuleerCargoSummary? MiningCargo = null
);

public sealed record CapsuleerCargoSummary(long Miner, long Recipient, int Origin, int Destination, int TypeId, int Quantity);

public sealed record CapsuleerSlowAction(
    long PilotId, int SystemId, CapsuleerAction Action, double Milliseconds, int SqlCommands,
    double SqlMilliseconds, double GcMilliseconds, bool CheckpointOverlap
);

public sealed record CapsuleerSlowHold(long PilotId, int SystemId, CapsuleerAction Action, double Milliseconds);

public sealed record CapsuleerEcology(
    DateTimeOffset SampledAt,
    long ElapsedTicks,
    bool Active,
    ImmutableArray<CapsuleerActivityRow> Pilots,
    ImmutableArray<CapsuleerActivityEvent> Events,
    ImmutableArray<CapsuleerSlowAction> SlowActions,
    CapsuleerSlowHold? LastSlowHold
)
{
    public int RadiusJumps { get; init; } = 1;
    public int NearbySystems { get; init; }
    public int DormantPilots { get; init; }
    public int PendingStarts { get; init; }

    public const int EventLimit = 256;
    public const int SampleSeconds = 3;
    public static CapsuleerEcology Empty { get; } = new(default, 0, false, [], [], [], null);
}
