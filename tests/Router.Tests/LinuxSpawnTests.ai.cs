using System.Diagnostics;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Rhino.AI.Router;

namespace Rhino.AI.Router.Tests;

// The Linux slot lifecycle (spawn, close, CloseAll) against a stand-in for
// rhino-mcp-host. The stand-in follows the host's contract: bind
// RHINO_MCP_AUTOSTART_PORT, print READY, exit 0 on SIGTERM or stdin EOF, or
// print a diagnosis to stderr and exit 1. No RhinoCore or licence is needed.
[TestFixture]
[NonParallelizable] // RHINO_MCP_HOME is process-wide
public sealed class LinuxSpawnTests
{
    private const string ListeningHost = """
        #!/usr/bin/env python3
        import os, signal, socket, sys, threading
        port = int(os.environ["RHINO_MCP_AUTOSTART_PORT"])
        s = socket.socket()
        # Like a .NET listener: the router's probes leave TIME_WAIT on this port.
        s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        s.bind(("127.0.0.1", port))
        s.listen()
        print(f"rhino-mcp-host: READY port {port} pid {os.getpid()}", flush=True)
        signal.signal(signal.SIGTERM, lambda *_: os._exit(0))
        threading.Thread(target=lambda: (sys.stdin.read(), os._exit(0)), daemon=True).start()
        while True:
            c, _ = s.accept()
            c.close()
        """;

    private const string UnlicensedHost = """
        #!/usr/bin/env python3
        import sys
        print("rhino-mcp-host: RhinoAI did not load and Rhino is not licensed; set RHINO_TOKEN", file=sys.stderr)
        sys.exit(1)
        """;

    private string _homeDir = null!;
    private string? _previousHome;
    private SlotStore _store = null!;

    [SetUp]
    public void SetUp()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Ignore("Linux-only spawn path.");
        if (!File.Exists("/usr/bin/python3"))
            Assert.Ignore("The stand-in host needs python3.");

        _homeDir = Path.Combine(Path.GetTempPath(), "rhmcp-linux-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_homeDir);
        _previousHome = Environment.GetEnvironmentVariable(RouterPaths.HomeOverrideEnvVar);
        Environment.SetEnvironmentVariable(RouterPaths.HomeOverrideEnvVar, _homeDir);
        _store = new SlotStore(NullLogger<SlotStore>.Instance);
    }

    [TearDown]
    public void TearDown()
    {
        if (_homeDir is null) return;
        _store.Dispose();
        Environment.SetEnvironmentVariable(RouterPaths.HomeOverrideEnvVar, _previousHome);
        try { Directory.Delete(_homeDir, recursive: true); } catch { /* best effort */ }
    }

    [Test]
    public async Task Spawn_marks_the_slot_ready_and_close_stops_the_host_with_SIGTERM()
    {
        RhinoManager manager = Manager(WriteHost(ListeningHost));

        ChildRhino child = await manager.SpawnAsync("9");

        Assert.That(child.Status, Is.EqualTo(SlotStatus.Ready));
        Assert.That(IsListening(child.Port!.Value), Is.True);
        Assert.That(ReadLogWithin(LogOf(child), "READY", TimeSpan.FromSeconds(2)), Does.Contain("READY"));

        var watch = Stopwatch.StartNew();
        bool closed = await manager.CloseAsync(child.SlotId);

        Assert.That(closed, Is.True);
        Assert.That(IsAlive(child.Pid!.Value), Is.False);
        // Well inside the 15 s grace period: the host quit on SIGTERM, it was not killed.
        Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
        Assert.That(manager.Has(child.SlotId), Is.False);
    }

    [Test]
    public async Task A_respawn_on_the_same_slot_and_port_keeps_the_earlier_log()
    {
        RhinoManager manager = Manager(WriteHost(ListeningHost));
        ChildRhino first = await manager.SpawnAsync("9");
        await manager.CloseAsync(first.SlotId);

        ChildRhino second = await manager.SpawnAsync("9");
        await manager.CloseAsync(second.SlotId);

        // Both come back as the first free name and port; only the pid tells them apart.
        Assert.That((second.SlotId, second.Port), Is.EqualTo((first.SlotId, first.Port)));
        Assert.That(ReadLogWithin(LogOf(first), "READY", TimeSpan.FromSeconds(2)), Does.Contain($"pid {first.Pid}"));
        Assert.That(ReadLogWithin(LogOf(second), "READY", TimeSpan.FromSeconds(2)), Does.Contain($"pid {second.Pid}"));
    }

    private static string LogOf(ChildRhino child) =>
        Path.Combine(RouterPaths.LogsDir, $"rhino-mcp-host-{child.SlotId}-{child.Pid}.log");

    [Test]
    public void A_host_that_exits_early_reports_its_own_diagnosis()
    {
        RhinoManager manager = Manager(WriteHost(UnlicensedHost));

        TimeoutException ex = Assert.ThrowsAsync<TimeoutException>((Func<Task>)(() => manager.SpawnAsync("9")))!;

        Assert.That(ex.Message, Does.Contain("exited with code 1"));
        Assert.That(ex.Message, Does.Contain("set RHINO_TOKEN"));
        Assert.That(_store.ListReady(), Is.Empty, "the launching placeholder must be freed");
    }

    [Test]
    public async Task CloseAll_stops_every_host_this_router_started()
    {
        RhinoManager manager = Manager(WriteHost(ListeningHost));
        ChildRhino a = await manager.SpawnAsync("9");
        ChildRhino b = await manager.SpawnAsync("9");
        Assert.That(a.Pid, Is.Not.EqualTo(b.Pid), "Linux runs one process per slot");

        manager.CloseAll();

        Assert.That(IsAlive(a.Pid!.Value), Is.False);
        Assert.That(IsAlive(b.Pid!.Value), Is.False);
    }

    private RhinoManager Manager(string hostPath)
    {
        RouterConfig config = new("9", StartupTimeoutSeconds: 20,
            RhinoExeOverrides: new Dictionary<string, string> { ["9"] = hostPath });
        RhinoControlClient control = new(new NoHttp(), NullLogger<RhinoControlClient>.Instance);
        return new RhinoManager(config, control, _store, NullLogger<RhinoManager>.Instance);
    }

    private string WriteHost(string script)
    {
        string dir = Path.Combine(_homeDir, "bin");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, RhinoLocator.LinuxHostFileName);
        File.WriteAllText(path, script.Replace("\r\n", "\n"));
        if (OperatingSystem.IsLinux()) // always true here (SetUp ignores other OSes); tells CA1416 too
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    // The host prints READY before it is reachable, but the router's async reader
    // may not have written that line yet when the port first answers.
    private static string ReadLogWithin(string path, string expected, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        string text = "";
        while (true)
        {
            if (File.Exists(path))
            {
                using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using StreamReader reader = new(fs);
                text = reader.ReadToEnd();
            }
            if (text.Contains(expected, StringComparison.Ordinal) || DateTime.UtcNow >= deadline)
                return text;
            Thread.Sleep(50);
        }
    }

    private static bool IsListening(int port)
    {
        try
        {
            using TcpClient client = new();
            client.Connect("127.0.0.1", port);
            return true;
        }
        catch (SocketException) { return false; }
    }

    private static bool IsAlive(int pid)
    {
        try
        {
            using Process p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException) { return false; }
    }

    // The Linux close path signals the host directly; nothing here talks HTTP.
    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
