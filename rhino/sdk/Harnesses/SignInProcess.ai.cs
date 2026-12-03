using System;
using System.Threading;
using System.Threading.Tasks;

namespace Rhino.AI;

internal static class SignInProcess
{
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
