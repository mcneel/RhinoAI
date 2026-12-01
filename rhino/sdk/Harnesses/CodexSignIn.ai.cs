using System;
using System.IO;
using System.Threading;
using System.Diagnostics;
using System.Text.Json;
using System.ComponentModel;
using System.Threading.Tasks;
using System.Text.Json.Nodes;

namespace Rhino.AI;

internal sealed class CodexSignIn(string exePath, string workingDirectory, string? codexHome, Func<string, bool>? openBrowser = null) : ICliSignIn
{
    public static TimeSpan StatusLimit { get; } = TimeSpan.FromSeconds(20);

    public static TimeSpan SignInLimit { get; } = TimeSpan.FromMinutes(10);

    private const long InitializeId = 1;
    private const long AccountId = 2;

    private string ExePath { get; } = exePath;

    private string WorkingDirectory { get; } = workingDirectory;

    private string? CodexHome { get; } = codexHome;

    private Func<string, bool> OpenBrowser { get; } = openBrowser ?? OpenInDefaultBrowser;

    public string? TerminalCommand => CodexHome is null ? "codex login" : null;

    public async Task<CliAuthState> StatusAsync(CancellationToken token, TimeSpan? limit = null)
    {
        using Process codex = CodexHarness.NewAppServer(ExePath, WorkingDirectory, CodexHome);
        if (!SignInProcess.TryStart(codex)) return CliAuthState.Unknown;

        Task<string> errors = codex.StandardError.ReadToEndAsync();

        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(limit ?? StatusLimit);
        using CancellationTokenRegistration stop = deadline.Token.Register(() => SignInProcess.Kill(codex));

        try
        {
            if (!await InitializeAsync(codex).ConfigureAwait(false)) return CliAuthState.Unknown;

            JsonObject? reply = await CallAsync(codex, AccountId, "account/read", new JsonObject()).ConfigureAwait(false);
            return ReadAccount(reply?["result"]);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            return CliAuthState.Unknown;
        }
        finally
        {
            SignInProcess.Kill(codex);
        }
    }

    public async Task<CliSignInResult> SignInAsync(CancellationToken token, TimeSpan? limit = null)
    {
        using Process codex = CodexHarness.NewAppServer(ExePath, WorkingDirectory, CodexHome);
        if (!SignInProcess.TryStart(codex)) return new CliSignInResult.CouldNotStart();

        Task<string> errors = codex.StandardError.ReadToEndAsync();

        TimeSpan signInLimit = limit ?? SignInLimit;
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(signInLimit);
        using CancellationTokenRegistration stop = deadline.Token.Register(() => SignInProcess.Kill(codex));

        CliSignInResult? result;
        try
        {
            result = await SignInOverRpcAsync(codex).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            result = null;
        }
        finally
        {
            SignInProcess.Kill(codex);
        }

        if (result is not null) return result;

        if (deadline.IsCancellationRequested)
        {
            return token.IsCancellationRequested
                ? new CliSignInResult.Cancelled()
                : new CliSignInResult.TimedOut(signInLimit);
        }

        using CancellationTokenSource grace = new(TimeSpan.FromSeconds(2));
        string? stderr = await SignInProcess.ReadBeforeDeadlineAsync(errors, grace.Token).ConfigureAwait(false);
        return new CliSignInResult.Failed(stderr is null ? null : SignInProcess.ReadReason(stderr, prefix: null));
    }

    internal static CliAuthState ReadAccount(JsonNode? result)
    {
        if (result is not JsonObject fields) return CliAuthState.Unknown;
        if (fields["account"] is JsonObject) return CliAuthState.SignedIn;

        bool? requiresOpenaiAuth = Flag(fields["requiresOpenaiAuth"]);
        if (requiresOpenaiAuth == false) return CliAuthState.SignedIn;
        if (requiresOpenaiAuth == true && fields["account"] is null) return CliAuthState.SignedOut;
        return CliAuthState.Unknown;
    }

    private async Task<CliSignInResult?> SignInOverRpcAsync(Process codex)
    {
        if (!await InitializeAsync(codex).ConfigureAwait(false)) return null;

        JsonObject? started = await CallAsync(codex, AccountId, "account/login/start", new JsonObject { ["type"] = "chatgpt" }).ConfigureAwait(false);
        if (started is null) return null;
        if (started["error"] is JsonNode error) return new CliSignInResult.Failed(Text(error["message"]) ?? error.ToJsonString());
        if (Text(started["result"]?["authUrl"]) is not string url) return new CliSignInResult.Failed(null);

        if (!OpenBrowser(url)) return new CliSignInResult.CouldNotOpenBrowser();

        JsonObject? completed = await NextAsync(codex, message => Text(message["method"]) == "account/login/completed").ConfigureAwait(false);
        if (completed is null) return null;

        JsonNode? outcome = completed["params"];
        return Flag(outcome?["success"]) == true
            ? new CliSignInResult.SignedIn()
            : new CliSignInResult.Failed(Text(outcome?["error"]));
    }

    private static async Task<bool> InitializeAsync(Process codex)
    {
        JsonObject? reply = await CallAsync(codex, InitializeId, "initialize", new JsonObject { ["clientInfo"] = CodexHarness.ClientInfo() }).ConfigureAwait(false);
        if (reply is null || reply["error"] is not null) return false;

        await SendAsync(codex, new JsonObject { ["method"] = "initialized" }).ConfigureAwait(false);
        return true;
    }

    private static async Task<JsonObject?> CallAsync(Process codex, long id, string method, JsonObject parameters)
    {
        await SendAsync(codex, new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters }).ConfigureAwait(false);
        return await NextAsync(codex, message => message["method"] is null && message["id"] is JsonValue reply && reply.TryGetValue(out long replyId) && replyId == id).ConfigureAwait(false);
    }

    private static async Task<JsonObject?> NextAsync(Process codex, Func<JsonObject, bool> isWanted)
    {
        string? line;
        while ((line = await codex.StandardOutput.ReadLineAsync().ConfigureAwait(false)) is not null)
        {
            if (Parse(line) is not JsonObject message) continue;

            if (message["id"] is JsonNode requestId && message["method"] is not null)
            {
                await SendAsync(codex, new JsonObject
                {
                    ["id"] = requestId.DeepClone(),
                    ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Rhino is only signing in." },
                }).ConfigureAwait(false);
                continue;
            }

            if (isWanted(message)) return message;
        }

        return null;
    }

    private static async Task SendAsync(Process codex, JsonObject message)
    {
        await codex.StandardInput.WriteLineAsync(message.ToJsonString()).ConfigureAwait(false);
        await codex.StandardInput.FlushAsync().ConfigureAwait(false);
    }

    private static JsonNode? Parse(string line)
    {
        try
        {
            return JsonNode.Parse(line);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    private static bool? Flag(JsonNode? node) => node is JsonValue value && value.TryGetValue(out bool flag) ? flag : null;

    private static bool OpenInDefaultBrowser(string url)
    {
        try
        {
            using Process? browser = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            return false;
        }
    }
}
