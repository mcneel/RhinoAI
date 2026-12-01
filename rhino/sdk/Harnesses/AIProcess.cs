using System;
using System.IO;
using System.Threading;
using System.Diagnostics;
using System.ComponentModel;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Collections.Concurrent;

namespace Rhino.AI;

internal class AIProcess : IDisposable
{

    private const int ErrorTailLines = 20;

    public Process Process { get; }

    private Action<string> ReportErrorLine { get; }

    private ConcurrentQueue<string> ErrorLines { get; } = new();
    public StreamWriter StandardInput => Process.StandardInput;
    public StreamReader StandardOutput => Process.StandardOutput;

    public int ExitCode => Process.ExitCode;

    // CLIs write warnings and progress to stderr on turns that succeed, so it only explains a process that died without a result.
    public string? ErrorTail => ErrorLines.IsEmpty ? null : string.Join("\n", ErrorLines);

    public AIProcess(Process process, Action<string> reportErrorLine)
    {
        Process = process;
        ReportErrorLine = reportErrorLine;

        process.ErrorDataReceived += ReadErrors;
    }

    private void ReadErrors(object sender, DataReceivedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(e.Data)) return;
        string line = e.Data!;
        ReportErrorLine(line);
        ErrorLines.Enqueue(line);
        while (ErrorLines.Count > ErrorTailLines && ErrorLines.TryDequeue(out _)) { }
    }

    public void Start()
    {
        if (!Process.Start())
            throw new InvalidOperationException($"{Process.StartInfo.FileName} did not start a new process.");

        Process.BeginErrorReadLine();
    }

    public void Kill()
    {
        try
        {
            if (!Process.HasExited)
                Process.Kill(entireProcessTree: true);
        }
        // Never started, exited between the check and the kill, or the OS refused part of the tree.
        catch (Exception ex) when (ex is InvalidOperationException or AggregateException or Win32Exception) { }
    }

    public void Dispose()
    {
        Kill();
        Process.Dispose();
    }

    public async Task WaitForExitAsync(CancellationToken token) => await Process.WaitForExitAsync(token);

}
