using System;
using System.Threading;
using System.Threading.Tasks;

namespace Rhino.AI;

internal sealed class AntigravitySignIn(string exePath, string workingDirectory) : ICliSignIn
{

    public static TimeSpan StatusLimit { get; } = TimeSpan.FromSeconds(15);

    public static TimeSpan SignInLimit { get; } = TimeSpan.FromMinutes(5);

    private const string SignedOutNotice = "Please sign in";

    private string ExePath { get; } = exePath;

    private string WorkingDirectory { get; } = workingDirectory;

    public string? TerminalCommand => "agy acp --login";

    public async Task<CliAuthState> StatusAsync(CancellationToken token, TimeSpan? limit = null)
    {
        using ChildProcess agy = new(ExePath, ["models"], WorkingDirectory);
        if (!agy.TryStart()) return CliAuthState.Unknown;
        agy.StandardInput.Close();

        Task<string> output = agy.StandardOutput.ReadToEndAsync();

        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(limit ?? StatusLimit);

        if (!await agy.TryWaitForExitAsync(deadline.Token).ConfigureAwait(false)) return CliAuthState.Unknown;

        string? stdout = await SignInProcess.ReadBeforeDeadlineAsync(output, deadline.Token).ConfigureAwait(false);
        return ReadStatus(agy.ExitCode, $"{stdout}\n{agy.ErrorTail}");
    }

    public async Task<CliSignInResult> SignInAsync(CancellationToken token, TimeSpan? limit = null)
    {
        using ChildProcess agy = new(ExePath, ["acp", "--login"], WorkingDirectory);
        if (!agy.TryStart()) return new CliSignInResult.CouldNotStart();

        _ = agy.StandardOutput.ReadToEndAsync();

        TimeSpan signInLimit = limit ?? SignInLimit;
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(signInLimit);

        if (!await agy.TryWaitForExitAsync(deadline.Token).ConfigureAwait(false))
        {
            return token.IsCancellationRequested
                ? new CliSignInResult.Cancelled()
                : new CliSignInResult.TimedOut(signInLimit);
        }

        if (agy.ExitCode == 0) return new CliSignInResult.SignedIn();

        return new CliSignInResult.Failed(agy.ErrorTail is string stderr ? SignInProcess.ReadReason(stderr, prefix: null) : null);
    }

    internal static CliAuthState ReadStatus(int exitCode, string output)
    {
        if (exitCode == 0) return CliAuthState.SignedIn;
        return output.Contains(SignedOutNotice) ? CliAuthState.SignedOut : CliAuthState.Unknown;
    }

}
