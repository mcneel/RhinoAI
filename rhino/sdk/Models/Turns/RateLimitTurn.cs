using System;
using System.Text.Json.Serialization;

namespace Rhino.AI;

[Experimental("AI0001")]
public sealed record RateLimitTurn : Turn
{

    public TimeSpan? Window { get; }

    public string? Scope { get; }

    public int? UsedPercent { get; }

    public bool LimitReached { get; }

    public DateTimeOffset? ResetsAt { get; }

    [JsonConstructor]
    private RateLimitTurn(TimeSpan? window, string? scope, int? usedPercent, bool limitReached, DateTimeOffset? resetsAt, DateTime timeStamp)
        : this(window, scope, usedPercent, limitReached, resetsAt, (DateTime?)timeStamp)
    {
    }

    internal RateLimitTurn(TimeSpan? window, string? scope, int? usedPercent, bool limitReached, DateTimeOffset? resetsAt, DateTime? timestamp = null)
        : base("ratelimit")
    {
        Role = RoleType.System;
        Window = window;
        Scope = scope;
        UsedPercent = usedPercent;
        LimitReached = limitReached;
        ResetsAt = resetsAt;
        TimeStamp = timestamp ?? DateTime.UtcNow;
    }

    public override ITurn Copy() => this;

}
