namespace Eden.Gameplay.Capsuleers;

public static class CapsuleerSupplyDemand
{
    // One batch can yield several different minerals. The largest uncovered share sets the number of batches.
    public static int OreUnits(
        int portionSize,
        double efficiency,
        long heldOre,
        IEnumerable<(long Required, long OnHand, long YieldPerPortion)> materials
    )
    {
        if (portionSize <= 0 || !double.IsFinite(efficiency) || efficiency is <= 0 or > 1 || heldOre < 0)
        {
            return 0;
        }

        long batches = 0;
        foreach (var (required, onHand, yield) in materials)
        {
            if (required <= onHand || onHand < 0 || yield <= 0)
            {
                continue;
            }
            double needed = Math.Ceiling((required - onHand) / (yield * efficiency));
            batches = Math.Max(batches, (long)Math.Min(int.MaxValue, needed));
        }
        return (int)Math.Clamp(batches * portionSize - heldOre, 0, int.MaxValue);
    }
}
