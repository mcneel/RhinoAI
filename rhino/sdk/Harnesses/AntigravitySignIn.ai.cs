using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json.Nodes;

namespace Rhino.AI;

internal sealed class AntigravitySignIn(string exePath, string workingDirectory) : ICliSignIn
{

    public static TimeSpan StatusLimit { get; } = TimeSpan.FromSeconds(15);

    public static TimeSpan SignInLimit { get; } = TimeSpan.FromMinutes(5);

    private const string SignedOutNotice = "Please sign in";

    // Not "agy acp --login", which waits for a code to be pasted into a terminal.
    private const string BrowserMethod = "oauth-personal";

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
        using ChildProcess agy = new(ExePath, ["acp"], WorkingDirectory);
        if (!agy.TryStart()) return new CliSignInResult.CouldNotStart();

        AcpConnection connection = new(agy.StandardInput, (_, _) => { }, (_, _) => Task.FromResult<JsonNode?>(null));
        _ = ReadAsync(agy.StandardOutput, connection);

        TimeSpan signInLimit = limit ?? SignInLimit;
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(signInLimit);

        try
        {
            return await AuthenticateAsync(connection, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return token.IsCancellationRequested
                ? new CliSignInResult.Cancelled()
                : new CliSignInResult.TimedOut(signInLimit);
        }
        catch (IOException ex)
        {
            SdkTrace.Caught("Signing in to Antigravity", ex);
            return new CliSignInResult.Failed(agy.ErrorTail is string stderr ? SignInProcess.ReadReason(stderr, prefix: null) : ex.Message);
        }
    }

    private static async Task<CliSignInResult> AuthenticateAsync(AcpConnection connection, CancellationToken token)
    {
        AcpReply greeted = await connection.RequestAsync("initialize", AcpHandshake.Hello(), token).ConfigureAwait(false);
        if (greeted is AcpReply.Failed unready) return new CliSignInResult.Failed(unready.Message);

        AcpReply answered = await connection.RequestAsync("authenticate", new JsonObject { ["methodId"] = BrowserMethod }, token).ConfigureAwait(false);
        return answered is AcpReply.Failed refused ? new CliSignInResult.Failed(refused.Message) : new CliSignInResult.SignedIn();
    }

    private static async Task ReadAsync(StreamReader output, AcpConnection connection)
    {
        try
        {
            while (await output.ReadLineAsync().ConfigureAwait(false) is string line)
            {
                try
                {
                    connection.OnLine(line);
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException)
                {
                    SdkTrace.Caught("Reading a sign-in message from Antigravity", ex);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            SdkTrace.Caught("Reading Antigravity's sign-in", ex);
        }
        finally
        {
            connection.Close("Antigravity stopped before sign-in finished.");
        }
    }

    internal static CliAuthState ReadStatus(int exitCode, string output)
    {
        if (exitCode == 0) return CliAuthState.SignedIn;
        return output.Contains(SignedOutNotice) ? CliAuthState.SignedOut : CliAuthState.Unknown;
    }

}
