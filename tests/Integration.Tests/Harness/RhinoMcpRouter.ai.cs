using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Rhino.AI.Integration.Tests.Harness;

// Spawns the rhino-mcp-router binary as a child process and connects an MCP
// stdio client to it. Each instance gets its own TMPDIR so the router's
// state.db / listener-announcement dir are isolated from the user's regularly
// running router. Disposal kills the child process via the transport's
// shutdown path.
public sealed class RhinoMcpRouter : IAsyncDisposable
{
    private readonly string _isolatedTempDir;

    public McpClient Client { get; }

    public HashSet<string> OpenedSlots { get; } = new();

    // Mirrors RouterPaths.ListenersDir (plugin) and HomePaths::listeners (router) under RHINO_MCP_HOME. Tests can drop
    // *.json announcement files here to simulate a user-started Rhino.
    public string ListenersDir => Path.Combine(_isolatedTempDir, "ai", "listeners");

    private RhinoMcpRouter(string isolatedTempDir, McpClient client)
    {
        _isolatedTempDir = isolatedTempDir;
        Client = client;
    }

    public static async Task<RhinoMcpRouter> LaunchIsolatedAsync(CancellationToken ct = default)
    {
        string isolatedTempDir = RhinoRouterPaths.CreateIsolatedTempDir();
        StdioClientTransportOptions options = new()
        {
            Name = "rhino-mcp-router (test)",
            Command = RhinoRouterPaths.ResolveBinary(),
            EnvironmentVariables = RhinoRouterPaths.IsolatedEnv(isolatedTempDir),
            ShutdownTimeout = TimeSpan.FromMilliseconds(250),
        };
        StdioClientTransport transport = new(options);

        try
        {
            McpClient client = await McpClient.CreateAsync(transport, cancellationToken: ct);
            return new RhinoMcpRouter(isolatedTempDir, client);
        }
        catch
        {
            RhinoRouterPaths.TryDeleteDirectory(isolatedTempDir);
            throw;
        }
    }

    public async Task<string> CallToolTextAsync(
        string toolName,
        Dictionary<string, object?>? arguments = null,
        CancellationToken ct = default)
    {
        CallToolResult result = await Client.CallToolAsync(toolName, arguments, cancellationToken: ct);
        return string.Concat(result.Content.OfType<TextContentBlock>().Select(t => t.Text));
    }

    // The router puts its envelope in content[0] and appends the plugin's other blocks unchanged after it.
    public async Task<ReturnResult> CallToolAsync(
        string toolName,
        Dictionary<string, object?>? arguments = null,
        CancellationToken ct = default)
    {
        CallToolResult result = await Client.CallToolAsync(toolName, arguments, cancellationToken: ct);
        if (result.Content.FirstOrDefault() is not TextContentBlock envelope)
        {
            throw new InvalidOperationException($"Tool '{toolName}' returned no envelope text block.");
        }
        return JsonSerializer.Deserialize<ReturnResult>(envelope.Text)
            ?? throw new InvalidOperationException(
                $"Tool '{toolName}' returned a null ReturnResult envelope: {envelope.Text}");
    }

    public async ValueTask DisposeAsync()
    {
        // Close every slot the router is tracking before tearing down the
        // transport. On macOS the app is single-instance: leaving a Rhino
        // alive between tests means the next `open -a` just foregrounds it,
        // the new port never binds, and the spawn waits the full
        // startup timeout before failing. Cooperative close keeps tests
        // independent and fast.
        try
        {
            string listJson = await CallToolTextAsync("list_slots");
            using JsonDocument doc = JsonDocument.Parse(listJson);
            if (doc.RootElement.TryGetProperty("payload", out JsonElement payload)
                && payload.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement slot in payload.EnumerateArray())
                {
                    if (slot.TryGetProperty("slotId", out JsonElement slotIdEl)
                        && slotIdEl.GetString() is string slotId)
                    {
                        _ = await CallToolTextAsync("close_slot", new() { { "slot", slotId } });
                    }
                }
            }
        }
        catch { /* best effort */ }

        try
        {
            await Client.DisposeAsync();
        }
        catch { /* best effort */ }
        RhinoRouterPaths.TryDeleteDirectory(_isolatedTempDir);
    }
}

