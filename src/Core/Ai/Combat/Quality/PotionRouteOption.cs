using Sts2Solver.Simulation.Combat;

namespace Sts2Solver.Ai.Combat;

internal sealed record PotionRouteOption(PlayerAction[] Actions, int RootIndex, PotionRouteQuality Quality);

internal readonly record struct PotionRouteQuality(int HpLost, int PriorityGrowthCount, int PotionCount)
{
    internal bool IsBetterThan(PotionRouteQuality other)
    {
        int growth = PriorityGrowthCount.CompareTo(other.PriorityGrowthCount);
        if (growth != 0)
            return growth > 0;
        int hp = HpLost.CompareTo(other.HpLost);
        return hp != 0 ? hp < 0 : PotionCount < other.PotionCount;
    }
}
