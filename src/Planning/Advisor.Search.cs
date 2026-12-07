using System;
using System.Diagnostics;

namespace CoopSolver;

internal sealed partial class Advisor
{
    private readonly Stopwatch activeTime=new();
    private bool running;
    private long revision;
    private uint initialActionId;
    private void ClearTree()
    {
        pendingReadyWork=0;
        ClearPreparedRound();ClearNextTurnSearch();
        ClearWorkerError();CancelPausedRoute();CancelRetainedLiveRoute();
        engine?.Release();engine=null;boundRoot=null;shownLine=lastPublication=pendingSuffix=null;
        presentedSearch=null;
        transitionPlan=null;routeDiverged=pendingCheckVisible=pendingInputMatched=false;orderedMove=null;
        ClearRecommendations();
        running=false;
        root=null;board=null;
        participants=Array.Empty<MegaCrit.Sts2.Core.Entities.Players.Player>();
        activeTime.Reset();
    }
    private void UpdateTree(bool playing,bool start)
    {
        if(root!=null && (!Follow || playing))UpdateInteractive(start);
    }
}
