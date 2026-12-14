using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Rhino.AI.Router;

// Starts and stops rhino-mcp-host, the Linux slot process (src4/rhino_linux/mcp_host
// in the rhino repo). The host is a headless RhinoCore that loads RhinoAI, starts its
// listener on RHINO_MCP_AUTOSTART_PORT, prints "READY", and runs until SIGTERM/SIGINT
// or end-of-file on stdin; both make it dispose RhinoCore and exit 0.
//
// We hold the write end of the host's stdin for the life of the slot and never write
// to it. If this router dies without reaching CloseAll (SIGKILL, crash), the kernel
// closes that pipe and the host stops by itself instead of lingering as an orphan.
//
// The host has no window, so its stdout and stderr are the only place a startup
// failure explains itself ("set RHINO_TOKEN", "port in use"). Both are written to
// ai/logs/rhino-mcp-host-<slot>-<pid>.log, and the last stderr line is kept for the spawn
// error. Draining the pipes also keeps a chatty host from blocking on a full pipe.
// Slot names and ports are reused, so the pid keeps one host's log from overwriting
// another's; logs older than LogRetention are swept when a host starts.
[SupportedOSPlatform("linux")]
internal static class LinuxSpawn
{
    private const int SIGTERM = 15;
    private static readonly TimeSpan LogRetention = TimeSpan.FromDays(7);

    // Keyed by pid: CloseAsync and CloseAll only know a slot's pid, and a slot
    // closed by another router (no entry here) is still reachable by signal.
    private static readonly ConcurrentDictionary<int, Host> Hosts = new();

    public sealed class Host
    {
        private readonly object _gate = new();
        private StreamWriter? _log;
        private volatile string? _lastErrorLine;

        internal Host(Process process, StreamWriter? log, string logPath)
        {
            Process = process;
            _log = log;
            LogPath = logPath;
        }

        public Process Process { get; }
        public string LogPath { get; }

        // The host prints its own diagnosis to stderr right before a failing exit.
        // Read it after Process.WaitForExit(), which waits for the async readers to drain.
        public string? LastErrorLine => _lastErrorLine;

        internal void Append(string stream, string? line, bool isError)
        {
            if (line is null) return; // end of that stream
            if (isError && !string.IsNullOrWhiteSpace(line)) _lastErrorLine = line;
            lock (_gate)
            {
                _log?.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{DateTime.Now:HH:mm:ss.fff} {stream} {line}"));
            }
        }

        // Closing our end of the pipe is the host's "please stop" signal.
        internal void CloseStdin()
        {
            try { Process.StandardInput.Close(); } catch { /* already exited */ }
        }

        // Only the log: the Process stays usable, because the spawn path may still be
        // reading HasExited/ExitCode when the Exited handler runs.
        internal void CloseLog()
        {
            lock (_gate)
            {
                _log?.Dispose();
                _log = null;
            }
        }
    }

    public static Host Start(string hostPath, string slotId, int port, string portEnvVar)
    {
        Directory.CreateDirectory(RouterPaths.LogsDir);
        SweepOldLogs();

        // UseShellExecute=false inherits the router's environment, which is how
        // RHINO_TOKEN (Core-Hour Billing licence) and RHINO_MCP_HOME reach the host.
        ProcessStartInfo psi = new(hostPath)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(hostPath) ?? "/",
        };
        psi.Environment[portEnvVar] = port.ToString(CultureInfo.InvariantCulture);

        Process process = new() { StartInfo = psi, EnableRaisingEvents = true };
        try
        {
            if (!process.Start())
                throw new InvalidOperationException($"Failed to start '{hostPath}'.");
        }
        catch
        {
            process.Dispose();
            throw;
        }

        // The log is named after the pid, so it opens once the process exists. Nothing
        // is lost meanwhile: output waits in the pipe until BeginOutputReadLine below.
        int pid = process.Id;
        string logPath = Path.Combine(RouterPaths.LogsDir, string.Create(CultureInfo.InvariantCulture,
            $"{RhinoLocator.LinuxHostFileName}-{FileSafe(slotId)}-{pid}.log"));
        StreamWriter? log = null;
        try
        {
            log = new StreamWriter(new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
            {
                AutoFlush = true,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A host without a log still works; only its startup diagnosis is lost.
        }

        Host host = new(process, log, logPath);
        Hosts[pid] = host;
        process.OutputDataReceived += (_, e) => host.Append("out", e.Data, isError: false);
        process.ErrorDataReceived += (_, e) => host.Append("err", e.Data, isError: true);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        // Forget the host once it is gone, whoever stopped it. WaitForExit() lets the
        // async readers drain so the log keeps the host's last words. A host that died
        // before the handler was attached never raises Exited, so check once afterwards.
        int cleanedUp = 0;
        void Forget()
        {
            if (Interlocked.Exchange(ref cleanedUp, 1) != 0) return;
            try { process.WaitForExit(); } catch { /* disposed */ }
            Hosts.TryRemove(new KeyValuePair<int, Host>(pid, host));
            host.CloseLog();
        }
        process.Exited += (_, _) => Forget();
        if (process.HasExited)
            Forget();

        return host;
    }

    private static string FileSafe(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        return string.Concat(name.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c));
    }

    private static void SweepOldLogs()
    {
        DateTime cutoff = DateTime.UtcNow - LogRetention;
        try
        {
            foreach (string file in Directory.EnumerateFiles(RouterPaths.LogsDir, RhinoLocator.LinuxHostFileName + "-*.log"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                        File.Delete(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* next start retries */ }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best effort */ }
    }

    // Ask a host to stop: close its stdin if this router started it, and send SIGTERM
    // either way, so a slot launched by another router sharing state.db stops too.
    // Returns false when the signal could not be delivered (no such process).
    public static bool Terminate(int pid)
    {
        if (Hosts.TryGetValue(pid, out Host? host))
            host.CloseStdin();
        return kill(pid, SIGTERM) == 0;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int sig);
}
