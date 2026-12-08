using System;
using System.Diagnostics;

namespace Rhino.AI;

/// <summary>Failures the sdk catches so the user never sees them; a host attaches a listener to <see cref="Source"/> to keep them.</summary>
internal static class SdkTrace
{

    public static TraceSource Source { get; } = new("Rhino.AI", SourceLevels.All);

    public static void Caught(string attempt, Exception ex)
    {
        try
        {
            Source.TraceEvent(TraceEventType.Warning, 0, "{0} failed: {1}", attempt, ex);
        }
        catch (Exception) { }
    }

}
