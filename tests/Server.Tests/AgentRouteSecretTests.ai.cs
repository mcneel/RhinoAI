using System.Text.RegularExpressions;

using NUnit.Framework;

namespace Rhino.AI.Server.Tests;

// RH-100462: the in-panel agents' MCP route is /agent/<secret>. McpServer itself needs a RhinoDoc, so its
// routing (404 for /agent and /agent/<wrong>, AgentUrl null without the agent route, Start(false, false))
// can't be exercised here; these cover the secret and the URL shape it produces.
[TestFixture]
public class AgentRouteSecretTests
{
    [Test]
    public void NewSecret_Is128BitsOfLowercaseHex() =>
        Assert.That(AgentRouteSecret.NewSecret(), Does.Match("^[0-9a-f]{32}$"));

    [Test]
    public void NewSecret_IsUniquePerCall()
    {
        HashSet<string> secrets = [];
        for (int i = 0; i < 1000; i++)
            Assert.That(secrets.Add(AgentRouteSecret.NewSecret()), Is.True);
    }

    [Test]
    public void PathAndUrl_CarryTheSecret()
    {
        string secret = AgentRouteSecret.NewSecret();
        Assert.That(AgentRouteSecret.PathFor(secret), Is.EqualTo("/agent/" + secret));
        Assert.That(AgentRouteSecret.UrlFor(10500, secret), Is.EqualTo($"http://localhost:10500/agent/{secret}"));
    }

    [Test]
    public void Path_IsNotTheBareAgentRoute()
    {
        string path = AgentRouteSecret.PathFor(AgentRouteSecret.NewSecret());
        Assert.That(path, Is.Not.EqualTo("/agent"));
        Assert.That(Regex.IsMatch(path, "^/agent/[0-9a-f]{32}$"), Is.True);
    }
}
