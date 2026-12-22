using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Rhino.AI.UI;

// The host -> panel half of the wire protocol. One closed union, discriminated on "type", matching
// HostEvent in rhino/panel/src/protocol/events.ts.
//
// These are deltas, not snapshots: `turn.text` names the block it extends and `turn.tool.patch`
// names the call it completes, so the panel never re-reads or re-diffs the conversation. The single
// snapshot event exists only to establish a session when a panel first attaches.
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(HelloEvent), "hello")]
[JsonDerivedType(typeof(ThemeEvent), "theme")]
[JsonDerivedType(typeof(AgentsEvent), "agents")]
[JsonDerivedType(typeof(ContextEvent), "context")]
[JsonDerivedType(typeof(HistoryEvent), "history")]
[JsonDerivedType(typeof(ConversationEvent), "conversation")]
[JsonDerivedType(typeof(ConversationModeEvent), "conversation.mode")]
[JsonDerivedType(typeof(TurnBeginEvent), "turn.begin")]
[JsonDerivedType(typeof(TurnTextEvent), "turn.text")]
[JsonDerivedType(typeof(TurnToolEvent), "turn.tool")]
[JsonDerivedType(typeof(TurnToolPatchEvent), "turn.tool.patch")]
[JsonDerivedType(typeof(TurnImageEvent), "turn.image")]
[JsonDerivedType(typeof(TurnNoticeEvent), "turn.notice")]
[JsonDerivedType(typeof(TurnUsageEvent), "turn.usage")]
[JsonDerivedType(typeof(TurnEndEvent), "turn.end")]
[JsonDerivedType(typeof(QuestionEvent), "question")]
[JsonDerivedType(typeof(QuestionClearEvent), "question.clear")]
[JsonDerivedType(typeof(PermissionEvent), "permission")]
[JsonDerivedType(typeof(PermissionClearEvent), "permission.clear")]
[JsonDerivedType(typeof(AttachmentsAddEvent), "attachments.add")]
[JsonDerivedType(typeof(NoticeEvent), "notice")]
[JsonDerivedType(typeof(StatusEvent), "status")]
[JsonDerivedType(typeof(McpsEvent), "mcps")]
[JsonDerivedType(typeof(UsageEvent), "usage")]
[JsonDerivedType(typeof(ZoomEvent), "zoom")]
[JsonDerivedType(typeof(ReloadEvent), "reload")]
internal abstract record PanelEvent;

internal sealed record HelloEvent(PanelHost Host, string Language, IReadOnlyDictionary<string, string> Strings) : PanelEvent;
internal sealed record ThemeEvent(string Scheme, IReadOnlyDictionary<string, string>? Tokens) : PanelEvent;
internal sealed record AgentsEvent(IReadOnlyList<PanelAgent> Agents, string? Active) : PanelEvent;
internal sealed record ContextEvent(IReadOnlyList<PanelContextItem> Items) : PanelEvent;
internal sealed record HistoryEvent(IReadOnlyList<PanelHistoryEntry> Entries) : PanelEvent;
internal sealed record ConversationEvent(PanelConversation Snapshot) : PanelEvent;
internal sealed record ConversationModeEvent(string Mode, bool Resumable) : PanelEvent;
internal sealed record TurnBeginEvent(PanelTurn Turn) : PanelEvent;
internal sealed record TurnTextEvent(string TurnId, string BlockId, string Delta) : PanelEvent;
internal sealed record TurnToolEvent(string TurnId, PanelToolCall Call) : PanelEvent;
internal sealed record TurnToolPatchEvent(string TurnId, string CallId, PanelToolPatch Patch) : PanelEvent;
internal sealed record TurnImageEvent(string TurnId, PanelImage Image) : PanelEvent;
internal sealed record TurnNoticeEvent(string TurnId, string BlockId, string Level, string Text) : PanelEvent;
internal sealed record TurnUsageEvent(string TurnId, PanelUsage Usage) : PanelEvent;
internal sealed record TurnEndEvent(string TurnId, string Status, string CompletedAt, string? Error) : PanelEvent;
internal sealed record QuestionEvent(PanelQuestion Question) : PanelEvent;
internal sealed record QuestionClearEvent(string Id) : PanelEvent;
internal sealed record PermissionEvent(PanelPermission Permission) : PanelEvent;
internal sealed record PermissionClearEvent(string Id) : PanelEvent;
internal sealed record AttachmentsAddEvent(IReadOnlyList<PanelAttachment> Attachments) : PanelEvent;
internal sealed record NoticeEvent(string Level, string Text) : PanelEvent;
internal sealed record StatusEvent(string? Text) : PanelEvent;
internal sealed record McpsEvent(IReadOnlyList<PanelMcp> Mcps) : PanelEvent;

