using System.Threading;
using System.Threading.Tasks;

using Rhino.UI;

namespace Rhino.AI;

internal sealed class CliSignInRunner(Conversation conversation) : IDisposable
{
    private Conversation Conversation { get; } = conversation;

    private object Gate { get; } = new();

    private bool IsRunning { get; set; }

    private CancellationTokenSource Lifetime { get; } = new();

    public void Start(ICliSignIn signIn, string agentName)
    {
        bool isAlreadyRunning;
        lock (Gate)
        {
            if (Lifetime.IsCancellationRequested) return;
            isAlreadyRunning = IsRunning;
            IsRunning = true;
        }

        if (isAlreadyRunning)
        {
            Conversation.NoteSystem(string.Format(LOC.STR("Sign-in to {0} is already in progress. Finish signing in in your browser."), agentName));
            return;
        }

        Conversation.NoteSystem(string.Format(LOC.STR("Opening your browser to sign in to {0}…"), agentName));
        _ = SignInAsync(signIn, agentName);
    }

    public async Task SignInIfSignedOutAsync(ICliSignIn signIn, string agentName)
    {
        CliAuthState state = await signIn.StatusAsync(Lifetime.Token).ConfigureAwait(false);
        if (state == CliAuthState.SignedOut)
            Start(signIn, agentName);
    }

    public void Dispose() => Lifetime.Cancel();

    private async Task SignInAsync(ICliSignIn signIn, string agentName)
    {
        try
        {
            CliSignInResult result = await signIn.SignInAsync(Lifetime.Token).ConfigureAwait(false);
            if (Note(result, signIn, agentName) is string note && !Lifetime.IsCancellationRequested)
                Conversation.NoteSystem(note);
        }
        finally
        {
            lock (Gate)
                IsRunning = false;
        }
    }

    private static string? Note(CliSignInResult result, ICliSignIn signIn, string agentName) => result switch
    {
        CliSignInResult.SignedIn => string.Format(LOC.STR("Signed in to {0}. You can send your message now."), agentName),
        CliSignInResult.TimedOut timedOut when signIn.TerminalCommand is string command => string.Format(LOC.STR("Sign-in to {0} did not finish within {1} minutes. Use /login to try again, or run \"{2}\" in a terminal."), agentName, (int)timedOut.Limit.TotalMinutes, command),
        CliSignInResult.TimedOut timedOut => string.Format(LOC.STR("Sign-in to {0} did not finish within {1} minutes. Use /login to try again."), agentName, (int)timedOut.Limit.TotalMinutes),
        CliSignInResult.Failed { Reason: string reason } => string.Format(LOC.STR("Could not sign in to {0}: {1} Use /login to try again."), agentName, reason),
        CliSignInResult.Failed => string.Format(LOC.STR("Could not sign in to {0}. Use /login to try again."), agentName),
        CliSignInResult.CouldNotStart => string.Format(LOC.STR("Could not start {0} to sign in."), agentName),
        CliSignInResult.CouldNotOpenBrowser => string.Format(LOC.STR("Could not open a browser to sign in to {0}."), agentName),
        CliSignInResult.Cancelled => null,
        _ => throw new InvalidOperationException("Unknown sign-in result."),
    };
}
