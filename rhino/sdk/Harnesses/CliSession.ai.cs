using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using Rhino.AI.Mcps;
using Rhino.AI.Models;

namespace Rhino.AI;

// One CLI process for a whole conversation, owned by the agent's model. Between turns nothing here reaches that model, so a model nobody disposed can still be finalized and kill it.
internal sealed class CliSession : IDisposable
{

    public static TimeSpan DefaultIdleTimeout { get; } = TimeSpan.FromMinutes(10);

    private static TimeSpan InterruptGrace { get; } = TimeSpan.FromSeconds(5);

    private static TimeSpan ExitGrace { get; } = TimeSpan.FromSeconds(3);

    private object Gate { get; } = new();

    private ChildProcess Process { get; }

    private IReadOnlyList<MemoryMcpManager.McpLease> Leases { get; }

    public ICliProtocol Protocol { get; }

    public string LaunchSpec { get; }

    private Guid Conversation { get; set; }

    private CliTurn? Running { get; set; }

    private Timer? IdleTimer { get; set; }

    private Timer? InterruptTimer { get; set; }

    private bool IsReleased { get; set; }

    private bool IsStopped { get; set; }

    public Guid ConversationId
    {
        get { lock (Gate) return Conversation; }
        set { lock (Gate) Conversation = value; }
    }

    public CliTurn? Turn { get { lock (Gate) return Running; } }

    public StreamWriter Input => Process.StandardInput;

    public string? ErrorTail => Process.ErrorTail;

    private CliSession(ChildProcess process, IReadOnlyList<MemoryMcpManager.McpLease> leases, string launchSpec, Guid conversationId, Func<CliSession, ICliProtocol> protocol)
    {
        Process = process;
        Leases = leases;
        LaunchSpec = launchSpec;
        Conversation = conversationId;
        Protocol = protocol(this);
    }

    public static CliSession Adopt(ChildProcess started, IReadOnlyList<MemoryMcpManager.McpLease> leases, string launchSpec, Guid conversationId, Func<CliSession, ICliProtocol> protocol)
    {
        CliSession session = new(started, leases, launchSpec, conversationId, protocol);
        _ = session.PumpAsync();
        return session;
    }

    // An updated CLI keeps its path, so the file's time is what tells a running process it is out of date.
    public static string ExeStamp(string exePath) => $"{exePath}@{File.GetLastWriteTimeUtc(exePath).Ticks}";

    public static async IAsyncEnumerable<ITurn> StreamTurnAsync<TProtocol>(Agent agent, DesktopModel model, TimeSpan? idleTimeout, string launchSpec, Func<CliSession> launch, Func<TProtocol, CliTurn, Task> send, [EnumeratorCancellation] CancellationToken token)
        where TProtocol : class, ICliProtocol
    {
        CliSession? session = model.Cli is { } live && live.LaunchSpec == launchSpec && live.ConversationId == agent.Config.SessionId ? live : null;
        CliTurn? turn = session?.TryBegin(agent, idleTimeout, token);

        string? failure = null;
        if (turn is null)
        {
            try
            {
                session = launch();
                model.UseCli(session);
                turn = session.TryBegin(agent, idleTimeout, token);
            }
            catch (Exception ex)
            {
                failure = ex.Message;
            }
        }

        if (session?.Protocol is not TProtocol protocol || turn is null)
        {
            yield return new TurnEnd(StopReason.Error, failure ?? "The CLI stopped as soon as it started.");
            yield break;
        }

        CliSession running = session;
        CliTurn begun = turn;
        await foreach (ITurn produced in running.RunAsync(begun, () => send(protocol, begun)).ConfigureAwait(false))
            yield return produced;
    }

    public CliTurn? TryBegin(Agent agent, TimeSpan? idleTimeout, CancellationToken token)
    {
        CliTurn turn = new(agent, idleTimeout, token);
        lock (Gate)
        {
            if (IsStopped || Process.HasExited) return null;
            if (Running is not null) throw new InvalidOperationException("This CLI is already running a turn.");

            IdleTimer?.Dispose();
            IdleTimer = null;
            Running = turn;
        }

        Process.ClearErrorTail();
        return turn;
    }

