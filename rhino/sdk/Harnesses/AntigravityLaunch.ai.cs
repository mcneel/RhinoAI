using System.Text.Json.Nodes;
using System.Collections.Generic;

namespace Rhino.AI;

internal sealed record AntigravityLaunch(JsonObject SessionParams, IReadOnlyDictionary<string, string> Options, IReadOnlyDictionary<string, Mcp> Servers);
