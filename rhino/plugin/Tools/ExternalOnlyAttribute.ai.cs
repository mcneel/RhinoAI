namespace Rhino.AI;

// Hidden from the panel agent's `/agent` endpoint: the router's control tools only cost an agent schema tokens, or quit Rhino.
[AttributeUsage(AttributeTargets.Method)]
internal sealed class ExternalOnlyAttribute : Attribute { }
