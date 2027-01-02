using System.Text;

namespace Rhino.AI;

// Stream chunk kinds; SessionStarted lives at conversation level, not inside a turn.
internal enum TurnEventKind
{
    AssistantText,
    ToolUse,
    Result,
    SessionStarted,
    Notice,
}

// Args/Result are empty for kinds that don't carry them; ToolUse holds the tool's input JSON in
// Args and (once the matching tool_result arrives) its output in Result so a chip can expand both.
// Id is the tool call id on a ToolUse event so its later result can be matched back to it; empty
// for every other kind.
// Done is the terminal update arriving, not the tool having produced output: some succeed silently.
internal sealed record TurnEvent(
    TurnEventKind Kind,
    string Text,
    DateTimeOffset At,
    string Args = "",
    string Result = "",
    string Id = "",
    bool Failed = false,
    bool Done = false);

// Mutated only while it is the current turn, apart from a plan-usage notice that lands after its end; Complete() freezes the rest.
internal sealed class Turn
{
    private object Sync { get; }
    private List<TurnEvent> EventList { get; } = new();

    internal Turn(string prompt, IReadOnlyList<AttachmentInfo> attachments, object sync, DateTimeOffset? startedAt = null)
    {
        Prompt = prompt;
        Attachments = attachments;
        StartedAt = startedAt ?? DateTimeOffset.UtcNow;
        Sync = sync;
    }

    public string Prompt { get; }
    public IReadOnlyList<AttachmentInfo> Attachments { get; }
    public DateTimeOffset StartedAt { get; }
    public DateTimeOffset? CompletedAt { get { lock (Sync) return CompletedAtValue; } }
    private DateTimeOffset? CompletedAtValue { get; set; }
    public bool Completed => CompletedAt.HasValue;

    // Summed over every request the turn made; Empty for agents that never report usage.
    public TokenUsage Usage { get { lock (Sync) return UsageValue; } }
    private TokenUsage UsageValue { get; set; } = TokenUsage.Empty;

    internal void AddUsage(TokenUsage usage) { lock (Sync) UsageValue += usage; }

    public string? Error { get { lock (Sync) return ErrorValue; } }
    private string? ErrorValue { get; set; }

    // A turn fails once: an agent that reports the same failure through two channels must not show it twice.
    internal void Fail(string reason) { lock (Sync) ErrorValue ??= reason; }

    public IReadOnlyList<TurnEvent> Events { get { lock (Sync) return EventList.ToArray(); } }

    internal void Add(TurnEvent ev) { lock (Sync) EventList.Add(ev); }
    internal void Complete(DateTimeOffset? at = null) { lock (Sync) CompletedAtValue ??= at ?? DateTimeOffset.UtcNow; }

    // Fold a tool's output into its originating ToolUse event (matched by id, most-recent first) so
    // it surfaces in that chip's expander rather than as a stray bubble. A missing id is dropped,
    // not turned into a new event.
    internal void SetToolResult(string id, string result, bool failed)
    {
        if (id.Length == 0)
            return;
        lock (Sync)
        {
            for (int i = EventList.Count - 1; i >= 0; i--)
            {
                TurnEvent ev = EventList[i];
                if (ev.Kind == TurnEventKind.ToolUse && ev.Id == id)
                {
                    EventList[i] = ev with { Result = result, Failed = failed, Done = true };
                    return;
                }
            }
        }
    }
}

// One lock guards the whole graph (shared with each Turn): reader thread writes, PromptAsync
// prompts, UI reads. Lifecycle events sit outside turns: a "session started" can arrive
// before the first turn exists.
internal sealed class Conversation
{
    private object Sync { get; } = new();
    private List<Turn> TurnList { get; } = new();
    private List<TurnEvent> LifecycleList { get; } = new();
    private Turn? Current { get; set; }

    // Transient UI state, not transcript history: the panel renders these inline while posed
    // ask_user questions are unanswered. Deliberately kept out of Render() and any persistence so a
    // half-asked question is never serialized. Appended by the ask_user tool body; cleared by the
    // panel once the answer prompt is dispatched. A list because one call can pose several questions
    // and a later call adds to the set rather than replacing it.
    private List<PendingQuestion> PendingQuestionList { get; } = new();

    private List<PendingPermission> PendingPermissionList { get; } = new();

