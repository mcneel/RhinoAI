using System.Threading.Tasks;

namespace Rhino.AI;

// The part of a long-lived CLI that depends on its wire format: what its output means, how a turn is stopped, and why it died.
internal interface ICliProtocol
{

    public void OnLine(string line);

    public Task InterruptAsync(CliTurn turn);

    // Called once the process has gone, with the last of its stderr; returns why a turn it cut short ended.
    public string OnExited(int? exitCode, string? errorTail);

}
