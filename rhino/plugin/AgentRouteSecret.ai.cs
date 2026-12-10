using System.Security.Cryptography;

namespace Rhino.AI;

// RH-100462: the in-panel agents' MCP route is /agent/<secret>, so with the external route turned off
// (DISABLE_RHINO_MCP) other local processes can't find it and use it as an MCP server; only the panel's
// own agents are handed the URL. RhinoAIHost keeps one secret per document and passes it to each
// McpServer it starts for that document, so a restart (MCPStart, a port change) keeps the path an
// agent session already holds. Rhino-free so the unit tests can link it.
internal static class AgentRouteSecret
{
    public const string Prefix = "/agent/";

    // 128 random bits as lowercase hex; RandomNumberGenerator.Create works on net48 as well as net8.0.
    public static string NewSecret()
    {
        byte[] bytes = new byte[16];
        using (RandomNumberGenerator rng = RandomNumberGenerator.Create())
            rng.GetBytes(bytes);
        return BitConverter.ToString(bytes).Replace("-", string.Empty).ToLowerInvariant();
    }

    public static string PathFor(string secret) => Prefix + secret;

    public static string UrlFor(int port, string secret) => $"http://localhost:{port}{PathFor(secret)}";
}
