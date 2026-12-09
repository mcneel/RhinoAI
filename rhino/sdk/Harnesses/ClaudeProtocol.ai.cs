using System;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Collections.Generic;

namespace Rhino.AI;

// Claude's stream-json: a user line starts a turn, a result line ends it, and control requests in between ask Rhino for permission.
internal sealed class ClaudeProtocol : ICliProtocol
{

    private CliSession Session { get; }

    private ClaudeControlChannel Channel { get; }

    private ClaudeStreamParser Parser { get; }

    public ClaudeProtocol(Harness harness, CliSession session)
    {
        Session = session;
        Channel = new ClaudeControlChannel(harness, session.Input);
        Parser = new ClaudeStreamParser(harness, session.ConversationId, OnSessionStarted, ask => Channel.Answer(ask, Session.Turn));
    }

    public Task SendAsync(string userLine) => Channel.SendAsync(userLine);

    public void OnLine(string line)
    {
        IReadOnlyList<ITurn> parsed = Parser.Parse(line);
        if (parsed.Count == 0 || Session.Turn is not CliTurn turn) return;

        foreach (ITurn produced in parsed)
            turn.Deliver(produced);
    }

    public Task InterruptAsync(CliTurn turn) => Channel.SendAsync(new JsonObject
    {
        ["type"] = "control_request",
        ["request_id"] = $"rhino-interrupt-{Guid.NewGuid():N}",
        ["request"] = new JsonObject { ["subtype"] = "interrupt" },
    }.ToJsonString());

    // Exit code only when stderr is silent: stderr says why, and "1" does not.
    public string OnExited(int? exitCode, string? errorTail)
        => errorTail ?? (exitCode is int code ? $"claude exited with code {code} before finishing the turn." : "claude stopped before finishing the turn.");

    private void OnSessionStarted(Guid reported)
    {
        Session.ConversationId = reported;
        if (Session.Turn is CliTurn turn)
            turn.Agent.Config.SessionId = reported;
    }

}
