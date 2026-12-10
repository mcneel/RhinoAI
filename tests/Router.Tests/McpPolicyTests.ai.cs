using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Rhino.AI.Router;
using Rhino.AI.Router.Tools;

namespace Rhino.AI.Router.Tests;

// RH-100462: with DISABLE_RHINO_MCP set by the administrator, the router must fail at once with an error
// that names the switch, instead of launching Rhino with _MCPSpawn (which never opens a listener then) and
// waiting for the startup timeout, and must not hand back an adopted Rhino either. The policy read is
// replaced through McpPolicy.IsDisabled, so nothing here touches HKLM or launches Rhino.
[TestFixture]
[NonParallelizable]
public sealed class McpPolicyTests
{
    private string _homeDir = null!;
    private string? _previousHome;
    private SlotStore _store = null!;
    private RhinoManager _manager = null!;

    [SetUp]
    public void SetUp()
    {
        _homeDir = Path.Combine(Path.GetTempPath(), "rhmcp-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_homeDir);
        _previousHome = Environment.GetEnvironmentVariable(RouterPaths.HomeOverrideEnvVar);
        Environment.SetEnvironmentVariable(RouterPaths.HomeOverrideEnvVar, _homeDir);

        _store = new SlotStore(NullLogger<SlotStore>.Instance);
        RhinoControlClient control = new(new StubHttpClientFactory(), NullLogger<RhinoControlClient>.Instance);
        _manager = new RhinoManager(RouterConfig.FromArgs([]), control, _store, NullLogger<RhinoManager>.Instance);

        McpPolicy.IsDisabled = () => true;
    }

    [TearDown]
    public void TearDown()
    {
        McpPolicy.IsDisabled = McpPolicy.DefaultIsDisabled;
        _store.Dispose();
        Environment.SetEnvironmentVariable(RouterPaths.HomeOverrideEnvVar, _previousHome);
        try { Directory.Delete(_homeDir, recursive: true); } catch { /* best effort */ }
    }

    [Test]
    public void SpawnAsync_FailsAtOnce() =>
        Assert.Throws<McpDisabledByPolicyException>((Action)(() => _manager.SpawnAsync("9")));

    [Test]
    public void GetOrCreateDefault_DoesNotAdoptAnOpenRhino()
    {
        _store.AdoptIfNew("9", port: 11000, pid: Environment.ProcessId, routerPid: Environment.ProcessId);

        Assert.ThrowsAsync<McpDisabledByPolicyException>(
            (Func<Task>)(() => _manager.GetOrCreateDefaultAsync()));
    }

    [Test]
    public void Diagnosis_NamesTheSwitch()
    {
        RhinoCrashReportFinder finder = new(NullLogger<RhinoCrashReportFinder>.Instance);
        ErrorInfo error = SpawnSlotTool.Diagnose(new McpDisabledByPolicyException(), finder);

        Assert.That(error.Code, Is.EqualTo("mcp_disabled_by_administrator"));
        Assert.That(error.Message, Does.Contain("DISABLE_RHINO_MCP"));
        Assert.That(error.Message, Does.Contain("administrator"));
    }

    [Test, CancelAfter(10000)]
    public async Task SpawnSlotTool_ReturnsTheError(CancellationToken ct)
    {
        SpawnSlotTool tool = new(_manager, new RhinoCrashReportFinder(NullLogger<RhinoCrashReportFinder>.Instance));

        string json = await tool.SpawnAsync("9", ct);

        Assert.That(json, Does.Contain("mcp_disabled_by_administrator"));
        Assert.That(json, Does.Contain("DISABLE_RHINO_MCP"));
    }

    [Test, CancelAfter(10000)]
    public async Task SlotlessToolCall_ReturnsTheError(CancellationToken ct)
    {
        ProxyDispatcher dispatcher = new(
            _manager,
            new StubHttpClientFactory(),
            new RhinoCrashReportFinder(NullLogger<RhinoCrashReportFinder>.Instance),
            RouterConfig.FromArgs([]),
            NullLogger<ProxyDispatcher>.Instance);

        string json = await dispatcher.CallToolAsync(slotId: null, "get_document_info", new JsonObject(), ct);

        Assert.That(json, Does.Contain("mcp_disabled_by_administrator"));
        Assert.That(json, Does.Contain("DISABLE_RHINO_MCP"));
    }

    [Test]
    public void AllowedPolicy_DoesNotThrow()
    {
        McpPolicy.IsDisabled = () => false;
        Assert.DoesNotThrow((Action)McpPolicy.ThrowIfDisabled);
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        // Never invoked: every path under test fails on the policy before any HTTP.
        public HttpClient CreateClient(string name) => new();
    }
}
