using System;
using System.Text.RegularExpressions;

namespace Rhino.AI;

// Not in the ACP spec: agy 1.6.2 reports a failed turn as one last message in this form, then ends the turn as if it had worked.
internal static class AntigravityFailure
{

    private static Regex Reported { get; } = new(
        @"^\n⚠ (?<source>agent executor error: (?:generating and executing: )?|failed to construct executor: )?(?<reason>.+)\n$",
        RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static Regex ApiError { get; } = new(
        @"^Error (?<code>\d{3}), Message: (?<message>.+?), Status: \w*, Details: ",
        RegexOptions.Singleline | RegexOptions.CultureInvariant);

    /// <summary>Reads a turn's last chunk. One that names no source counts only when it is a whole message, since a reply can contain a warning too.</summary>
    public static TurnEnd? Read(string lastChunk, bool isWholeMessage)
    {
        Match reported = Reported.Match(lastChunk);
        if (!reported.Success || !(isWholeMessage || reported.Groups["source"].Success)) return null;

        string reason = reported.Groups["reason"].Value;
        Match api = ApiError.Match(reason);
        string message = api.Success ? $"{api.Groups["message"].Value} ({api.Groups["code"].Value})" : reason;

        return new TurnEnd(ReasonOf(reason, api.Groups["code"].Value), message);
    }

    private static StopReason ReasonOf(string reason, string code)
    {
        if (code == "401" || reason.Contains("reason:API_KEY_INVALID")) return StopReason.UnAuthenticated;
        if (reason.StartsWith("A response attempt was blocked by content safety filters", StringComparison.Ordinal)) return StopReason.Refusal;
        if (reason.Contains("exceeded the output token limit")) return StopReason.MaxTokens;

        return StopReason.Error;
    }

}
