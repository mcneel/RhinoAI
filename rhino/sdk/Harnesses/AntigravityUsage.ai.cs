using System;
using System.Threading;
using System.Text.Json;
using System.Globalization;
using System.Threading.Tasks;
using System.Text.Json.Nodes;
using System.Collections.Generic;

namespace Rhino.AI;

internal static class AntigravityUsage
{

    public static TimeSpan Limit { get; } = TimeSpan.FromSeconds(15);

    public static async Task<IReadOnlyList<RateLimitTurn>> ReadAsync(string exePath, string workingDirectory, CancellationToken token)
    {
        using ChildProcess agy = new(exePath, ["usage", "--json"], workingDirectory);
        if (!agy.TryStart()) return [];
        agy.StandardInput.Close();

        Task<string> output = agy.StandardOutput.ReadToEndAsync();

        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(Limit);

        if (!await agy.TryWaitForExitAsync(deadline.Token).ConfigureAwait(false)) return [];

        return await SignInProcess.ReadBeforeDeadlineAsync(output, deadline.Token).ConfigureAwait(false) is string stdout ? Read(stdout) : [];
    }

    internal static IReadOnlyList<RateLimitTurn> Read(string stdout)
    {
        JsonArray groups;
        try
        {
            groups = JsonNode.Parse(stdout)?["command"]?["data"]?["groups"] as JsonArray ?? [];
        }
        catch (JsonException)
        {
            return [];
        }

        List<RateLimitTurn> limits = [];
        foreach (JsonNode? group in groups)
        {
            string? scope = groups.Count > 1 ? group?["name"]?.GetValue<string>() : null;
            foreach (JsonNode? bucket in group?["buckets"] as JsonArray ?? [])
            {
                if (bucket?["remaining_fraction"] is not JsonValue value || !value.TryGetValue(out double remaining)) continue;

                limits.Add(new RateLimitTurn(
                    WindowOf(bucket["window"]?.GetValue<string>()),
                    scope,
                    usedPercent: (int)Math.Round((1 - remaining) * 100),
                    limitReached: remaining <= 0,
                    ResetOf(bucket["reset_time"]?.GetValue<string>())));
            }
        }

        return limits;
    }

    private static TimeSpan? WindowOf(string? window) => window switch
    {
        "weekly" => TimeSpan.FromDays(7),
        "daily" => TimeSpan.FromDays(1),
        _ => null,
    };

    private static DateTimeOffset? ResetOf(string? time)
        => DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset reset) ? reset : null;

}
