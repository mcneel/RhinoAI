using System;
using System.Threading;

namespace Rhino.AI;

/// <summary>Reports, at most once per turn, that nothing has been heard for a while.</summary>
internal sealed class SilenceWatch(TimeSpan limit, Action onSilent)
{

    private object Gate { get; } = new();

    private Timer? Countdown { get; set; }

    public void Begin()
    {
        lock (Gate)
        {
            Countdown?.Dispose();
            Countdown = new Timer(_ => Report(), null, limit, Timeout.InfiniteTimeSpan);
        }
    }

    public void Restart() => Change(limit);

    public void Pause() => Change(Timeout.InfiniteTimeSpan);

    public void End()
    {
        lock (Gate)
        {
            Countdown?.Dispose();
            Countdown = null;
        }
    }

    private void Change(TimeSpan due)
    {
        lock (Gate)
            Countdown?.Change(due, Timeout.InfiniteTimeSpan);
    }

    private void Report()
    {
        lock (Gate)
        {
            if (Countdown is null) return;
            Countdown.Dispose();
            Countdown = null;
        }

        onSilent();
    }

}
