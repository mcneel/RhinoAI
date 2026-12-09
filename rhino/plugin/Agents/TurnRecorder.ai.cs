using Rhino.UI;

using Rhino.AI.Models;

namespace Rhino.AI;

internal sealed class TurnRecorder(Conversation conversation, string agentName, Guid agentId, UsageSteps usageSteps)
{
    private Conversation Conversation { get; } = conversation;

    private string AgentName { get; } = agentName;

    private Guid AgentId { get; } = agentId;

    private UsageSteps UsageSteps { get; } = usageSteps;

    private RateLimitTurn? ReachedLimit { get; set; }

    private bool IsLimitExplained { get; set; }

    // A system message is either a note on a turn that goes ahead or the reason a turn died, and only the next message or the turn's end tells which.
    private string? HeldSystemMessage { get; set; }

    private bool HasEnded { get; set; }

    public bool HasAuthFailure { get; private set; }

    public void Record(ITurn turn)
    {
        switch (turn)
        {
            case MessageTurn { Role: RoleType.Assistant } message:
                Conversation.Record(TurnEventKind.AssistantText, message.Data);
                break;

            case MessageTurn { Role: RoleType.System } message:
                ShowHeldNote();
                HeldSystemMessage = message.Data;
                break;

            case ToolTurn tool:
                Conversation.Record(TurnEventKind.ToolUse, tool.Name, args: ToolArgs.ToJson(tool.Args).ToJsonString(), id: tool.Id);
                break;

            case ToolResultTurn result:
                Conversation.CompleteToolCall(result.Id, result.Data, failed: !result.Success);
                break;

            case UsageTurn usage:
                Conversation.RecordUsage(new TokenUsage(usage.InputTokens, usage.OutputTokens));
                break;

            case RateLimitTurn limit:
                RecordLimit(limit);
                break;

            case TurnEnd end:
                RecordEnd(end);
                break;
        }
    }

    public void Finish()
    {
        if (HasEnded)
            ShowHeldNote();
        else
            Fail(HeldSystemMessage);

        // Only a Claude turn ends on UsageLimit, so a limit reached on any other ending still needs its own line.
        if (ReachedLimit is RateLimitTurn reached && !IsLimitExplained && UsageSteps.Reach(WindowOf(reached), reached.ResetsAt))
            Conversation.Record(TurnEventKind.Notice, UsageLimitText.Reached(reached));
    }

    private void RecordLimit(RateLimitTurn limit)
    {
        if (limit.LimitReached)
        {
            ReachedLimit = limit;
            return;
        }

        if (limit.UsedPercent is int used && UsageSteps.Cross(WindowOf(limit), used, limit.ResetsAt) is not null)
            Conversation.Record(TurnEventKind.Notice, UsageLimitText.Step(limit, used));
    }

    private UsageWindow WindowOf(RateLimitTurn limit) => new(AgentId, limit.Window, limit.Scope);

    private void RecordEnd(TurnEnd end)
    {
        HasEnded = true;

        switch (end.Reason)
        {
            case StopReason.InvalidSession:
                ShowHeldNote();
                Conversation.MarkSessionLost(string.Format(Localization.LocalizeString("{0} no longer has this conversation. Start a new conversation to keep working.", 26), AgentName));
                return;

            case StopReason.UnAuthenticated:
                HasAuthFailure = true;
                Fail(end.Data is { Length: > 0 } detail
                    ? string.Format(Localization.LocalizeString("{0} could not authenticate: {1}", 27), AgentName, detail)
                    : string.Format(Localization.LocalizeString("{0} is not signed in.", 28), AgentName));
                return;

            case StopReason.RanOutOfTokens:
                Fail("Ran out of output tokens while thinking. Raise this model's max output tokens in AI settings.");
                return;

            case StopReason.MaxTokens:
                Fail("Reply was cut off at the max output token limit.");
                return;

            case StopReason.Refusal:
                Fail(end.Data is { Length: > 0 } refusal
                    ? $"{AgentName} declined to continue with this request: {refusal}"
                    : $"{AgentName} declined to continue with this request.");
                return;

            case StopReason.UsageLimit when ReachedLimit is RateLimitTurn reached:
                IsLimitExplained = true;
                UsageSteps.Reach(WindowOf(reached), reached.ResetsAt);
                Fail(UsageLimitText.Reached(reached));
                return;

            case StopReason.Cancelled:
                ShowHeldNote();
                return;
        }

        if (end.Success)
        {
            ShowHeldNote();
            return;
        }

        Fail(end.Data is { Length: > 0 } data ? data : HeldSystemMessage);
    }

    // The held message is the reason itself when the turn gave none, or when Codex repeats its last error as the turn's.
    private void Fail(string? reason)
    {
        if (HeldSystemMessage != reason)
            ShowHeldNote();
        HeldSystemMessage = null;

        Conversation.FailTurn(reason is { Length: > 0 }
            ? reason
            : string.Format(Localization.LocalizeString("{0} stopped before finishing the turn.", 29), AgentName));
    }

    private void ShowHeldNote()
    {
        if (HeldSystemMessage is { Length: > 0 } note)
            Conversation.NoteSystem(string.Format(Localization.LocalizeString("{0}: {1}", 30), AgentName, note));
        HeldSystemMessage = null;
    }
}
