using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Text.Json.Nodes;
using System.Collections.Generic;

namespace Rhino.AI;

internal static class CodexUsage
{
    public static TimeSpan Limit { get; } = TimeSpan.FromSeconds(20);

    private const long ReadId = 2;

    public static async Task<IReadOnlyList<RateLimitTurn>> ReadAsync(string exePath, string workingDirectory, string? codexHome, CancellationToken token)
    {
        using Process codex = CodexHarness.NewAppServer(exePath, workingDirectory, codexHome);
        if (!SignInProcess.TryStart(codex)) return [];

        _ = codex.StandardError.ReadToEndAsync();

        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(Limit);
        using CancellationTokenRegistration stop = deadline.Token.Register(() => SignInProcess.Kill(codex));

        try
        {
            if (!await CodexRpc.InitializeAsync(codex).ConfigureAwait(false)) return [];

            JsonObject? reply = await CodexRpc.CallAsync(codex, ReadId, "account/rateLimits/read", new JsonObject()).ConfigureAwait(false);
            return Read(reply?["result"]);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            return [];
        }
        finally
        {
            SignInProcess.Kill(codex);
        }
    }

    internal static IReadOnlyList<RateLimitTurn> Read(JsonNode? result)
        => [.. CodexStreamParser.RateLimitTurns(result?["rateLimits"]).OfType<RateLimitTurn>()];
}
