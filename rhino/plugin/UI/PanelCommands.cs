using System.Text.Json.Serialization;

namespace Rhino.AI.UI;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(ReadyCommand), "ready")]
[JsonDerivedType(typeof(CancelCommand), "cancel")]
[JsonDerivedType(typeof(NewConversationCommand), "conversation.new")]
[JsonDerivedType(typeof(LoadConversationCommand), "conversation.load")]
[JsonDerivedType(typeof(ResumeConversationCommand), "conversation.resume")]
[JsonDerivedType(typeof(ExitReviewCommand), "conversation.exitReview")]
[JsonDerivedType(typeof(SelectAgentCommand), "agent.select")]
[JsonDerivedType(typeof(LoginCommand), "agent.login")]
[JsonDerivedType(typeof(UsageCommand), "agent.usage")]
[JsonDerivedType(typeof(AnswerQuestionCommand), "question.answer")]
[JsonDerivedType(typeof(DismissQuestionCommand), "question.dismiss")]
[JsonDerivedType(typeof(AnswerPermissionCommand), "permission.answer")]
[JsonDerivedType(typeof(ToolChipCommand), "tool.chip")]
[JsonDerivedType(typeof(PickAttachmentsCommand), "attachments.pick")]
[JsonDerivedType(typeof(SetZoomCommand), "zoom.set")]
[JsonDerivedType(typeof(OpenSettingsCommand), "settings.open")]
[JsonDerivedType(typeof(OpenHelpCommand), "help.open")]
[JsonDerivedType(typeof(OpenUrlCommand), "url.open")]
[JsonDerivedType(typeof(ClipboardCommand), "clipboard.write")]
[JsonDerivedType(typeof(OpenMenuCommand), "menu.open")]
[JsonDerivedType(typeof(ListMcpsCommand), "mcps.list")]
[JsonDerivedType(typeof(ToggleMcpCommand), "mcp.toggle")]
internal abstract partial record PanelCommand { }

internal sealed record ReadyCommand : PanelCommand;
internal sealed record CancelCommand : PanelCommand;
internal sealed record NewConversationCommand : PanelCommand;
internal sealed record LoadConversationCommand(string SessionId) : PanelCommand;
internal sealed record ResumeConversationCommand(string SessionId) : PanelCommand;
internal sealed record ExitReviewCommand : PanelCommand;
internal sealed record SelectAgentCommand(string Name) : PanelCommand;
internal sealed record LoginCommand : PanelCommand;
internal sealed record UsageCommand : PanelCommand;
internal sealed record AnswerQuestionCommand(IReadOnlyList<QuestionAnswer> Items) : PanelCommand;
internal sealed record DismissQuestionCommand(IReadOnlyList<string> Ids) : PanelCommand;
internal sealed record AnswerPermissionCommand(string Id, PermissionAnswer Answer) : PanelCommand;

[JsonConverter(typeof(JsonStringEnumConverter))]
internal enum PermissionAnswer { Deny, Allow, Always }
internal sealed record ToolChipCommand(string CallId, string ChipId) : PanelCommand;
internal sealed record PickAttachmentsCommand : PanelCommand;
internal sealed record SetZoomCommand(double Level) : PanelCommand;
internal sealed record OpenSettingsCommand : PanelCommand;
internal sealed record OpenHelpCommand : PanelCommand;
internal sealed record OpenUrlCommand(string Url) : PanelCommand;
internal sealed record ClipboardCommand(string Text) : PanelCommand;
internal sealed record ListMcpsCommand : PanelCommand;
internal sealed record ToggleMcpCommand(string Name, bool Enabled) : PanelCommand;

internal sealed record OpenMenuCommand(
    double X,
    double Y,
    bool CanZoomIn,
    bool CanZoomOut,
    bool CanResetZoom,
    string ZoomLabel,
    string Selection) : PanelCommand;

internal sealed record QuestionAnswer(string Id, IReadOnlyList<string> Answers);
