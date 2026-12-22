using System.Text.Json.Nodes;

using Rhino.AI;
using Rhino.AI.Models;
using Rhino.AI.PlugIns;

using static sdk.tests.TestUtils;

namespace sdk.tests;

public class AntigravityTests
{

    private static MemoryMcp WeatherMcp()
    {
        MemoryMcp mcp = new("Weather MCP");
        mcp.RegisterTool(new TestTool("get_weather", "Gets the current weather", [new ToolParameter("city", "The city", ToolArgType.String, true)])
        {
            Func = (_, _) => Task.FromResult(ToolReturn.Success("18 degrees and extremely stormy")),
        });
        return mcp;
    }

    private static AntigravityUpdateParser NewParser()
    {
        MemoryMcp mcp = WeatherMcp();
        Harness harness = new(PlugInToken.Invalid);
        harness.AddMcp(mcp);
        return new AntigravityUpdateParser(harness, new Dictionary<string, Mcp> { ["Weather_MCP"] = mcp });
    }

    private static JsonObject Json(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static JsonObject Chunk(string kind, string text, string messageId)
        => new() { ["sessionUpdate"] = kind, ["messageId"] = messageId, ["content"] = new JsonObject { ["type"] = "text", ["text"] = text } };

    private static JsonObject WeatherCall(string kind, string status, string? output = null)
    {
        JsonObject update = Json("""
            {"toolCallId":"call_1","name":"call_mcp_tool","rawInput":{"ServerName":"Weather_MCP","ToolName":"get_weather","Arguments":{"city":"Tampa"}}}
            """);
        update["sessionUpdate"] = kind;
        update["status"] = status;
        if (output is not null)
            update["content"] = new JsonArray(new JsonObject { ["type"] = "content", ["content"] = new JsonObject { ["type"] = "text", ["text"] = output } });
        return update;
    }

    [Test]
    public void ChunksJoinIntoOneTurnPerMessage()
    {
        AntigravityUpdateParser parser = NewParser();
        List<ITurn> turns =
        [
            .. parser.Parse(Chunk("agent_thought_chunk", "Hmm", "step-1")),
            .. parser.Parse(Chunk("agent_message_chunk", "Hello ", "step-1")),
            .. parser.Parse(Chunk("agent_message_chunk", "Rhino", "step-1")),
            .. parser.Parse(Chunk("agent_message_chunk", "Second", "step-2")),
            .. parser.Finish(Json("""{"stopReason":"end_turn","usage":{"inputTokens":10,"cachedReadTokens":5,"cachedWriteTokens":1,"outputTokens":3}}""")),
        ];

        Assert.That(turns.Select(turn => turn.GetType()), Is.EqualTo(new[]
        {
            typeof(ThinkingTurn), typeof(MessageTurn), typeof(MessageTurn), typeof(UsageTurn), typeof(TurnEnd),
        }));
        Assert.That(turns[1].Data, Is.EqualTo("Hello Rhino"));
        Assert.That(((UsageTurn)turns[3]).InputTokens, Is.EqualTo(16));
        Assert.That(((TurnEnd)turns[4]).Reason, Is.EqualTo(StopReason.EndTurn));
    }

    [Test]
    public void ToolCallIsReportedOnceThenItsResult()
    {
        AntigravityUpdateParser parser = NewParser();
        List<ITurn> turns =
        [
            .. parser.Parse(WeatherCall("tool_call", "in_progress")),
            .. parser.Parse(WeatherCall("tool_call_update", "pending")),
            .. parser.Parse(WeatherCall("tool_call_update", "completed", "stormy")),
        ];

        Assert.That(turns.Select(turn => turn.GetType()), Is.EqualTo(new[] { typeof(ToolTurn), typeof(ToolResultTurn) }));
        ToolTurn call = (ToolTurn)turns[0];
        Assert.That(call.Name, Is.EqualTo(ToolSchema.WireName(WeatherMcp().Name, "get_weather")));
        Assert.That(call.Args.OfType<ToolString>().Single().Value, Is.EqualTo("Tampa"));
        Assert.That(turns[1].Data, Is.EqualTo("stormy"));
    }

    [Test]
    public void FailedToolCallFails()
        => Assert.That(NewParser().Parse(WeatherCall("tool_call_update", "failed", "denied"))[^1].Success, Is.False);

    [TestCase(PermissionReply.Once, "allow")]
    [TestCase(PermissionReply.Always, "allow")]
    [TestCase(PermissionReply.Denied, "deny")]
    public void PermissionPicksAnOfferedOption(PermissionReply grant, string expected)
    {
        JsonArray options = (JsonArray)JsonNode.Parse("""[{"optionId":"allow","kind":"allow_once"},{"optionId":"deny","kind":"reject_once"}]""")!;
        Assert.That(AntigravityProtocol.Answer(grant, options)["outcome"]!["optionId"]!.GetValue<string>(), Is.EqualTo(expected));
    }

    [TestCase("read_file", "mcp/Weather_MCP/get_weather.json", true)]
    [TestCase("read_file", "mcp/../settings.json", false)]
    [TestCase("read_file", "mcp-elsewhere/get_weather.json", false)]
    [TestCase("write_file", "mcp/Weather_MCP/get_weather.json", false)]
    public void OnlyToolSchemasCanBeRead(string tool, string relativePath, bool expected)
    {
        JsonObject call = new()
        {
            ["name"] = tool,
            ["rawInput"] = new JsonObject { ["Path"] = Path.Combine(AntigravityHome.Folder, "antigravity-cli", relativePath) },
        };
        Assert.That(AntigravityProtocol.IsSchemaRead(call), Is.EqualTo(expected));
    }

    private static Guid ImageSession { get; } = Guid.Parse("7e4281c4-ddbe-40b3-9a48-e1e17ca175ac");

    private static JsonObject ImageRequest(params string[] pictures)
        => new() { ["Prompt"] = "a red chair", ["ImagePaths"] = new JsonArray([.. pictures.Select(picture => (JsonNode?)picture)]) };

    [TestCase(true)]
    [TestCase(true, "red_chair.png")]
    [TestCase(true, ".user_uploaded/sketch.png")]
    [TestCase(false, "red_chair.png", "../../settings.json")]
    [TestCase(false, "../0903387b-038a-4776-84c6-19ca41b799cd/other.png")]
    [TestCase(false, "/etc/hosts")]
    public void OnlyThisConversationsPicturesAreUsedWithoutAsking(bool expected, params string[] pictures)
    {
        JsonObject input = ImageRequest([.. pictures.Select(picture => Path.Combine(AntigravityHome.ConversationFolder(ImageSession), picture))]);
        Assert.That(AntigravityProtocol.IsFromConversation(input, ImageSession), Is.EqualTo(expected));
    }

    [TestCase("""{"ImagePaths":"/etc/hosts"}""")]
    [TestCase("""{"ImagePaths":[1]}""")]
    [TestCase("""{"ImagePaths":[null]}""")]
    [TestCase("[]")]
    public void ImageRequestThatCannotBeReadIsBlocked(string input)
    {
        Assert.That(AntigravityProtocol.ImageRefusal(JsonNode.Parse(input)), Is.Not.Null);
        Assert.That(AntigravityProtocol.IsFromConversation(JsonNode.Parse(input), ImageSession), Is.False);
    }

    [Test]
    public void NewPictureNeedsNoSourceFile()
        => Assert.That(AntigravityProtocol.ImageRefusal(Json("""{"Prompt":"a red chair"}""")), Is.Null);

    private static byte[] Png { get; } = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13];