    public Conversation(Guid agentSessionId, string agentKey, string docTitle)
    {
        AgentSessionId = agentSessionId;
        AgentKey = agentKey;
        DocTitle = docTitle;
        StartedAt = DateTimeOffset.UtcNow;
    }

    // Rebuild a live conversation from a persisted transcript so a resumed session shows its prior
    // turns and carries the saved AgentSessionId (the CLI's --resume token). The original StartedAt is
    // kept (not reset to now) so the recents ordering and header stay truthful, and the restored turns
    // are marked complete. A malformed SessionId degrades to a fresh GUID so a corrupt store can never
    // throw here.
    public static Conversation Restore(ConversationDto dto, string agentKey)
    {
        Guid sessionId = Guid.TryParse(dto.SessionId, out Guid parsed) ? parsed : Guid.NewGuid();
        Conversation convo = new(sessionId, agentKey, dto.DocTitle)
        {
            StartedAt = dto.StartedAt,
            SessionLost = dto.SessionLost,
        };

        foreach (TurnEventDto ev in dto.Lifecycle)
            convo.LifecycleList.Add(new TurnEvent(ev.Kind, ev.Text, ev.At, ev.Args, ev.Result, ev.Id, ev.Failed));

        foreach (TurnDto turnDto in dto.Turns)
        {
            Turn turn = new(turnDto.Prompt, turnDto.Attachments ?? [], convo.Sync, turnDto.StartedAt);
            foreach (TurnEventDto ev in turnDto.Events)
                // Transcripts saved before Done existed carry it as false, so fall back to the old inference.
                turn.Add(new TurnEvent(ev.Kind, ev.Text, ev.At, ev.Args, ev.Result, ev.Id, ev.Failed,
                    ev.Done || !string.IsNullOrWhiteSpace(ev.Result)));
            turn.AddUsage(turnDto.Usage);
            if (turnDto.Error is { Length: > 0 } error)
                turn.Fail(error);
            // Stamping now would date every restored turn to the restore, which is what bounds the search for images the agent wrote during it.
            turn.Complete(turnDto.CompletedAt ?? turnDto.StartedAt);
            convo.TurnList.Add(turn);
        }
        return convo;
    }

    // This is the CLI's own session id, not a plugin-internal handle: it is passed as --session-id
    // on the first spawn and as --resume afterwards, and persisted as ConversationDto.SessionId.
    // Mutable because a new conversation only learns the agent's id during its first turn.
    public Guid AgentSessionId { get; private set; }

    // Never cleared: carrying on would silently start a fresh session under a transcript the agent no longer has.
    public bool IsSessionLost { get { lock (Sync) return SessionLost; } }
    private bool SessionLost { get; set; }
    public string AgentKey { get; }
    public string DocTitle { get; }
    public DateTimeOffset StartedAt { get; private init; }

    // Raised after every mutation so a panel can re-render. Fired OUTSIDE the lock: handlers
    // marshal to the UI thread and read the graph, which would deadlock if we still held Sync.
    public event Action? Changed;

    // Live references, not a snapshot: the current turn may still be appending.
    public IReadOnlyList<Turn> Turns { get { lock (Sync) return TurnList.ToArray(); } }
    public IReadOnlyList<TurnEvent> Lifecycle { get { lock (Sync) return LifecycleList.ToArray(); } }

    public Turn BeginTurn(string prompt, IReadOnlyList<AttachmentInfo>? attachments = null)
    {
        Turn turn;
        lock (Sync)
        {
            turn = new(prompt, attachments ?? [], Sync);
            TurnList.Add(turn);
            Current = turn;
        }
        Changed?.Invoke();
        return turn;
    }

    public void Record(TurnEventKind kind, string text, string args = "", string result = "", string id = "")
    {
        lock (Sync)
            Current?.Add(new TurnEvent(kind, text, DateTimeOffset.UtcNow, args, result, id));
        Changed?.Invoke();
    }

    // Attach a completed tool's output to its originating ToolUse event (see Turn.SetToolResult).
    public void CompleteToolCall(string id, string result, bool failed = false)
    {
        lock (Sync)
            Current?.SetToolResult(id, result, failed);
        Changed?.Invoke();
    }

    public void RecordNotice(string text)
    {
        lock (Sync)
            (Current ?? TurnList.LastOrDefault())?.Add(new TurnEvent(TurnEventKind.Notice, text, DateTimeOffset.UtcNow));
        Changed?.Invoke();
    }

