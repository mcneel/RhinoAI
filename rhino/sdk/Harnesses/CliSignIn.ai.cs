using System;
using System.Threading;
using System.Threading.Tasks;

namespace Rhino.AI;

internal enum CliAuthState
{
    Unknown,
    SignedIn,
    SignedOut,
}

internal abstract record CliSignInResult
{
    private CliSignInResult() { }

    public sealed record SignedIn : CliSignInResult;
    public sealed record TimedOut(TimeSpan Limit) : CliSignInResult;
    public sealed record Cancelled : CliSignInResult;
    public sealed record CouldNotStart : CliSignInResult;
    public sealed record CouldNotOpenBrowser : CliSignInResult;
    public sealed record Failed(string? Reason) : CliSignInResult;
}

internal interface ICliSignIn
{
    public string? TerminalCommand { get; }

    // A CLI can claim to be signed out while it works, so only a clear SignedOut may start a browser sign-in.
    public Task<CliAuthState> StatusAsync(CancellationToken token, TimeSpan? limit = null);

    public Task<CliSignInResult> SignInAsync(CancellationToken token, TimeSpan? limit = null);
}
