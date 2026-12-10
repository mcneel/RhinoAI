using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Rhino.UI;
using Rhino.AI.Models;
using Rhino.AI.PlugIns;

namespace Rhino.AI;

internal sealed class AgentRunner : IDisposable
{
    private Agent Agent { get; }

    private object Gate { get; } = new();

    private CancellationTokenSource? TurnCancellation { get; set; }

    private bool HasAttached { get; set; }

    private Dictionary<IMcpDefinition, Mcp> CustomMcpsByDefinition { get; } = [];

    private HttpMcp? DocumentMcp { get; set; }

    private bool IsDisposed { get; set; }

    public Guid DefinitionId { get; }
    public IAgentDefinition? Definition => AIInstances.Agents.FromId(DefinitionId);

    public Conversation Conversation { get; }

    private CliSignInRunner SignIn { get; }

    private UsageSteps UsageSteps { get; }

    public string Key => DefinitionId.ToString();

    public string Name => Definition?.DisplayName ?? Key;

    public bool Runs(Agent agent) => ReferenceEquals(Agent, agent);

    private AgentRunner(IAgentDefinition definition, Agent agent, Conversation conversation, UsageSteps usageSteps)
    {
        DefinitionId = definition.Id;
        Agent = agent;
        Conversation = conversation;
        SignIn = new CliSignInRunner(conversation);
        UsageSteps = usageSteps;

        Agent.Harness.PlanUsageRead += OnPlanUsageRead;
    }

    public static AgentRunner Start(IAgentDefinition definition, Agent agent, string docTitle, UsageSteps usageSteps) =>
        new(definition, agent, new Conversation(Guid.NewGuid(), definition.Id.ToString(), docTitle), usageSteps);

    public static AgentRunner Resume(IAgentDefinition definition, Agent agent, ConversationDto dto, UsageSteps usageSteps)
    {
        Conversation restored = Conversation.Restore(dto, definition.Id.ToString());
        AgentRunner runner = new(definition, agent, restored, usageSteps);

        if (definition is CliAgentDefinition)
            agent.Config.SessionId = restored.AgentSessionId;
        else
            restored.NoteSystem(Localization.LocalizeString("This agent cannot resume prior context; the turns above are shown for reference only.", 9));

        return runner;
    }

    public async Task PromptAsync(UserMessage message, Uri mcpUrl, string cwd)
    {
        CancellationTokenSource cancellation;
        lock (Gate)
        {
            if (IsDisposed)
                throw new ObjectDisposedException(nameof(AgentRunner));

            if (Conversation.IsSessionLost)
                throw new InvalidOperationException("The agent no longer has this conversation's session.");

            cancellation = new();
            TurnCancellation = cancellation;
        }

        AttachMcps(mcpUrl);
        Agent.Harness.Config.CurrentWorkingDirectory = cwd;

        Conversation.BeginTurn(message.Text, [.. message.Attachments.Select(static a => a.Info)]);
        TurnRecorder recorder = new(Conversation, Name, DefinitionId, UsageSteps);
        try
        {
            // Mid-turn, not only at the end: the feed finds a first turn's Codex images by this id.
            await foreach (ITurn turn in Agent.StreamAsync(Contents(message), cancellation.Token).ConfigureAwait(false))
            {
                AdoptAgentSessionId();
                recorder.Record(turn);
            }

            recorder.Finish();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (AgentNotReadyException ex)
        {
            Conversation.FailTurn(NotReadyText(ex.Reason));
        }
        catch (RateLimitedException ex)
        {
            Conversation.FailTurn(TryAgainText.RateLimited(ex.Vendor, ex.RetryAfter));
        }
        catch (OverloadedException ex)
        {
            Conversation.FailTurn(TryAgainText.Overloaded(ex.Vendor, ex.RetryAfter));
        }
        catch (Exception ex)
        {
            Conversation.FailTurn(ex.Message);
        }
        finally
        {
            bool isDisposed;
            lock (Gate)
            {
                TurnCancellation = null;
                isDisposed = IsDisposed;
            }
            cancellation.Dispose();

            AdoptAgentSessionId();

            Conversation.CompleteTurn();
            PersistTurn();

            if (isDisposed)
                DisposeHarness();
            else if (recorder.HasAuthFailure && SignInFor(Agent.Model) is ICliSignIn signIn)
                _ = SignIn.SignInIfSignedOutAsync(signIn, Name);
        }
    }

    private string NotReadyText(AgentNotReadyReason reason) => reason switch
    {
        AgentNotReadyReason.Removed => Localization.LocalizeString("This agent has been removed. Choose another agent to keep working.", 10),
        AgentNotReadyReason.Disabled => string.Format(Localization.LocalizeString("{0} is disabled. Enable it in AI settings to keep working.", 11), Name),
        AgentNotReadyReason.Unavailable when Definition is CliAgentDefinition => string.Format(Localization.LocalizeString("Could not find the {0} CLI.", 12), Name),
        AgentNotReadyReason.Unavailable => string.Format(Localization.LocalizeString("{0} is not set up. Check it in AI settings.", 13), Name),
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, null),
    };

