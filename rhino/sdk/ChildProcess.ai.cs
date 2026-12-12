using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Collections.Concurrent;

namespace Rhino.AI;

internal sealed class ChildProcess : IDisposable
{

    private const int ErrorTailLines = 20;

    private Process Process { get; }

    private string Name { get; }

    private Action<string>? ReportErrorLine { get; }

    private ConcurrentQueue<string> ErrorLines { get; } = new();

    public ChildProcess(string fileName, IEnumerable<string> arguments, string? workingDirectory = null,
        IReadOnlyDictionary<string, string>? environment = null, Action<string>? reportErrorLine = null)
    {
        Name = Path.GetFileName(fileName);
        ReportErrorLine = reportErrorLine;

        // No BOM: the children parse stdin as JSON lines, and a preamble is a syntax error.
        UTF8Encoding utf8 = new(encoderShouldEmitUTF8Identifier: false);
        ProcessStartInfo info = new()
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
#if !NET48
            StandardInputEncoding = utf8,
#endif
            StandardOutputEncoding = utf8,
            StandardErrorEncoding = utf8,
        };

        if (workingDirectory is not null)
            info.WorkingDirectory = workingDirectory;

        foreach (string argument in arguments)
            info.AddArgument(argument);

        if (environment is not null)
        {
            foreach (KeyValuePair<string, string> variable in environment)
                info.Environment[variable.Key] = variable.Value;
        }

        Process = new() { StartInfo = info, EnableRaisingEvents = true };
        Process.ErrorDataReceived += ReadError;
    }

    public StreamWriter StandardInput => Process.StandardInput;

    public StreamReader StandardOutput => Process.StandardOutput;

    public int ExitCode => Process.ExitCode;

    public bool HasExited
    {
        get
        {
            try
            {
                return Process.HasExited;
            }
            catch (Exception ex)
            {
                SdkTrace.Caught($"Checking whether {Name} has exited", ex);
                return true;
            }
        }
    }

    public string? ErrorTail => ErrorLines.IsEmpty ? null : string.Join("\n", ErrorLines);

    // A process that serves many turns would otherwise quote one turn's errors in another's failure.
    public void ClearErrorTail()
    {
        while (ErrorLines.TryDequeue(out _)) { }
    }

    public void Start()
    {
        if (KillSwitch.NoAI) throw new PermissionException("AI is not permitted by the user");

        if (!Process.Start())
            throw new InvalidOperationException($"{Process.StartInfo.FileName} did not start a new process.");

        Process.BeginErrorReadLine();
    }

    public bool TryStart()
    {
        try
        {
            Start();
            return true;
        }
        catch (Exception ex)
        {
            SdkTrace.Caught($"Starting {Name}", ex);
            return false;
        }
    }

    public async Task WaitForExitAsync(CancellationToken token) => await Process.WaitForExitAsync(token).ConfigureAwait(false);

    public async Task<bool> TryWaitForExitAsync(CancellationToken deadline)
    {
        try
        {
            await Process.WaitForExitAsync(deadline).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            Kill();
            return false;
        }
    }

    public void Kill()
    {
        try
        {
            if (!Process.HasExited)
                Process.Kill(entireProcessTree: true);
        }
        catch (Exception ex)
        {
            SdkTrace.Caught($"Killing {Name}", ex);
        }
    }

    public void Stop(TimeSpan grace)
    {
        try
        {
            if (Process.HasExited) return;

            Process.StandardInput.Close();
            if (Process.WaitForExit((int)grace.TotalMilliseconds)) return;
        }
        catch (Exception ex)
        {
            SdkTrace.Caught($"Closing {Name}", ex);
        }

        Kill();
    }

    public void Dispose()
    {
        Kill();
        Process.Dispose();
    }

    private void ReadError(object sender, DataReceivedEventArgs e)
    {
        if (e.Data is not string line || string.IsNullOrWhiteSpace(line)) return;

        ReportErrorLine?.Invoke(line);
        ErrorLines.Enqueue(line);
        while (ErrorLines.Count > ErrorTailLines && ErrorLines.TryDequeue(out _)) { }
    }

}