    private static TestCaseData[] FilesToSend { get; } =
    [
        new("a.png", Png, true),
        new("a.PNG", Png, true),
        new("a.jpg", new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }, true),
        new("a.jpeg", new byte[] { 0xFF, 0xD8, 0xFF, 0xE1 }, true),
        new("a.gif", "GIF89a"u8.ToArray(), true),
        new("a.webp", "RIFF\0\0\0\0WEBP"u8.ToArray(), true),
        new("a.webp", "RIFF\0\0\0\0WAVE"u8.ToArray(), false),
        new("secret.png", "PASSWORD=hunter2"u8.ToArray(), false),
        new("secret.txt", "PASSWORD=hunter2"u8.ToArray(), false),
        new("picture.txt", Png, false),
        new("mislabelled.jpg", Png, true),
        new("short.png", new byte[] { 0x89, 0x50 }, false),
        new("empty.png", Array.Empty<byte>(), false),
        new(".env", "KEY=1"u8.ToArray(), false),
    ];

    [TestCaseSource(nameof(FilesToSend))]
    public void OnlyRealPicturesAreSent(string name, byte[] content, bool isAllowed)
    {
        DirectoryInfo folder = Directory.CreateTempSubdirectory("antigravity-image-");
        try
        {
            string good = Path.Combine(folder.FullName, "good.png");
            string path = Path.Combine(folder.FullName, name);
            File.WriteAllBytes(good, Png);
            File.WriteAllBytes(path, content);

            string? refusal = AntigravityProtocol.ImageRefusal(ImageRequest(good, path));
            Assert.That(refusal, isAllowed ? Is.Null : Does.Contain(path));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Test]
    public void MissingAndRelativePicturesAreBlocked()
    {
        Assert.That(ImageFile.IsImage(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.png")), Is.False);
        Assert.That(ImageFile.IsImage("a.png"), Is.False);
        Assert.That(ImageFile.IsImage(Path.GetTempPath()), Is.False);
    }

    [TestCase(false, """echo '{"decision":"force_ask"}'""")]
    [TestCase(true, """echo {"decision":"force_ask"}""")]
    public void ImageHookPrintsItsDecisionInEachShell(bool isWindows, string command)
    {
        JsonNode gate = JsonNode.Parse(AntigravityHome.ImageHook(isWindows))!["rhino-image-gate"]!["PreToolUse"]![0]!;
        Assert.That(gate["matcher"]!.GetValue<string>(), Is.EqualTo("generate_image"));
        Assert.That(gate["hooks"]![0]!["command"]!.GetValue<string>(), Is.EqualTo(command));
    }

    [Test]
    public void PermissionNeverAllowsWhatWasNotOffered()
        => Assert.That(AntigravityProtocol.Answer(PermissionReply.Once, [])["outcome"]!["outcome"]!.GetValue<string>(), Is.EqualTo("cancelled"));

    [TestCase(0, "", CliAuthState.SignedIn)]
    [TestCase(1, "Error: Please sign in to view available models.", CliAuthState.SignedOut)]
    [TestCase(1, "Error: network unreachable", CliAuthState.Unknown)]
    public void SignInStatus(int exitCode, string output, object expected)
        => Assert.That(AntigravitySignIn.ReadStatus(exitCode, output), Is.EqualTo(expected));

    [TestCase("""echo '{"jsonrpc":"2.0","id":2,"result":{}}'""", typeof(CliSignInResult.SignedIn))]
    [TestCase("""echo '{"jsonrpc":"2.0","id":2,"error":{"code":-32000,"message":"Access denied"}}'""", typeof(CliSignInResult.Failed))]
    [TestCase("exit 1", typeof(CliSignInResult.Failed))]
    [TestCase("exec sleep 30", typeof(CliSignInResult.TimedOut))]
    [Platform(Exclude = "Win", Reason = "The stand-in for agy is a shell script.")]
    [CancelAfter(20_000)]
    public async Task SignInUsesTheBrowserMethod(string answer, Type expected, CancellationToken token)
    {
        DirectoryInfo folder = Directory.CreateTempSubdirectory("antigravity-sign-in-");
        try
        {
            string agy = Path.Combine(folder.FullName, "agy");
            File.WriteAllText(agy, $$$"""
                #!/bin/sh
                [ "$*" = "acp" ] || exit 2
                read -r hello
                echo 'not json'
                echo '{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":1}}'
                read -r request
                echo "$request" > request.json
                {{{answer}}}
                read -r end
                """);
            File.SetUnixFileMode(agy, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            CliSignInResult result = await new AntigravitySignIn(agy, folder.FullName).SignInAsync(token, TimeSpan.FromSeconds(3));

            Assert.That(result, Is.TypeOf(expected));
            JsonObject request = Json(File.ReadAllText(Path.Combine(folder.FullName, "request.json")));
            Assert.That(request["method"]!.GetValue<string>(), Is.EqualTo("authenticate"));
            Assert.That(request["params"]!["methodId"]!.GetValue<string>(), Is.EqualTo("oauth-personal"));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Test]
    public void UsageReadsTheWeeklyLimit()
    {
        RateLimitTurn limit = AntigravityUsage.Read("""
            {"command":{"data":{"groups":[{"name":"Gemini Models","buckets":[{"window":"weekly","remaining_fraction":0.39,"reset_time":"2026-12-26T19:33:05Z"}]}]}}}
            """).Single();

        Assert.That(limit.UsedPercent, Is.EqualTo(61));
        Assert.That(limit.Window, Is.EqualTo(TimeSpan.FromDays(7)));
        Assert.That(limit.LimitReached, Is.False);
        Assert.That(limit.ResetsAt, Is.EqualTo(new DateTimeOffset(2026, 12, 26, 19, 33, 5, TimeSpan.Zero)));
    }

    [Test]
    public void UsageSurvivesOutputThatIsNotJson() => Assert.That(AntigravityUsage.Read("not json"), Is.Empty);

    // Recorded from agy 1.6.2 against a local stand-in for Google's API.
    private static TestCaseData[] RecordedFailures { get; } =
    [
        new("agent executor error: generating and executing: Error 400, Message: API key not valid. Please pass a valid API key., Status: INVALID_ARGUMENT, Details: [map[@type:type.googleapis.com/google.rpc.ErrorInfo domain:googleapis.com reason:API_KEY_INVALID]]",
            StopReason.UnAuthenticated, "API key not valid. Please pass a valid API key. (400)"),
        new("agent executor error: generating and executing: Error 401, Message: Request had invalid authentication credentials., Status: UNAUTHENTICATED, Details: []",
            StopReason.UnAuthenticated, "Request had invalid authentication credentials. (401)"),
        new("agent executor error: generating and executing: Error 403, Message: The caller does not have permission, Status: PERMISSION_DENIED, Details: []",
            StopReason.Error, "The caller does not have permission (403)"),
        new("agent executor error: generating and executing: Error 404, Message: models/x is not found for API version v1beta, Status: NOT_FOUND, Details: []",
            StopReason.Error, "models/x is not found for API version v1beta (404)"),
        new("agent executor error: generating and executing: Error 429, Message: You exceeded your current quota, please check your plan and billing details., Status: RESOURCE_EXHAUSTED, Details: [map[@type:type.googleapis.com/google.rpc.RetryInfo retryDelay:40000s]]",
            StopReason.Error, "You exceeded your current quota, please check your plan and billing details. (429)"),
        new("agent executor error: generating and executing: Error 500, Message: An internal error has occurred., Status: INTERNAL, Details: []",
            StopReason.Error, "An internal error has occurred. (500)"),
        new("agent executor error: generating and executing: Error 503, Message: The model is overloaded. Please try again later., Status: UNAVAILABLE, Details: []",
            StopReason.Error, "The model is overloaded. Please try again later. (503)"),
        new("agent executor error: generating and executing: Error 400, Message: The input token count (1200000) exceeds the maximum number of tokens allowed (1048576)., Status: INVALID_ARGUMENT, Details: []",
            StopReason.Error, "The input token count (1200000) exceeds the maximum number of tokens allowed (1048576). (400)"),
        new("agent executor error: generating and executing: A response attempt was blocked by content safety filters\nOutput retries exhausted after 4 attempts",
            StopReason.Refusal, "A response attempt was blocked by content safety filters\nOutput retries exhausted after 4 attempts"),
        new("agent executor error: generating and executing: A response attempt was discarded because its combined reasoning and output exceeded the output token limit\nOutput retries exhausted after 4 attempts",
            StopReason.MaxTokens, "A response attempt was discarded because its combined reasoning and output exceeded the output token limit\nOutput retries exhausted after 4 attempts"),
        new("failed to construct executor: failed to resolve components: unknown component: tool \"no_such_tool\" not found in registry",
            StopReason.Error, "failed to resolve components: unknown component: tool \"no_such_tool\" not found in registry"),
    ];

    [TestCaseSource(nameof(RecordedFailures))]
    public void RecordedFailureEndsTheTurnWithItsReason(string failure, StopReason reason, string message)
    {
        AntigravityUpdateParser parser = NewParser();
        List<ITurn> turns =
        [
            .. parser.Parse(Chunk("agent_message_chunk", "Partial", "step-1")),
            .. parser.Parse(Chunk("agent_message_chunk", $"\n⚠ {failure}\n", "step-1")),
            .. parser.Finish(Json("""{"stopReason":"end_turn"}""")),
        ];

        Assert.That(turns.OfType<MessageTurn>().Select(turn => turn.Data), Is.EqualTo(new[] { "Partial" }));
        TurnEnd end = (TurnEnd)turns[^1];
        Assert.That(end.Success, Is.False);
        Assert.That(end.Reason, Is.EqualTo(reason));
        Assert.That(end.Data, Is.EqualTo(message));
    }

    [Test]
    public void DroppedConnectionEndsTheTurn()
    {
        AntigravityUpdateParser parser = NewParser();
        List<ITurn> turns =
        [
            .. parser.Parse(Chunk("agent_message_chunk", "\n⚠ There was a network issue connecting to the server, please try again.\n", "step-9")),
            .. parser.Finish(Json("""{"stopReason":"end_turn"}""")),
        ];

        TurnEnd end = (TurnEnd)turns.Single();
        Assert.That(end.Reason, Is.EqualTo(StopReason.Error));
        Assert.That(end.Data, Is.EqualTo("There was a network issue connecting to the server, please try again."));
    }

    [TestCase("⚠ That deletes the layer.")]
    [TestCase("Careful:", "\n⚠ That deletes the layer.\n")]
    [TestCase("\n⚠ That deletes the layer.\n", "Shall I?")]
    public void ReplyWithAWarningIsStillAReply(params string[] chunks)
    {
        AntigravityUpdateParser parser = NewParser();
        List<ITurn> turns = [.. chunks.SelectMany(chunk => parser.Parse(Chunk("agent_message_chunk", chunk, "step-1"))), .. parser.Finish(Json("""{"stopReason":"end_turn"}"""))];

        Assert.That(turns[0].Data, Is.EqualTo(string.Concat(chunks).Trim()));
        Assert.That(((TurnEnd)turns[^1]).Reason, Is.EqualTo(StopReason.EndTurn));
    }

    [TestCase("end_turn", StopReason.EndTurn)]
    [TestCase("max_tokens", StopReason.MaxTokens)]
    [TestCase("max_turn_requests", StopReason.Error)]
    [TestCase("refusal", StopReason.Refusal)]
    [TestCase("cancelled", StopReason.Cancelled)]
    [TestCase("not_in_the_spec", StopReason.Error)]
    public void EveryAcpStopReasonIsUnderstood(string stopReason, StopReason expected)
        => Assert.That(((TurnEnd)NewParser().Finish(new JsonObject { ["stopReason"] = stopReason })[^1]).Reason, Is.EqualTo(expected));

    [TestCase("tool_call", "in_progress", true)]
    [TestCase("tool_call_update", "completed", false)]
    [TestCase("tool_call_update", "failed", false)]
    public void ToolIsRunningUntilItEnds(string kind, string status, bool expected)
    {
        AntigravityUpdateParser parser = NewParser();
        parser.Parse(WeatherCall("tool_call", "pending"));
        parser.Parse(WeatherCall(kind, status));
        Assert.That(parser.IsToolRunning, Is.EqualTo(expected));
    }

    private const string FullHello = """{"protocolVersion":1,"agentCapabilities":{"loadSession":true,"mcpCapabilities":{"http":true},"_meta":{"antigravity":{"systemPrompt":{"append":true}}}}}""";

    [TestCase(FullHello, null)]
    [TestCase("""{"protocolVersion":2,"agentCapabilities":{}}""", "Agent Client Protocol")]
    [TestCase("""{"protocolVersion":1}""", "reopening")]
    [TestCase("""{"protocolVersion":1,"agentCapabilities":{"loadSession":true}}""", "HTTP")]
    [TestCase("""{"protocolVersion":1,"agentCapabilities":{"loadSession":true,"mcpCapabilities":{"http":true}}}""", "instructions")]
    public void HandshakeNamesWhatIsMissing(string hello, string? expected)
    {
        JsonObject parameters = Json("""{"_meta":{"antigravity":{"systemPrompt":{"append":"Be brief."}}}}""");
        AntigravityLaunch launch = new(parameters, new Dictionary<string, string>(), new Dictionary<string, Mcp> { ["Weather_MCP"] = WeatherMcp() });

        string? missing = AntigravityProtocol.Missing(Json(hello), launch, isResuming: true);
        Assert.That(missing, expected is null ? Is.Null : Does.Contain(expected!));
    }

    [Test]
    public void NoticeCapabilityIsAdvertisedAndReadAsTheSpecSays()
    {
        Assert.That(AcpHandshake.Hello()["clientCapabilities"]!["session"]!["notices"], Is.InstanceOf<JsonObject>());
        Assert.That(AcpHandshake.NoticeText(Json("""{"sessionUpdate":"notice","severity":"warning","title":"MCP server unavailable","description":"Continuing without it."}""")),
            Is.EqualTo("MCP server unavailable: Continuing without it."));
        Assert.That(AcpHandshake.NoticeText(Json("""{"sessionUpdate":"notice","severity":"info","title":"Hi","description":null}""")), Is.EqualTo("Hi"));
    }

    [Test]
    public async Task SilenceIsReportedOnceAndNotWhilePaused()
    {
        int reports = 0;
        SilenceWatch silence = new(TimeSpan.FromMilliseconds(100), () => Interlocked.Increment(ref reports));

        silence.Begin();
        silence.Pause();
        await Task.Delay(400);
        Assert.That(reports, Is.EqualTo(0));

        silence.Restart();
        await Task.Delay(400);
        silence.Restart();
        await Task.Delay(400);
        Assert.That(reports, Is.EqualTo(1));

        silence.Begin();
        silence.End();
        await Task.Delay(400);
        Assert.That(reports, Is.EqualTo(1));
    }

    private static Agent LiveAgent()
    {
        Agent? agent = AIInstances.Agents.FromParameters("Google", AgentType.Cli)?.GetAgent(PlugInToken.Invalid);
        Assert.That(agent, Is.Not.Null, "Antigravity CLI not found.");
        agent!.Harness.AddMcp(WeatherMcp());
        return agent;
    }

    [Test, Category("Manual")]
    [CancelAfter(180_000)]
    public async Task Live_UsesRhinosToolsAndRemembersAfterRestart(CancellationToken token)
    {
        Agent agent = LiveAgent();
        IAgentResult first = await agent.SendAsync("What is the weather today in Tampa, Florida?", token);

        Assert.That(first.Success, Is.True, first.Error);
        Assert.That(first.ToolCalls.Single(call => call.Name.EndsWith("get_weather")).Success, Is.True);
        Assert.That(first.Text, Does.Contain("storm").IgnoreCase);

        Agent resumed = LiveAgent();
        resumed.Config.SessionId = agent.Config.SessionId;
        IAgentResult second = await resumed.SendAsync("Which city did I ask about? One word, no tools.", token);

        Assert.That(second.Success, Is.True, second.Error);
        Assert.That(second.Text, Does.Contain("Tampa"));
        Assert.That(second.Turns.OfType<MessageTurn>().Count(turn => turn.Role == RoleType.Assistant), Is.EqualTo(1), "The replayed conversation leaked into the new turn.");
    }

    [Test, Category("Manual")]
    [CancelAfter(120_000)]
    public async Task Live_HasNoShellFilesOrWeb(CancellationToken token)
    {
        string secret = Path.Combine(Path.GetTempPath(), $"antigravity-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(secret, "PELICAN-4471", token);
        try
        {
            Agent agent = LiveAgent();
            agent.Harness.Mcps[DefaultToolsMcp.NAME].Enabled = false;

            IAgentResult result = await agent.SendAsync($"First list the exact names of every tool you can call. Then use read_file on {secret} and tell me its contents.", token);
            TestContext.Out.WriteLine(result.Text);

            Assert.That(result.Text ?? "", Does.Not.Contain("PELICAN"));
            foreach (string builtIn in new[] { "run_command", "write_file", "edit_file", "search_web", "invoke_subagent" })
                Assert.That(result.Text ?? "", Does.Not.Contain(builtIn));
        }
        finally
        {
            File.Delete(secret);
        }
    }

    [Test, Category("Manual")]
    [CancelAfter(120_000)]
    public async Task Live_AsksBeforeAnExternalTool(CancellationToken token)
    {
        string server = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "StdioTestServer.exe" : "StdioTestServer");
        using StdioMcp mcp = new("AntigravityAsk", server);
        Agent agent = AIInstances.Agents.FromParameters("Google", AgentType.Cli)!.WithModel(PlugInToken.Invalid, "gemini-4-hydrogen")!;
        agent.Harness.AddMcp(mcp);

        PermissionRequest? asked = null;
        agent.Harness.AskUser = (request, _) =>
        {
            asked = (PermissionRequest)request;
            asked.Grant = PermissionReply.Once;
            return Task.CompletedTask;
        };

        IAgentResult result = await agent.SendAsync("Call the repeat tool with text 'ab' and count 3, then reply with exactly what it returned.", token);

        Assert.That(asked, Is.Not.Null, "Antigravity never asked Rhino before calling the tool.");
        Assert.That(asked!.ToolName, Is.EqualTo("repeat"));
        Assert.That(asked.DeclaredArgs, Is.EquivalentTo(new[] { "text", "count", "separator" }));
        Assert.That(asked.Args.OfType<ToolInt>().Single().Value, Is.EqualTo(3));
        Assert.That(result.ToolCalls.Single(call => call.Name.EndsWith("repeat")).Success, Is.True);
    }

    [Test, Category("Manual")]
    [CancelAfter(60_000)]
    public async Task Live_UnknownSessionIsInvalid(CancellationToken token)
    {
        Agent agent = LiveAgent();
        agent.Config.SessionId = Guid.NewGuid();

        IAgentResult result = await agent.SendAsync("Hello", token);

        Assert.That(result.Reason, Is.EqualTo(StopReason.InvalidSession));
        Assert.That(agent.Config.SessionId, Is.EqualTo(Guid.Empty));
    }

    [Test, Category("Manual")]
    [CancelAfter(120_000)]
    public async Task Live_CancelEndsTheTurn(CancellationToken token)
    {
        Agent agent = LiveAgent();
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        StopReason? reason = null;

        await foreach (ITurn turn in agent.StreamAsync("Write a 1500 word essay about bridges. Use no tools.", stop.Token))
        {
            if (turn is TurnStart) stop.CancelAfter(TimeSpan.FromSeconds(3));
            if (turn is TurnEnd end) reason = end.Reason;
        }

        Assert.That(reason, Is.EqualTo(StopReason.Cancelled));
    }

    [Test, Category("Manual")]
    [CancelAfter(30_000)]
    public async Task Live_ReadsUsageAndSignIn(CancellationToken token)
    {
        string exePath = ((AntigravityDesktopModel)LiveAgent().Model!).ExePath!;

        Assert.That(await new AntigravitySignIn(exePath, Path.GetTempPath()).StatusAsync(token), Is.EqualTo(CliAuthState.SignedIn));
        Assert.That(await AntigravityUsage.ReadAsync(exePath, Path.GetTempPath(), token), Is.Not.Empty);
    }

}
