using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

using Rhino.FileIO;

namespace Rhino.AI;

internal static class RhinoAIHost
{

    private static Dictionary<uint, McpServer> Servers { get; } = new();

    // RH-100462: one agent-route secret per document, kept until the document closes. Every server
    // started for the document gets the same one, so a restart (MCPStart, a port change) doesn't break
    // the URL an agent session already holds.
    private static Dictionary<uint, string> AgentSecrets { get; } = new();

    private static string AgentSecretFor(RhinoDoc doc)
    {
        if (!AgentSecrets.TryGetValue(doc.RuntimeSerialNumber, out string? secret))
            AgentSecrets[doc.RuntimeSerialNumber] = secret = AgentRouteSecret.NewSecret();
        return secret;
    }

    // UI-thread-only!
    private static bool _heartbeatHooked;
    private static long _lastAnnounceTick;

    private static readonly Stopwatch _clock = Stopwatch.StartNew();

    // Re-advertise live listeners on this interval. Lets a spuriously-reaped slot
    // re-adopt on its own instead of staying gone until the user re-runs MCPStart.
    // Re-dropping a already-adopted listener is a no-op.
    private static TimeSpan HeartbeatInterval { get; } = TimeSpan.FromSeconds(15);
    private static long HeartbeatIntervalMs { get; } = (long)HeartbeatInterval.TotalMilliseconds;

    // Re-bound by the replacing document, so a swap doesn't strand clients on a fixed port.
    private static int? PortFreedByLastClose { get; set; }

    // Once any server has run this session, MCP is wanted even with auto-load off, so new documents get one too.
    private static bool HasStartedThisSession { get; set; }

    private static bool McpRequested => HasStartedThisSession || AIAutoLoad.ShouldAutoLoad();

    private static void OpenServer(object? sender, DocumentOpenEventArgs e)
    {
        if (e.Merge)
            return;

        if (e.Reference)
            return;

        OpenNewServer(sender, e);
    }

    private static void OpenNewServer(object? sender, DocumentEventArgs e)
    {
        if (e.Document is null)
            return;

        if (HasStarted(e.Document))
            return;

        if (!McpRequested)
            return;

        int? wanted = PortFreedByLastClose;
        if (!TryGetReplacementPort(out int port))
        {
            RhinoApp.WriteLine("[RhinoAI] No free port available; the MCP server did not restart.");
            return;
        }

        if (!Start(e.Document, port))
        {
            RhinoApp.WriteLine($"[RhinoAI] The MCP server failed to restart on port {port}.");
            return;
        }

        if (wanted is int previous && previous != port)
            RhinoApp.WriteLine($"[RhinoAI] Port {previous} was unavailable; MCP server moved to http://localhost:{port}/");
    }

    private static bool TryGetReplacementPort(out int port)
    {
        int? recycled = PortFreedByLastClose;
        PortFreedByLastClose = null;

        if (recycled is int candidate && TryBindCandidate(candidate, out port))
            return true;

        return TryGetNextPort(out port);
    }

    // A doc that owned a listener is closing (File>New/Open, or a plain close). 
    // Stop the server, otherwise the listener is orphaned.
    private static void CloseServer(object? sender, DocumentEventArgs e)
    {
        AgentSecrets.Remove(e.DocumentSerialNumber); // RH-100462: the document's agents go with it
        if (!Servers.Remove(e.DocumentSerialNumber, out McpServer? server))
            return;

        if (server is not null)
        {
            PortFreedByLastClose = server.Port;
            if (server.ServesExternal) // RH-100462: the router was never told about an agent-only listener
                WriteDeparture(server.Port);
            server.Stop();
        }

        StopHeartbeatIfIdle();
    }

    public static bool HasStarted(RhinoDoc doc) =>
        Servers.TryGetValue(doc.RuntimeSerialNumber, out McpServer? server)
            && (server?.HasStarted ?? false);

    public static bool TryGetPortFor(RhinoDoc doc, out int port)
    {
        port = -1;
        if (!Servers.TryGetValue(doc.RuntimeSerialNumber, out McpServer? server))
            return false;
        if (!server.HasStarted)
            return false;
        port = server.Port;
        return true;
    }

    // RH-100462: the in-panel agents' endpoint for this doc's listener. Its path carries the document's
    // secret, so callers must ask for it rather than build it from the port.
    public static bool TryGetAgentUrlFor(RhinoDoc doc, out string url)
    {
        url = string.Empty;
        if (!Servers.TryGetValue(doc.RuntimeSerialNumber, out McpServer? server))
            return false;
        if (server.AgentUrl is not string agentUrl)
            return false;
        url = agentUrl;
        return true;
    }

    private const int DefaultPort = 10500;

