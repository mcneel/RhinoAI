using System;
using System.Threading;
using System.Threading.Channels;

namespace Rhino.AI;

// The one turn a CLI process is running: who asked, how to stop it, and what it has produced so far.
internal sealed class CliTurn(Agent agent, TimeSpan? idleTimeout, CancellationToken token)
{

    public Agent Agent { get; } = agent;

    public TimeSpan? IdleTimeout { get; } = idleTimeout;

    public CancellationToken Token { get; } = token;

    private object Gate { get; } = new();

    private Channel<ITurn> Output { get; } = Channel.CreateUnbounded<ITurn>();

    public ChannelReader<ITurn> Turns => Output.Reader;

    private TurnEnd? End { get; set; }

    private bool WasInterrupted { get; set; }

    public TurnEnd? Ending { get { lock (Gate) return End; } }

    public bool HasEnded { get { lock (Gate) return End is not null; } }

    public bool IsInterrupted { get { lock (Gate) return WasInterrupted; } }

    public bool TryMarkInterrupted()
    {
        lock (Gate)
        {
            if (WasInterrupted || End is not null) return false;
            WasInterrupted = true;
            return true;
        }
    }

    public void Deliver(ITurn turn)
    {
        if (turn is TurnEnd end)
        {
            Finish(end);
            return;
        }

        lock (Gate)
        {
            if (End is null) Output.Writer.TryWrite(turn);
        }
    }

    public void Finish(TurnEnd end)
    {
        lock (Gate)
        {
            if (End is not null) return;
            End = end;
            Output.Writer.TryWrite(end);
            Output.Writer.TryComplete();
        }
    }

}
