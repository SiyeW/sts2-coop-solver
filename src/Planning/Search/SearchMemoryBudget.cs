namespace CoopSolver;

// The opening, live and choice searches share the configured tree ceiling.
// A zero setting leaves the tree uncapped.
internal sealed class SearchMemoryBudget
{
    internal readonly SearchTreeMemory Trees=new();
    internal static long ConfiguredLimit=>SearchCapacity.MemoryLimitMb is >0 and var mb?mb*1_000_000L:long.MaxValue;
    internal bool ReclamationBlocked=>Trees.ReclamationBlocked(ConfiguredLimit);

    internal bool Waiting(bool active=false)
    {
        long limit=ConfiguredLimit;
        long retained=Trees.Read(!Trees.AtLimit);
        bool waiting=retained>=limit;
        Trees.AtLimit=waiting;
        if(waiting && active)Trees.RequestReclamation(limit);
        return waiting;
    }
}
