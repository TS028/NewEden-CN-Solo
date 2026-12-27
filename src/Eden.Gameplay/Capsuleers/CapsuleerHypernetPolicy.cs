namespace Eden.Gameplay.Capsuleers;

public sealed record CapsuleerHypernetPolicy
{
    public static CapsuleerHypernetPolicy Default { get; } = new();

    public bool Enabled { get; init; } = true;
    public int TargetActiveOffers { get; init; } = 32;
    public int ListingIntervalSeconds { get; init; } = 45;
    public int PurchaseIntervalSeconds { get; init; } = 15;
    public int MaximumTicketsPerPurchase { get; init; } = 4;
    public int MaximumAcceptedMarkupPercent { get; init; } = 135;
    public bool IncludeRareShips { get; init; } = true;
    public bool IncludeCapitals { get; init; } = true;
    public bool IncludeDeadspaceModules { get; init; } = true;
    public bool IncludeOfficerModules { get; init; } = true;
    public bool IncludeLowsecAndNullsecStations { get; init; } = true;

    public void Validate()
    {
        Range(TargetActiveOffers, 0, 200, "AI HyperNet target active offers");
        Range(ListingIntervalSeconds, 5, 3600, "AI HyperNet listing interval in seconds");
        Range(PurchaseIntervalSeconds, 3, 3600, "AI HyperNet purchase interval in seconds");
        Range(MaximumTicketsPerPurchase, 1, 64, "AI HyperNet maximum tickets per purchase");
        Range(MaximumAcceptedMarkupPercent, 50, 500, "AI HyperNet maximum accepted markup percent");
    }

    private static void Range(int value, int minimum, int maximum, string name)
    {
        if (value < minimum || value > maximum)
        {
            throw new InvalidDataException($"{name} must be between {minimum} and {maximum}.");
        }
    }
}