    public void FailTurn(string reason)
    {
        lock (Sync)
            Current?.Fail(reason);
        Changed?.Invoke();
    }

    // Agents report once per request, so this adds. Usage arriving after CompleteTurn is dropped rather than landing on the next turn.
    public void RecordUsage(TokenUsage usage)
    {
        if (usage.IsEmpty)
            return;
        lock (Sync)
            Current?.AddUsage(usage);
        Changed?.Invoke();
    }

    public TokenUsage SessionUsage
    {
        get
        {
            TokenUsage total = TokenUsage.Empty;
            lock (Sync)
                foreach (Turn turn in TurnList)
                    total += turn.Usage;
            return total;
        }
    }

    internal void AdoptSessionId(Guid sessionId)
    {
        lock (Sync)
            AgentSessionId = sessionId;
    }

    public void MarkSessionLost(string reason)
    {
        lock (Sync)
        {
            SessionLost = true;
            Current?.Fail(reason);
        }
        Changed?.Invoke();
    }

    public void NoteSessionStarted()
    {
        lock (Sync)
            LifecycleList.Add(new TurnEvent(TurnEventKind.SessionStarted, "session started", DateTimeOffset.UtcNow));
        Changed?.Invoke();
    }

    // A free-form lifecycle line, rendered like a session marker. Used to surface a fail-soft note
    // (e.g. an agent that cannot resume prior context).
    public void NoteSystem(string text)
    {
        lock (Sync)
            LifecycleList.Add(new TurnEvent(TurnEventKind.SessionStarted, text, DateTimeOffset.UtcNow));
        Changed?.Invoke();
    }

    public bool TryGetPendingQuestions(out IReadOnlyList<PendingQuestion> questions)
    {
        lock (Sync)
        {
            questions = PendingQuestionList.ToArray();
            return questions.Count > 0;
        }
    }

    // Appends: a second ask_user must not evict an earlier unanswered question.
    public void AddPendingQuestions(IReadOnlyList<PendingQuestion> questions)
    {
        lock (Sync)
            foreach (PendingQuestion question in questions)
                PendingQuestionList.Add(question);
        Changed?.Invoke();
    }

    // Removes exactly these instances, so a finished question clearing late can't wipe a newer one
    // posed after it (e.g. a superseding ask_user posed before the old answer landed).
    public void ClearPendingQuestions(IReadOnlyList<PendingQuestion> questions)
    {
        lock (Sync)
            foreach (PendingQuestion question in questions)
                for (int i = PendingQuestionList.Count - 1; i >= 0; i--)
                    if (ReferenceEquals(PendingQuestionList[i], question))
                        PendingQuestionList.RemoveAt(i);
        Changed?.Invoke();
    }

    public IReadOnlyList<PendingPermission> PendingPermissions { get { lock (Sync) return PendingPermissionList.ToArray(); } }

    public void AddPendingPermission(PendingPermission permission)
    {
        lock (Sync)
            PendingPermissionList.Add(permission);
        Changed?.Invoke();
    }

    public void RemovePendingPermission(PendingPermission permission)
    {
        lock (Sync)
            PendingPermissionList.Remove(permission);
        Changed?.Invoke();
    }

    public void CompleteTurn()
    {
        lock (Sync)
        {
            Current?.Complete();
            Current = null;   // stray late events after a terminal event are dropped, not mis-filed
        }
        Changed?.Invoke();
    }

    // Flatten to plain text; assistant chunks appended raw to rejoin the stream.
    public string Render()
    {
        StringBuilder sb = new();
        lock (Sync)
        {
            foreach (TurnEvent ev in LifecycleList)
                sb.AppendLine($"[{ev.Text}]");

            foreach (Turn turn in TurnList)
            {
                sb.AppendLine();
                sb.AppendLine($"> {turn.Prompt}");
                foreach (TurnEvent ev in turn.Events)
                {
                    switch (ev.Kind)
                    {
                        case TurnEventKind.ToolUse:
                            sb.AppendLine($"  ⚙ {ev.Text}");
                            break;
                        case TurnEventKind.Result:
                            sb.AppendLine();
                            sb.AppendLine(ev.Text);
                            break;
                        case TurnEventKind.Notice:
                            sb.AppendLine();
                            sb.AppendLine($"  · {ev.Text}");
                            break;
                        default:
                            sb.Append(ev.Text);
                            break;
                    }
                }
                sb.AppendLine();
            }
        }
        return sb.ToString();
    }
}