    // Worked-or-not: true with a bound-then-released free port in `port`, false if the
    // OS could give us nothing. We bind the candidate to port 0 so the OS assigns any
    // free ephemeral port rather than failing when our preferred Max+1 happens to be
    // occupied.
    public static bool TryGetNextPort(out int port)
    {
        int candidate = DefaultPort;
        if (Servers.Count > 0)
        {
            candidate = Servers.Max(s => s.Value.Port) + 1;
        }

        if (TryBindCandidate(candidate, out port))
            return true;

        return TryBindCandidate(0, out port);
    }

    private static bool TryBindCandidate(int candidate, out int port)
    {
        port = default;
        try
        {
            System.Net.Sockets.TcpListener listener = new(System.Net.IPAddress.Loopback, candidate);
            listener.Start();
            port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine(ex.Message);
            return false;
        }
    }

    public static bool Start(RhinoDoc doc, int port)
    {
        if (TryGetPortFor(doc, out int existingPort))
            return existingPort == port;

        // RH-100462: the administrator switches decide which routes exist. Every start goes through here
        // (MCPStart, MCPSpawn, auto-load, the panel, the router control tool, headless autostart), so with
        // MCP turned off nothing outside Rhino can reach it, and with the AI tools off there's no agent route.
        bool external = AIPolicy.IsMcpAllowed;
        bool agent = AIPolicy.AreAIToolsAllowed;
        if (!external && !agent)
            return false;

        McpServer server = new(AgentSecretFor(doc));
        Servers[doc.RuntimeSerialNumber] = server;

        bool ok = server.Start(doc, port, external, agent);
        if (ok)
        {
            HasStartedThisSession = true;
            if (external)
            {
                WriteAnnouncement(port);
                EnsureHeartbeat();
            }
            return true;
        }

        // A failed start must not leave a dead entry (Port set, HasStarted false) behind.
        Servers.Remove(doc.RuntimeSerialNumber);
        return false;
    }

    public static void Stop(RhinoDoc doc)
    {
        if (!Servers.Remove(doc.RuntimeSerialNumber, out McpServer? server))
            return;
        if (server is not null)
        {
            if (server.ServesExternal) // RH-100462
                WriteDeparture(server.Port);
            server.Stop();
        }
        StopHeartbeatIfIdle();
    }

    public static bool RestartOnPort(RhinoDoc doc, int port)
    {
        if (port < 1 || port > 65535)
            return false;
        Stop(doc);
        return Start(doc, port);
    }

    // Shared dispatch for both the interactive `MCPStart` command and the
    // hidden `MCPSpawn` autostart path. Writes user-facing status lines.
    public static bool StartOrRestart(RhinoDoc doc, int port, bool quiet = false)
    {
        if (HasStarted(doc))
        {
            if (!RestartOnPort(doc, port))
            {
                if (!quiet)
                {
                    RhinoApp.WriteLine($"[RhinoAI] Failed to bind port {port}.");
                }
                return false;
            }
            if (!quiet)
            {
                RhinoApp.WriteLine($"[RhinoAI] Restarted on http://localhost:{port}/");
            }
            return true;
        }

        if (Start(doc, port))
            return true;

        if (!quiet)
        {
            RhinoApp.WriteLine($"[RhinoAI] MCP server failed to start. Try a different port.");
        }
        return false;
    }


    private static void EnsureHeartbeat()
    {
        if (_heartbeatHooked)
            return;
        _lastAnnounceTick = _clock.ElapsedMilliseconds;
        RhinoApp.Idle += Heartbeat;
        _heartbeatHooked = true;
    }

    private static void StopHeartbeatIfIdle()
    {
        if (Servers.Count > 0 || !_heartbeatHooked)
            return;
        RhinoApp.Idle -= Heartbeat;
        _heartbeatHooked = false;
    }

    // Rides Rhino's idle event rather than a ThreadPool timer: announcing only
    // needs the UI thread to read `Servers`, and a timer had to get there via
    // InvokeOnUiThread, which on macOS blocks the pool thread until the main
    // loop drains (performSelectorOnMainThread:waitUntilDone:YES). Ticks piled
    // up faster than they cleared and starved the pool Kestrel runs on.
    //
    // Idle fires very often, so self-throttle to HeartbeatInterval. The port
    // snapshot keeps a re-entrant WriteLine from invalidating the enumerator.
    private static void Heartbeat(object? sender, EventArgs e)
    {
        long now = _clock.ElapsedMilliseconds;
        if (now - _lastAnnounceTick < HeartbeatIntervalMs)
            return;
        _lastAnnounceTick = now;

        // RH-100462: only listeners with the external route; an agent-only listener is never announced.
        foreach (int port in Servers.Values.Where(s => s.ServesExternal).Select(s => s.Port).ToArray())
            WriteAnnouncement(port);
    }

