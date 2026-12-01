namespace Rhino.AI;

internal abstract record UsageReading
{
    private UsageReading() { }

    public sealed record Read(IReadOnlyList<RateLimitTurn> Limits) : UsageReading;
    public sealed record CliNotFound : UsageReading;
    public sealed record NoPlan : UsageReading;
}