// Kind is stdio, http or memory. Tools is 0 until a lazily started MCP has been initialized.
internal sealed record PanelMcp(string Name, string Kind, int Tools, bool Enabled, bool CanToggle);

internal sealed record UsageEvent(string? Agent, IReadOnlyList<PanelUsageLimit> Limits, string? Note) : PanelEvent;
internal sealed record PanelUsageLimit(string Label, int? UsedPercent, bool Reached, string? ResetsAt);

// The host owns the menu, the panel owns the zoom ladder, so this carries an intent rather than a
// level and the ladder is never duplicated on this side. "set" is the exception: the stored level.
internal sealed record ZoomEvent(string Action, double? Level = null) : PanelEvent;
internal sealed record ReloadEvent : PanelEvent;

internal sealed record PanelHost(
    string Product,
    string Version,
    string Platform,
    string DocTitle,
    PanelCapabilities Capabilities);

internal sealed record PanelCapabilities(
    bool Attachments,
    bool ViewportCapture,
    bool UndoTurn,
    bool Grasshopper,
    bool PluginCommands);

internal sealed record PanelAgent(
    string Name,
    string Label,
    string Model,
    string ModelLabel,
    string Availability,
    string? Detail,
    bool UsesLocalSettings,
    IReadOnlyList<PanelEffort> Efforts,
    string Effort,
    bool Builtin = true);

internal sealed record PanelEffort(string Id, string Label);

internal sealed record PanelUsage(int InputTokens, int OutputTokens);

// Src is a route on the panel's own listener, never a file path: the page has no filesystem to read one with.
internal sealed record PanelImage(string Id, string Name, string Src, long Bytes);

// What the composer's @ menu offers. Kind drives the icon, so it has to be one the panel knows:
// selection, layer, view, document, block, grasshopper or file.
internal sealed record PanelContextItem(string Id, string Kind, string Label, string? Detail, int? Count);

// Args/Result are raw JSON when the tool produced JSON, so the panel can pretty-print and highlight
// them; a payload that will not parse degrades to a JSON string rather than being dropped.
internal sealed record PanelToolCall(
    string Id,
    string Name,
    string Title,
    JsonNode? Args,
    string Status,
    JsonNode? Result,
    string? Error,
    string StartedAt,
    int? DurationMs,
    bool? Mutated,
    IReadOnlyList<PanelToolChip> Chips);

internal sealed record PanelToolChip(string Id, string Label, string? Icon, string? Style);

// Chips travels as an empty array, never null: PanelJson drops nulls, so the panel could never clear it.
internal sealed record PanelToolPatch(
    string? Status,
    string? Title,
    JsonNode? Result,
    string? Error,
    int? DurationMs,
    IReadOnlyList<PanelToolChip> Chips);

// Blocks arrive as their own events, so a turn always begins empty. Context/Plan are the seams left to fill.
internal sealed record PanelTurn(
    string Id,
    string Prompt,
    IReadOnlyList<PanelAttachment> Attachments,
    IReadOnlyList<object> Context,
    string StartedAt,
    string Status,
    PanelUsage? Usage,
    IReadOnlyList<object> Blocks,
    IReadOnlyList<object> Plan,
    bool Undoable,
    string? Error);

// A row in the history drawer. Resumable is false when the conversation's agent is no longer
// installed or enabled, or has lost the session, so the panel offers review only.
internal sealed record PanelHistoryEntry(
    string SessionId,
    string Title,
    string Agent,
    string DocTitle,
    string StartedAt,
    int Turns,
    PanelUsage Usage,
    bool Resumable);

// Mode is live, review (a saved conversation) or ended (the live conversation's agent session is gone).
internal sealed record PanelConversation(
    string SessionId,
    string Agent,
    string DocTitle,
    string StartedAt,
    IReadOnlyList<PanelTurn> Turns,
    string Mode,
    bool Resumable);

internal sealed record PanelPermission(string Id, string Tool, string Mcp, JsonNode? Args);

internal sealed record PanelQuestion(
    string Id,
    string Question,
    IReadOnlyList<string> Options,
    string Mode,
    bool AllowOther);