    // Drop a one-shot announcement into <temp>/rhino-mcp-listeners/ so a router
    // running on this machine can discover and adopt this listener without us
    // having to know whether one is up. The router consumes (probes + deletes)
    // the file on its next scan; if no router ever sees it, temp sweep collects
    // it eventually. See router's RhinoManager.ScanAnnouncements.
    private static void WriteAnnouncement(int port)
    {
        try
        {
            var dir = ListenerDropDir();
            Directory.CreateDirectory(dir);
            var pid = Process.GetCurrentProcess().Id;
            var version = RhinoVersion.Token;
            var path = Path.Combine(dir, $"{pid}-{port}.json");
            var tmp = path + ".tmp";
            var json = JsonSerializer.Serialize(new { v = 1, pid, port, version });
            File.WriteAllText(tmp, json);
            if (File.Exists(path))
                File.Delete(path);
            File.Move(tmp, path);
        }
        catch (Exception ex)
        {
            RhinoApp.WriteLine($"[RhinoAI] Failed to write listener announcement: {ex.Message}");
        }
    }

    // Inverse of the announcement: when a listener goes down cleanly (doc closed,
    // MCPStart restart) drop a one-shot tombstone so a running router prunes the
    // slot promptly and reports a user close as such, not a crash. Best-effort:
    // if no router ever reads it, the router's own port probe reaps the slot.
    // Filename MUST match the router's RhinoManager departure handling.
    private static void WriteDeparture(int port)
    {
        try
        {
            string dir = ListenerDropDir();
            Directory.CreateDirectory(dir);
            int pid = Process.GetCurrentProcess().Id;
            string version = RhinoVersion.Token;
            string path = Path.Combine(dir, $"{pid}-{port}.gone");
            string tmp = path + ".tmp";
            string json = JsonSerializer.Serialize(new { v = 1, pid, port, version });
            File.WriteAllText(tmp, json);
            if (File.Exists(path))
                File.Delete(path);
            File.Move(tmp, path);
        }
        catch (Exception ex)
        {
            RhinoApp.WriteLine($"[RhinoAI] Failed to write listener departure: {ex.Message}");
        }
    }

    // Shared with the router via the linked RouterPaths source file, so the
    // drop-dir contract has one owner and can't drift between the two assemblies.
    private static string ListenerDropDir() => Rhino.AI.Router.RouterPaths.ListenersDir;

    // Stop the listener bound to the given port and close its associated doc
    // without keeping any save artefacts. Used by the router's control channel
    // on Mac to tear down a single slot without affecting other slots sharing
    // the same Rhino process. The router only calls this for slots it spawned
    // (adopted slots are refused upstream), so discarding the doc is safe.
    //
    // Mac's `_-Close` command matches docs by their on-disk path (see
    // src4/rhino4/commands/cmdFileIO.cpp) and is the only way to programmatically
    // close a non-headless doc — RhinoDoc.Dispose is a no-op for them. We give
    // the doc a temp path via WriteFile so the command can find it, then delete
    // that file once Cocoa's deferred close has run.
    public static bool StopByPort(int port)
    {
        KeyValuePair<uint, McpServer> entry = Servers.FirstOrDefault(kv => kv.Value.Port == port);
        if (entry.Value is null)
            return false;

        Servers.Remove(entry.Key);
        AgentSecrets.Remove(entry.Key); // RH-100462: the slot's doc is discarded below
        var docSerial = entry.Key;
        entry.Value.Stop();
        StopHeartbeatIfIdle();

        var doc = RhinoDoc.FromRuntimeSerialNumber(docSerial);
        if (doc is null)
            return true;

        // Headless docs (RhinoDoc.CreateHeadless) are ours to dispose; the scripted close below is for UI docs.
        if (doc.IsHeadless)
        {
            doc.Dispose();
            return true;
        }

        var tempPath = Path.Combine(
            Path.GetTempPath(),
            $"rh-mcp-slot-close-{docSerial}-{Guid.NewGuid():N}.3dm");
        try
        {
            doc.Modified = false;
            doc.WriteFile(tempPath, new FileWriteOptions
            {
                SuppressDialogBoxes = true,
                WriteUserData = true,
                UpdateDocumentPath = true,
            });
            RhinoApp.RunScript(docSerial, $"_-Close \"{tempPath}\"", false);
        }
        catch (Exception ex)
        {
            RhinoApp.WriteLine($"[RhinoAI] Slot doc close failed for port {port}: {ex.Message}");
            return true;
        }

        // Mac defers the doc close via Cocoa performSelector:afterDelay:0.1.
        // Wait past that, then delete the temp file. Fire-and-forget — we
        // don't want to block the router's HTTP response.
        _ = Task.Run(async () =>
        {
            await Task.Delay(1000).ConfigureAwait(false);
            try
            { File.Delete(tempPath); }
            catch { /* OS temp sweep will get it */ }
        });

        return true;
    }

    internal static void RegisterDocumentWatcher()
    {
        RhinoDoc.CloseDocument += CloseServer;
        RhinoDoc.NewDocument += OpenNewServer;
        RhinoDoc.EndOpenDocument += OpenServer;
    }

}
