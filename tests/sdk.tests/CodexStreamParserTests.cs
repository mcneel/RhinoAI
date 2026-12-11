using System.Text.Json.Nodes;

using Rhino.AI;
using Rhino.AI.Models;
using Rhino.AI.PlugIns;

using static sdk.tests.TestUtils;

namespace sdk.tests;

internal class CodexStreamParserTests
{

    private sealed class Replay
    {
        public CodexStreamParser Parser { get; }

        public Replay()
        {
            Harness harness = new(PlugInToken.Invalid);
            MemoryMcp mcp = new("Test");
            mcp.RegisterTool(new TestTool("repeat", "", [
                new ToolParameter("text", "", ToolArgType.String, true),
                new ToolParameter("count", "", ToolArgType.Integer, true),
                new ToolParameter("separator", "", ToolArgType.String, false),
            ]));
            harness.AddMcp(mcp);

            Parser = new(harness, new Dictionary<string, Mcp> { ["Test"] = mcp });
        }

        public List<ITurn> Run(string recording)
        {
            List<ITurn> turns = [];
            foreach (string line in Lines(recording))
            {
                if (JsonNode.Parse(line) is not JsonObject message) continue;
                if (message["id"] is not null || message["method"]?.GetValue<string>() is not string method) continue;

                turns.AddRange(Parser.Parse(method, message["params"] as JsonObject ?? []));
            }

            return turns;
        }
    }

    private static JsonObject Params(string json) => (JsonObject)JsonNode.Parse(json)!;

    [Test]
    public void PlainReply()
    {
        List<ITurn> all = new Replay().Run("codex-reply.jsonl");
        List<ITurn> turns = all.Where(t => t is not RateLimitTurn).ToList();

        Assert.That(turns.Select(t => t.GetType()), Is.EqualTo(new[] { typeof(TurnStart), typeof(MessageTurn), typeof(UsageTurn), typeof(TurnEnd) }));

        MessageTurn reply = (MessageTurn)turns[1];
        Assert.That(reply.Role, Is.EqualTo(RoleType.Assistant));
        Assert.That(reply.Message, Is.EqualTo("hello from Rhino"));

        UsageTurn usage = (UsageTurn)turns[2];
        Assert.That(usage.InputTokens, Is.EqualTo(8211));
        Assert.That(usage.OutputTokens, Is.EqualTo(7));

        TurnEnd end = (TurnEnd)turns[3];
        Assert.That(end.Reason, Is.EqualTo(StopReason.EndTurn));
        Assert.That(end.TokenCount, Is.Null);

        List<RateLimitTurn> limits = all.OfType<RateLimitTurn>().ToList();
        Assert.That(limits.Select(l => (l.Window, l.Scope, l.UsedPercent, l.LimitReached, l.ResetsAt)), Is.EqualTo(new (TimeSpan?, string?, int?, bool, DateTimeOffset?)[]
        {
            (TimeSpan.FromHours(5), null, 9, false, DateTimeOffset.FromUnixTimeSeconds(1795813573)),
            (TimeSpan.FromDays(7), null, 3, false, DateTimeOffset.FromUnixTimeSeconds(1796350759)),
        }));
    }

    [Test]
    public void FailedAndSucceededToolCalls()
    {
        List<ITurn> turns = new Replay().Run("codex-tools.jsonl").Where(t => t is not UsageTurn and not RateLimitTurn).ToList();

        Assert.That(turns.Select(t => t.GetType()), Is.EqualTo(new[]
        {
            typeof(TurnStart),
            typeof(ThinkingTurn), typeof(ThinkingTurn),
            typeof(ToolTurn), typeof(ToolResultTurn),
            typeof(ToolTurn), typeof(ToolResultTurn),
            typeof(ThinkingTurn),
            typeof(MessageTurn), typeof(TurnEnd),
        }));

        Assert.That(turns[1].Data, Is.EqualTo("**Planning deferred test discovery**"));

        ToolTurn failedCall = (ToolTurn)turns[3];
        Assert.That(failedCall.Id, Is.EqualTo("exec-91638662-d907-4277-a2da-6dfbc101a2fd"));
        Assert.That(failedCall.Name, Is.EqualTo(ToolSchema.WireName("Test", "repeat")));
        Assert.That(failedCall.Args.OfType<ToolInt>().Single().Value, Is.EqualTo(-1), "The declared Integer type should win over JSON's plain number.");

        ToolResultTurn failed = (ToolResultTurn)turns[4];
        Assert.That(failed.Id, Is.EqualTo(failedCall.Id));
        Assert.That(failed.Return.Result, Is.EqualTo(ToolResult.Failure));
        Assert.That(failed.Return.Message, Is.EqualTo("An error occurred invoking 'repeat'."));

        Assert.That(((ToolTurn)turns[5]).Args.OfType<ToolInt>().Single().Value, Is.EqualTo(3));

        ToolResultTurn succeeded = (ToolResultTurn)turns[6];
        Assert.That(succeeded.Return.Result, Is.EqualTo(ToolResult.Success));
        Assert.That(succeeded.Return.Message, Is.EqualTo("ab ab ab"));

        Assert.That(((MessageTurn)turns[8]).Message, Is.EqualTo("ab ab ab"));
        Assert.That(((TurnEnd)turns[9]).Reason, Is.EqualTo(StopReason.EndTurn));
    }

