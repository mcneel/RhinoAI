using Rhino.AI;
using Rhino.AI.Models;

namespace sdk.tests;

// RH-100462: with DISABLE_RHINO_AI_TOOLS the SDK (AIInstances.AIToolsAllowed, which it reads itself) must
// hand out no agents and refuse to run a turn. The policy is forced through the Debug-only test seam
// AIInstances.AIToolsAllowedForTests, which is static, so this fixture must not run alongside the others.
[NonParallelizable]
public class AIToolsPolicyTests
{
    private static Rhino.AI.PlugIns.PlugInToken Token => Rhino.AI.PlugIns.PlugInToken.Invalid;

    [TearDown]
    public void TearDown() => AIInstances.AIToolsAllowedForTests = null;

    [Test, CancelAfter(5000)]
    public void StreamAsync_Throws_WhenAIToolsAreTurnedOff(CancellationToken token)
    {
        Agent? agent = new TestDefinition().GetAgent(Token);
        Assert.That(agent, Is.Not.Null);

        AIInstances.AIToolsAllowedForTests = false;
        try
        {
            PermissionException? ex = Assert.ThrowsAsync<PermissionException>(async () =>
            {
                await foreach (ITurn _ in agent!.StreamAsync("Hello!", token))
                { }
            });
            Assert.That(ex!.Message, Does.Contain("DISABLE_RHINO_AI_TOOLS"));
        }
        finally
        {
            AIInstances.AIToolsAllowedForTests = null;
        }
    }

    // The refusal comes before TurnGate, so it must not hold the gate: once the tools are allowed again,
    // the next call on the same agent gets past the gate instead of throwing InvalidOperationException
    // ("cannot be run until the previous call has finished").
    [Test, CancelAfter(5000)]
    public async Task RefusedStreamAsync_DoesNotHoldTheTurnGate(CancellationToken token)
    {
        Agent? agent = new TestDefinition().GetAgent(Token);
        Assert.That(agent, Is.Not.Null);

        AIInstances.AIToolsAllowedForTests = false;
        try
        {
            Assert.ThrowsAsync<PermissionException>(async () =>
            {
                await foreach (ITurn _ in agent!.StreamAsync("Hello!", token))
                { }
            });

            // Whatever the second call does next (this unregistered test agent stops at the next check),
            // it must not be refused by the gate.
            AIInstances.AIToolsAllowedForTests = true;
            Exception? second = null;
            try
            {
                await foreach (ITurn _ in agent!.StreamAsync("Hello!", token))
                    break;
            }
            catch (Exception ex)
            {
                second = ex;
            }
            Assert.That(second?.Message ?? string.Empty, Does.Not.Contain("previous call has finished"));
        }
        finally
        {
            AIInstances.AIToolsAllowedForTests = null;
        }
    }

    [Test]
    public void Factories_ReturnNull_WhenAIToolsAreTurnedOff()
    {
        AIInstances.AIToolsAllowedForTests = false;
        try
        {
            Assert.That(Agent.FromDefinition(new TestDefinition(), Token), Is.Null);
            Assert.That(Agent.GetPreferredAgent(Token), Is.Null);
            Assert.That(Agent.GetAgentFromParameters(Token, "Anthropic", AgentType.Cli), Is.Null);
        }
        finally
        {
            AIInstances.AIToolsAllowedForTests = null;
        }
    }

    [Test]
    public void FromDefinition_ReturnsAnAgent_WhenAIToolsAreAllowed()
    {
        AIInstances.AIToolsAllowedForTests = true;
        try
        {
            Assert.That(Agent.FromDefinition(new TestDefinition(), Token), Is.Not.Null);
        }
        finally
        {
            AIInstances.AIToolsAllowedForTests = null;
        }
    }

    // Outside Rhino the SDK reads the policy itself (no RhinoCommon loaded, so HKLM through MachinePolicy).
    // It must work it out without throwing; on a machine without DisableRhinoAITools it is allowed.
    [Test]
    public void AIToolsAllowed_IsReadWithoutThePlugIn() =>
        Assert.DoesNotThrow(() => _ = AIInstances.AIToolsAllowed);
}
