using System.Diagnostics;

using Rhino.Runtime;

namespace Rhino.AI;

internal sealed class DebugLogTraceListener : TraceListener
{

    // TraceEvent sends its header through Write; the message line alone is what the debug log wants.
    public override void Write(string? message) { }

    public override void WriteLine(string? message)
    {
        if (string.IsNullOrEmpty(message)) return;
        HostUtils.LogDebugEvent($"[rhino-ai] {message}\n");
    }

}
