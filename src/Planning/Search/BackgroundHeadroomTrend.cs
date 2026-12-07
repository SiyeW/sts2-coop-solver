using System;

namespace CoopSolver;

internal struct BackgroundHeadroomTrend
{
    private long index,stamp;
    private double previous,slope,recentFloor;
    private int steadyIntervals;
    private bool hasReading;
    internal double Forecast { get; private set; }
    internal int Samples { get; private set; }

    internal void Reset(long lastCompleted)
    {
        this=default;
        index=lastCompleted;
    }

    internal bool Observe(long completed,long now,double availableShare)
    {
        if(completed<=index)return false;
        index=completed;
        double nextSlope=hasReading && now>stamp ? (availableShare-previous)/(now-stamp) : 0;
        // Compare completion points rather than a window's highest and lowest
        // readings. Two declining intervals are required, and extrapolate
        // the shallower decline over the latest observed interval.
        Forecast=slope<0 && nextSlope<0 ? Math.Max(0,availableShare+Math.Max(slope,nextSlope)*(now-stamp)) : availableShare;
        if(hasReading)
        {
            steadyIntervals=nextSlope>=0?steadyIntervals+1:0;
            recentFloor=Math.Min(previous,availableShare);
        }
        Samples++;
        previous=availableShare;
        slope=nextSlope;
        stamp=now;
        hasReading=true;
        return true;
    }

    internal bool CanIncrease(double headroom,int samplesAtTrial) =>
        Samples>samplesAtTrial && steadyIntervals>=2 && headroom>=recentFloor;

    internal bool IsFalling => hasReading && Forecast<previous;
    internal double SupportedFraction => IsFalling && previous>0 ? Forecast/previous : 1;
}
