namespace Rhino.AI;

internal readonly record struct UsageWindow(Guid Agent, TimeSpan? Length, string? Scope);

// Every document's conversation with an agent draws on the same plan, so a step is announced once per agent, not once per conversation.
internal sealed class UsageSteps(Func<DateTimeOffset> now)
{
    private const int Full = 100;

    private static int[] Steps { get; } = [25, 50, 75, 95];

    private Func<DateTimeOffset> Now { get; } = now;

    private object Gate { get; } = new();

    private Dictionary<UsageWindow, Announcement> Announced { get; } = [];

    public int? Cross(UsageWindow window, int usedPercent, DateTimeOffset? resetsAt)
    {
        lock (Gate)
        {
            int? last = LastStep(window, usedPercent);
            if (HighestStep(usedPercent) is not int step || step <= last) return null;

            Announced[window] = new Announcement(step, resetsAt);
            return step;
        }
    }

    public bool Reach(UsageWindow window, DateTimeOffset? resetsAt)
    {
        lock (Gate)
        {
            if (LastStep(window, Full) >= Full) return false;

            Announced[window] = new Announcement(Full, resetsAt);
            return true;
        }
    }

    private int? LastStep(UsageWindow window, int usedPercent)
    {
        if (!Announced.TryGetValue(window, out Announcement last)) return null;

        bool hasReset = last.ResetsAt is DateTimeOffset resetsAt ? Now() >= resetsAt : usedPercent < last.Step;
        if (!hasReset) return last.Step;

        Announced.Remove(window);
        return null;
    }

    private static int? HighestStep(int usedPercent)
    {
        int? highest = null;
        foreach (int step in Steps)
        {
            if (step <= usedPercent) highest = step;
        }

        return highest;
    }

    private readonly record struct Announcement(int Step, DateTimeOffset? ResetsAt);
}
