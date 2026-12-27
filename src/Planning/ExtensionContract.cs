

global using SolverFactory = System.Func<System.Action<(
    System.Func<string[]> Next, System.Func<string> Take,
    System.Action<int,string,string,long> Show, System.Action<string> Info,
    System.Func<bool> Enabled, System.Func<bool> Stale, System.Func<int> OpeningPercent,
    System.Action<string> Reject, System.Action<int,long,long,bool> Progress,
    System.Func<bool> Flexible, System.Func<long> Memory, System.Func<int> Cores,
    System.Action<int,string,string> Alternative, System.Action<long,long> Metrics
)>?>;
