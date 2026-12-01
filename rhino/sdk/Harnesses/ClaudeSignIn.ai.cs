using System;
using System.Threading;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Tasks;
using System.Text.Json.Nodes;

namespace Rhino.AI;

internal sealed class ClaudeSignIn(string exePath, string workingDirectory) : ICliSignIn
{
    public static TimeSpan StatusLimit { get; } = TimeSpan.FromSeconds(10);

    public static TimeSpan SignInLimit { get; } = TimeSpan.FromMinutes(5);

    private const string FailurePrefix = "Couldn't log in:";

    private string ExePath { get; } = exePath;

    private string WorkingDirectory { get; } = workingDirectory;

    public string? TerminalCommand => "claude auth login";

    public async Task<CliAuthState> StatusAsync(CancellationToken token, TimeSpan? limit = null)
    {
        using Process claude = ClaudeHarness.NewProcess(ExePath, WorkingDirectory);
        claude.StartInfo.AddArgument("auth");
        claude.StartInfo.AddArgument("status");
        claude.StartInfo.AddArgument("--json");

        if (!SignInProcess.TryStart(claude)) return CliAuthState.Unknown;
        claude.StandardInput.Close();

        Task<string> output = claude.StandardOutput.ReadToEndAsync();
        Task<string> errors = claude.StandardError.ReadToEndAsync();

        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(limit ?? StatusLimit);

        if (!await SignInProcess.ExitedAsync(claude, deadline.Token).ConfigureAwait(false)) return CliAuthState.Unknown;

        return await SignInProcess.ReadBeforeDeadlineAsync(output, deadline.Token).ConfigureAwait(false) is string json
            ? ReadStatus(json)
            : CliAuthState.Unknown;
    }

    public async Task<CliSignInResult> SignInAsync(CancellationToken token, TimeSpan? limit = null)
    {
        using Process claude = ClaudeHarness.NewProcess(ExePath, WorkingDirectory);
        claude.StartInfo.AddArgument("auth");
        claude.StartInfo.AddArgument("login");
        claude.StartInfo.AddArgument("--claudeai");

        if (!SignInProcess.TryStart(claude)) return new CliSignInResult.CouldNotStart();

        // Piped EOF leaves the CLI waiting for the browser it opened, where an open pipe would also leave "Paste code here" waiting for a code nobody can type.
        claude.StandardInput.Close();

        Task<string> output = claude.StandardOutput.ReadToEndAsync();
        Task<string> errors = claude.StandardError.ReadToEndAsync();

        TimeSpan signInLimit = limit ?? SignInLimit;
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(signInLimit);

        if (!await SignInProcess.ExitedAsync(claude, deadline.Token).ConfigureAwait(false))
        {
            return token.IsCancellationRequested
                ? new CliSignInResult.Cancelled()
                : new CliSignInResult.TimedOut(signInLimit);
        }

        if (claude.ExitCode == 0) return new CliSignInResult.SignedIn();

        string? stderr = await SignInProcess.ReadBeforeDeadlineAsync(errors, deadline.Token).ConfigureAwait(false);
        return new CliSignInResult.Failed(stderr is null ? null : ReadFailure(stderr));
    }

    internal static CliAuthState ReadStatus(string stdout)
    {
        JsonNode? status;
        try
        {
            status = JsonNode.Parse(stdout);
        }
        catch (JsonException)
        {
            return CliAuthState.Unknown;
        }

        if (status is not JsonObject fields || fields["loggedIn"] is not JsonValue loggedIn || !loggedIn.TryGetValue(out bool isLoggedIn))
            return CliAuthState.Unknown;

        return isLoggedIn ? CliAuthState.SignedIn : CliAuthState.SignedOut;
    }

    internal static string? ReadFailure(string stderr) => SignInProcess.ReadReason(stderr, FailurePrefix);
}
