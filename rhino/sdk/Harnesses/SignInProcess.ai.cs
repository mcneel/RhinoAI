using System;
using System.IO;
using System.Threading;
using System.Diagnostics;
using System.ComponentModel;
using System.Threading.Tasks;

namespace Rhino.AI;

internal static class SignInProcess
{
    public static bool TryStart(Process process)
    {
        try
        {
            return process.Start();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            return false;
        }
    }

    public static async Task<bool> ExitedAsync(Process process, CancellationToken token)
    {
        try
        {
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            return false;
        }
    }

    public static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
    }

    public static async Task<string?> ReadBeforeDeadlineAsync(Task<string> read, CancellationToken token)
    {
        Task first = await Task.WhenAny(read, Task.Delay(Timeout.Infinite, token)).ConfigureAwait(false);
        if (first != read || read.Status != TaskStatus.RanToCompletion) return null;
        return await read.ConfigureAwait(false);
    }

    public static string? ReadReason(string output, string? prefix)
    {
        string? lastLine = null;
        foreach (string raw in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;

            if (prefix is not null && line.StartsWith(prefix, StringComparison.Ordinal))
            {
                string reason = line.Substring(prefix.Length).Trim();
                if (reason.Length > 0) return reason;
            }

            lastLine = line;
        }

        return lastLine;
    }
}
