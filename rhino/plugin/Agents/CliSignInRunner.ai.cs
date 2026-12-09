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
            Conversation.NoteSystem($"Sign-in to {agentName} is already in progress. Finish signing in in your browser.");
            return;
        }

        Conversation.NoteSystem(string.Format(Localization.LocalizeString("Opening your browser to sign in to {0}…", 15), agentName));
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
        CliSignInResult.SignedIn => string.Format(Localization.LocalizeString("Signed in to {0}.", 16), agentName),
        CliSignInResult.TimedOut timedOut => $"Sign-in to {agentName} did not finish within {(int)timedOut.Limit.TotalMinutes} minutes. Use /login to try again.",
        CliSignInResult.Failed => string.Format(Localization.LocalizeString("Could not sign in to {0}. Use /login to try again.", 17), agentName),
        CliSignInResult.CouldNotStart => $"Could not start {agentName} to sign in.",
        CliSignInResult.CouldNotOpenBrowser => $"Could not open a browser to sign in to {agentName}.",
        
        _ => null,
    };
}
