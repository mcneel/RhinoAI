using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;

namespace Rhino.AI;

internal static class ClaudeUsage
{
    public static TimeSpan Limit { get; } = TimeSpan.FromSeconds(10);

    // Settings, hooks and MCP servers stay off so the check never runs the user's own setup, and nothing lands in their resume list.
    private static string[] Arguments { get; } =
    [
        "-p", "/usage",
        "--output-format", "stream-json",
        "--verbose",
        "--no-session-persistence",
        "--strict-mcp-config",
        "--setting-sources", "",
    ];

    public static async Task<IReadOnlyList<RateLimitTurn>> ReadAsync(Harness harness, string exePath, string workingDirectory, CancellationToken token)
    {
        using ChildProcess claude = new(exePath, Arguments, workingDirectory);

        if (!claude.TryStart()) return [];
        claude.StandardInput.Close();

        Task<string> output = claude.StandardOutput.ReadToEndAsync();

        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(Limit);

        if (!await claude.TryWaitForExitAsync(deadline.Token).ConfigureAwait(false)) return [];

        return await SignInProcess.ReadBeforeDeadlineAsync(output, deadline.Token).ConfigureAwait(false) is string stdout
            ? Read(harness, stdout)
            : [];
    }

    internal static IReadOnlyList<RateLimitTurn> Read(Harness harness, string stdout)
    {
        ClaudeStreamParser parser = new(harness, Guid.Empty, _ => { });
        return [.. stdout.Split('\n').SelectMany(line => parser.Parse(line.Trim())).OfType<RateLimitTurn>()];
    }
}