    private void AdoptAgentSessionId()
    {
        Guid sessionId = Agent.Config.SessionId;
        if (sessionId != Guid.Empty)
            Conversation.AdoptSessionId(sessionId);
    }

    public void Login()
    {
        IModel? model = Agent.Model;
        if (SignInFor(model) is ICliSignIn signIn)
            SignIn.Start(signIn, Name);
        else if (model is DesktopModel)
            Conversation.NoteSystem(string.Format(Localization.LocalizeString("Could not find the {0} CLI.", 14), Name));
        else
            Conversation.NoteSystem($"{Name} does not need a sign-in. API keys are set in AI settings.");
    }

    public async Task<UsageReading> ReadUsageAsync()
    {
        IModel? model = Agent.Model;
        Task<IReadOnlyList<RateLimitTurn>>? reading = model switch
        {
            ClaudeDesktopModel { ExePath: string exePath } => ClaudeUsage.ReadAsync(Agent.Harness, exePath, Path.GetTempPath(), CancellationToken.None),
            CodexDesktopModel { ExePath: string exePath } => CodexUsage.ReadAsync(exePath, Path.GetTempPath(), CodexHome, CancellationToken.None),
            _ => null,
        };

        if (reading is null)
            return model is DesktopModel ? new UsageReading.CliNotFound() : new UsageReading.NoPlan();

        IReadOnlyList<RateLimitTurn> limits = await reading.ConfigureAwait(false);
        foreach (RateLimitTurn limit in limits)
            MarkShown(limit);

        return new UsageReading.Read(limits);
    }

    // Steps the usage panel already showed would otherwise be announced again on the next turn.
    private void MarkShown(RateLimitTurn limit)
    {
        UsageWindow window = new(DefinitionId, limit.Window, limit.Scope);
        if (limit.LimitReached)
            UsageSteps.Reach(window, limit.ResetsAt);
        else if (limit.UsedPercent is int used)
            UsageSteps.Cross(window, used, limit.ResetsAt);
    }

    // A /usage check can finish after its turn, and Codex reports usage between turns, so the notice joins the latest turn.
    private void OnPlanUsageRead(object? sender, IReadOnlyList<RateLimitTurn> limits)
    {
        bool isTurnRunning;
        lock (Gate)
        {
            if (IsDisposed) return;
            isTurnRunning = TurnCancellation is not null;
        }

        bool isNoted = false;
        foreach (RateLimitTurn limit in limits)
        {
            if (LateNotice(limit) is not string notice) continue;

            Conversation.RecordNotice(notice);
            isNoted = true;
        }

        if (isNoted && !isTurnRunning)
            PersistTurn();
    }

    private string? LateNotice(RateLimitTurn limit)
    {
        UsageWindow window = new(DefinitionId, limit.Window, limit.Scope);
        if (limit.LimitReached)
            return UsageSteps.Reach(window, limit.ResetsAt) ? UsageLimitText.Reached(limit) : null;

        return limit.UsedPercent is int used && UsageSteps.Cross(window, used, limit.ResetsAt) is not null
            ? UsageLimitText.Step(limit, used)
            : null;
    }

    private string? CodexHome => Agent.UsesLocalSettings ? null : CodexDesktopModel.IsolatedCodexHome;

    private ICliSignIn? SignInFor(IModel? model) => model switch
    {
        ClaudeDesktopModel { ExePath: string exePath } => new ClaudeSignIn(exePath, Path.GetTempPath()),
        CodexDesktopModel { ExePath: string exePath } => new CodexSignIn(exePath, Path.GetTempPath(), CodexHome),
        _ => null,
    };

    public void Cancel()
    {
        lock (Gate)
            TurnCancellation?.Cancel();
    }

    public void ReleaseCli()
    {
        if (Agent.Model is DesktopModel desktop)
            desktop.Release();
    }

    // A turn in flight may be mid tool call on the harness, so it disposes the harness itself once it unwinds.
    public void Dispose()
    {
        bool isTurnRunning;
        lock (Gate)
        {
            if (IsDisposed) return;
            IsDisposed = true;
            isTurnRunning = TurnCancellation is not null;
            TurnCancellation?.Cancel();
        }

        SignIn.Dispose();

        if (!isTurnRunning)
            DisposeHarness();
    }

    private void DisposeHarness()
    {
        Agent.Harness.PlanUsageRead -= OnPlanUsageRead;
        ReleaseCli();

        if (Agent.Harness is IDisposable harness)
            harness.Dispose();

        List<Mcp> ownedMcps;
        lock (Gate)
        {
            ownedMcps = [.. CustomMcpsByDefinition.Values, .. RetiredMcps];
            if (DocumentMcp is not null)
                ownedMcps.Add(DocumentMcp);
        }
        foreach (Mcp mcp in ownedMcps)
            mcp.Dispose();
    }

    public bool HasAttachedMcps { get { lock (Gate) return HasAttached; } }