    [Test]
    public void EveryRequestInATurnIsCounted()
    {
        List<UsageTurn> usages = new Replay().Run("codex-tools.jsonl").OfType<UsageTurn>().ToList();

        Assert.That(usages.Select(u => u.InputTokens), Is.EqualTo(new[] { 8244, 10088, 10244 }));
        Assert.That(usages.Select(u => u.OutputTokens), Is.EqualTo(new[] { 70, 130, 32 }));
        Assert.That(usages.Sum(u => u.TokenCount), Is.EqualTo(28808), "The thread total Codex reports with the last request.");
    }

    [Test]
    public void EveryRateLimitUpdateIsReported()
    {
        Replay replay = new();
        const string nearlyUsed = """{"rateLimits":{"primary":{"usedPercent":85,"windowDurationMins":300},"secondary":null,"planType":"plus","rateLimitReachedType":null}}""";

        RateLimitTurn first = (RateLimitTurn)replay.Parser.Parse("account/rateLimits/updated", Params(nearlyUsed)).Single();
        IReadOnlyList<ITurn> second = replay.Parser.Parse("account/rateLimits/updated", Params(nearlyUsed));

        Assert.That(first.Window, Is.EqualTo(TimeSpan.FromHours(5)));
        Assert.That(first.UsedPercent, Is.EqualTo(85));
        Assert.That(first.LimitReached, Is.False);
        Assert.That(first.ResetsAt, Is.Null);
        Assert.That(second, Has.Count.EqualTo(1), "Deciding what to show, and how often, is the panel's job.");
    }

    [Test]
    public void ReachedLimitMarksTheFullestWindow()
    {
        const string reached = """{"rateLimits":{"primary":{"usedPercent":100,"windowDurationMins":300,"resetsAt":1795813573},"secondary":{"usedPercent":40,"windowDurationMins":10080},"rateLimitReachedType":"rate_limit_reached"}}""";

        List<RateLimitTurn> limits = new Replay().Parser.Parse("account/rateLimits/updated", Params(reached)).Cast<RateLimitTurn>().ToList();

        Assert.That(limits.Select(l => l.LimitReached), Is.EqualTo(new[] { true, false }));
        Assert.That(limits[0].ResetsAt, Is.EqualTo(DateTimeOffset.FromUnixTimeSeconds(1795813573)));
    }

    [Test]
    public void ReachedLimitWithoutWindowsIsStillReported()
    {
        const string reached = """{"rateLimits":{"primary":null,"secondary":null,"rateLimitReachedType":"rate_limit_reached"}}""";

        RateLimitTurn limit = (RateLimitTurn)new Replay().Parser.Parse("account/rateLimits/updated", Params(reached)).Single();

        Assert.That(limit.LimitReached, Is.True);
        Assert.That(limit.Window, Is.Null);
    }

    [TestCase("""{"turn":{"status":"interrupted"}}""", StopReason.Cancelled, "")]
    [TestCase("""{"turn":{"status":"failed","error":{"message":"Model overloaded"}}}""", StopReason.Error, "Model overloaded")]
    [TestCase("""{"turn":{"status":"failed"}}""", StopReason.Error, "Codex turn failed.")]
    public void TurnCompletedCarriesItsStatus(string parameters, StopReason reason, string message)
    {
        TurnEnd end = (TurnEnd)new Replay().Parser.Parse("turn/completed", Params(parameters)).Single();

        Assert.That(end.Reason, Is.EqualTo(reason));
        Assert.That(end.Data, Is.EqualTo(message));
    }

    public static IReadOnlyList<string> Lines(string name)
        => File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Recordings", name));

}
