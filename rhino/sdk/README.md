# RhinoAI SDK

## PlugIns

Using the SDK you can register a 3rd party plugin and hook into Rhino's Agentic system.
Once registered you receive a permission token that must be used for every call.

``` cs
PlugInToken token = PlugInRegistry.Register();
```

> If you are using the script editor, you can use `__ai_token__`. This WILL NOT work for published plugins.

Skills can be registered to the AI Panel to help RhinoAI better know your plugin.

``` cs
PlugInRegistry.RegisterPanelSkill(token, skill);
```

MCPs can also be registered to the AI Panel to give RhinoAI more toolsets.

``` cs
MemoryMcp mcp = new ("Calculator");
mcp.RegisterTool(new AddTool());
PlugInRegistry.RegisterPanelMcp(mcp, skill);
```

``` cs
public sealed record AddTool() : 
    Tool("add",
        "Adds two numbers together",
        readOnly: true,
        destructive: false,
        [
            new ("a", "The first number", ToolArgType.Number, true),
            new ("b", "The second number", ToolArgType.Number, true),
        ])
{

    public override async Task<ToolReturn> UseAsync(IReadOnlyList<IToolArg> args, CancellationToken token)
    {
        if (GetNumber(args, "a") is not double a || GetNumber(args, "b") is not double b)
            return ToolReturn.Failure("Tool 'add' requires 'a' and 'b'.", "Call 'add' again with both 'a' and 'b' set to numbers.");

        return ToolReturn.Success((a + b).ToString(CultureInfo.InvariantCulture));
    }

    private static double? GetNumber(IReadOnlyList<IToolArg> args, string name)
        => args.OfType<ToolNumber>().FirstOrDefault(n => string.Equals(n.Name, name, StringComparison.OrdinalIgnoreCase))?.Value;

}
```

## Agents

With the SDK you can create an AI Agent for any problem or task.
`GetPreferredAgent` will give you the users preferred Agent.
This Agent is **not** the same as the AI Panel's Agent and can operate concurrently to it.

``` cs
Agent agent = Agent.GetPreferredAgent(token, "");
AgentResult result = await agent.SendAsync("Hello! What is the weather today in Florida?");
```

If you need to, you can also specify an Agent, maybe you want to let a user pick from all the agents they have available, the same way the panel does.

``` cs
Agent agent = Agent.GetAgentFromParameters(token, "anthropic", AgentType.CLI);
AgentResult result = await agent.SendAsync("Hello! What is the weather today in Florida?");
```

## Models

The brains of the Agent is the model. API Models, Desktop models and local Models are available. Users specify these.

## Harnesses

Desktop Models have their own harness and will use them. For API Models, Local Models or any non-hosted models the Harness (or a custom harness) can be used.

``` cs
Agent agent = Agent.FromDefinition(token, Agents.PreferredDefinition, new MyCustomHarness());
AgentResult result = await agent.SendAsync("Hello! What is the weather today in Florida?");
```

By default CLI agents will use the appropriate harness for them, and API/Local agents will use the RhinoHarness.

## MCPs

MCPs are toolboxes for Agents to use in their harness.

## Permissions

The PlugInToken registered earlier is keyed to a permission set the user approves.
Before the first `agent.SendAsync` call can succeed, the user **must** approve your plugin in the AI Settings.

After that various calls run by the agents will be approved by the user.

``` cs
PlugInToken token = PlugInRegistry.Register();
```