    // Before the first prompt this includes the plug-in and custom MCPs that prompt will attach, so they can be listed and toggled early.
    public IReadOnlyList<Mcp> Mcps
    {
        get
        {
            lock (Gate)
            {
                List<Mcp> mcps = [.. Agent.Harness.Mcps.Values];
                if (HasAttached) return mcps;

                foreach (Mcp pending in PlugInRegistry.PanelMcps.Concat(CustomMcpsLocked()))
                    if (!mcps.Any(mcp => string.Equals(mcp.Name, pending.Name, StringComparison.OrdinalIgnoreCase)))
                        mcps.Add(pending);
                return mcps;
            }
        }
    }

    // Under the gate because the panel reads the harness dictionaries from the UI thread.
    private void AttachMcps(Uri mcpUrl)
    {
        lock (Gate)
            AttachMcpsLocked(mcpUrl);
    }

    private void AttachMcpsLocked(Uri mcpUrl)
    {
        if (HasAttached)
        {
            FollowMovedMcpServerLocked(mcpUrl);
            return;
        }

        // Replaces RhinoHarness's router default so the agent drives this document's server, not whichever Rhino the router picks.
        bool disabledBeforeFirstPrompt = Agent.Harness.Mcps.TryGetValue(RouterMcpConfig.ServerName, out Mcp? existing) && existing is { Enabled: false };
        DocumentMcp = new HttpMcp(RouterMcpConfig.ServerName, mcpUrl) { Enabled = !disabledBeforeFirstPrompt };
        Agent.Harness.ReplaceMcp(DocumentMcp);

        foreach (Mcp mcp in PlugInRegistry.PanelMcps)
            Agent.Harness.AddMcp(mcp);

        foreach (Mcp mcp in CustomMcpsLocked())
            Agent.Harness.AddMcp(mcp);

        foreach (ISkill skill in PlugInRegistry.PanelSkills)
            Agent.Harness.AddSkill(skill);

        HasAttached = true;
    }

    // RH-100462: the document's MCP listener keeps its agent route (and its secret) across restarts, but it can
    // move to another port (MCPStart on a new port, or a replacement document that couldn't get the old one)
    // while this runner still points at the old URL. Swap in a document MCP at the new URL, keeping the panel's
    // toggle; a CLI harness puts the MCP config in its launch spec, so its next turn relaunches with --resume.
    // The replaced MCP is disposed with the harness, not here, in case anything still holds it.
    private List<Mcp> RetiredMcps { get; } = [];

    private void FollowMovedMcpServerLocked(Uri mcpUrl)
    {
        if (DocumentMcp is not HttpMcp current || current.Url == mcpUrl)
            return;

        DocumentMcp = new HttpMcp(RouterMcpConfig.ServerName, mcpUrl) { Enabled = current.Enabled };
        Agent.Harness.ReplaceMcp(DocumentMcp);
        RetiredMcps.Add(current);
    }

    // Read from preferences each time so a server added in Settings before the first prompt still attaches, while reused instances keep earlier panel toggles.
    private List<Mcp> CustomMcpsLocked()
    {
        List<Mcp> mcps = [];
        foreach (IMcpDefinition definition in AIInstances.Preferences.CustomMcps)
        {
            if (!Tool.IsCanonicalName(definition.Name)) continue;

            if (!CustomMcpsByDefinition.TryGetValue(definition, out Mcp? mcp))
            {
                mcp = ToMcp(definition);
                CustomMcpsByDefinition[definition] = mcp;
            }
            mcps.Add(mcp);
        }
        return mcps;
    }

    private static Mcp ToMcp(IMcpDefinition definition) => definition switch
    {
        StdioMcpDefinition stdio => new StdioMcp(stdio.Name, stdio.Command, stdio.Args, stdio.Env.ToDictionary(pair => pair.Key, pair => pair.Value)) { Enabled = stdio.Enabled },
        HttpMcpDefinition http => new HttpMcp(http.Name, http.Url, http.Headers.ToDictionary(pair => pair.Key, pair => pair.Value)) { Enabled = http.Enabled },
        _ => throw new ArgumentOutOfRangeException(nameof(definition), definition, "Unknown MCP definition."),
    };

    private static List<IMessageContent> Contents(UserMessage message)
    {
        List<IMessageContent> contents = new(message.Attachments.Count + 1);
        if (message.Text.Length > 0)
            contents.Add(new TextContent(message.Text));

        foreach (Attachment attachment in message.Attachments)
        {
            contents.Add(attachment.Kind switch
            {
                AttachmentKind.Image => new ImageContent(attachment.Data, attachment.MediaType),
                AttachmentKind.TextFile => new TextContent($"```{attachment.Name}\n{Encoding.UTF8.GetString(attachment.Data)}\n```"),
                _ => throw new ArgumentOutOfRangeException(nameof(message), attachment.Kind, null),
            });
        }

        return contents;
    }

    private void PersistTurn()
    {
        try
        {
            ConversationStore.Save(Conversation);
        }
        catch (Exception)
        {
            // A settings hiccup must never fault the turn the user just ran.
        }
    }
}