    public async IAsyncEnumerable<ITurn> RunAsync(CliTurn turn, Func<Task> send)
    {
        try
        {
            if (turn.Token.IsCancellationRequested)
                turn.Finish(new TurnEnd(StopReason.Cancelled));
            else
                await SendAsync(turn, send).ConfigureAwait(false);

            // Registered once the prompt is out: an interrupt the CLI reads first is dropped, and the prompt still runs.
            using CancellationTokenRegistration cancel = turn.Token.Register(() => Interrupt(turn));

            while (await turn.Turns.WaitToReadAsync().ConfigureAwait(false))
            {
                while (turn.Turns.TryRead(out ITurn? produced))
                    yield return produced;
            }
        }
        finally
        {
            Finish(turn);
        }
    }

    public void Release()
    {
        lock (Gate)
            IsReleased = true;

        Stop(isIdleOnly: true);
    }

    public void Kill() => Process.Kill();

    public void Dispose() => Stop(isIdleOnly: false);

    private async Task SendAsync(CliTurn turn, Func<Task> send)
    {
        try
        {
            await send().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (turn.Token.IsCancellationRequested)
        {
            turn.Finish(new TurnEnd(StopReason.Cancelled));
            Release();
        }
        catch (Exception ex)
        {
            SdkTrace.Caught("Sending a prompt to the CLI", ex);
            Process.Kill();
        }
    }

    private void Interrupt(CliTurn turn)
    {
        if (!turn.TryMarkInterrupted()) return;

        lock (Gate)
        {
            if (!ReferenceEquals(Running, turn) || IsStopped) return;
            InterruptTimer = new Timer(_ => KillIfStillRunning(turn), null, InterruptGrace, Timeout.InfiniteTimeSpan);
        }

        _ = InterruptAsync(turn);
    }

    private async Task InterruptAsync(CliTurn turn)
    {
        try
        {
            await Protocol.InterruptAsync(turn).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            SdkTrace.Caught("Interrupting the CLI's turn", ex);
        }
    }

    private void KillIfStillRunning(CliTurn turn)
    {
        lock (Gate)
        {
            if (!ReferenceEquals(Running, turn)) return;
        }

        Process.Kill();
    }

    private void Finish(CliTurn turn)
    {
        bool isDiscarded;
        lock (Gate)
        {
            Running = null;
            InterruptTimer?.Dispose();
            InterruptTimer = null;

            // A turn that never ended would leave its output for the next one to read, and a lost session or sign-in is not worth keeping.
            isDiscarded = IsReleased || !turn.HasEnded || turn.Ending?.Reason is StopReason.InvalidSession or StopReason.UnAuthenticated;
            if (!isDiscarded && !IsStopped && turn.IdleTimeout is TimeSpan idle)
                IdleTimer = new Timer(_ => Stop(isIdleOnly: true), null, idle, Timeout.InfiniteTimeSpan);
        }

        if (isDiscarded)
            Stop(isIdleOnly: true);
    }

    private void Stop(bool isIdleOnly)
    {
        bool isBusy;
        lock (Gate)
        {
            if (IsStopped || (isIdleOnly && Running is not null)) return;

            IsStopped = true;
            isBusy = Running is not null;
            IdleTimer?.Dispose();
            IdleTimer = null;
        }

        if (isBusy)
            Process.Kill();
        else
            _ = CloseAsync();
    }

    private async Task CloseAsync()
    {
        try
        {
            Process.StandardInput.Close();
        }
        catch (Exception ex)
        {
            SdkTrace.Caught("Closing the CLI's input", ex);
        }

        await Task.Delay(ExitGrace).ConfigureAwait(false);
        Process.Kill();
    }

    private async Task PumpAsync()
    {
        try
        {
            string? line;
            while ((line = await Process.StandardOutput.ReadLineAsync().ConfigureAwait(false)) is not null)
            {
                if (line.Length > 0)
                    Protocol.OnLine(line);
            }
        }
        catch (Exception ex)
        {
            SdkTrace.Caught("Reading the CLI's output", ex);
        }
        finally
        {
            await ExitedAsync().ConfigureAwait(false);
        }
    }

    private async Task ExitedAsync()
    {
        CliTurn? running;
        lock (Gate)
        {
            IsStopped = true;
            running = Running;
            IdleTimer?.Dispose();
            IdleTimer = null;
        }

        using CancellationTokenSource deadline = new(ExitGrace);
        int? exitCode = await Process.TryWaitForExitAsync(deadline.Token).ConfigureAwait(false) ? Process.ExitCode : null;

        string reason = Protocol.OnExited(exitCode, Process.ErrorTail);
        running?.Finish(running.IsInterrupted ? new TurnEnd(StopReason.Cancelled) : new TurnEnd(StopReason.Error, reason));

        foreach (MemoryMcpManager.McpLease lease in Leases)
            lease.Dispose();

        Process.Dispose();
    }

}
