using Rhino.AI;
using Rhino.AI.Models;
using Rhino.AI.PlugIns;

namespace sdk.tests;

internal sealed class TestDefinition() : AgentDefinition("Test", "Test Def")
{

    public bool IsAvailable { get; set; } = true;

    public override bool Available => IsAvailable;

    private IModel? Model { get; set; }

    public override Agent? GetAgent(PlugInToken token)
        => GetAgent(token, new Harness(token));

    public override Agent? GetAgent(PlugInToken token, Harness harness)
        => new(this, token, harness);

    public override IModel? GetModel(string modelName) => Model;

    public override Agent? WithModel(PlugInToken token, string modelName)
    {
        AgentDefinition definition = new HttpAgentDefinition(Vendor, DisplayName)
        {
            CurrentModelId = modelName
        };

        return definition.GetAgent(token);
    }

    public new bool Add(IModel model)
    {
        base.Add(model);
        Model = model;
        return true;
    }

    // public sealed class TestModel : IModel
    // {
    //     public string Name { get; set; } = "Test";

    //     public string Vendor { get; set; } = "RhinoAI";

    //     public bool Available { get; set; } = true;

    //     public Func<Harness, IEnumerable<ITurn>, CancellationToken, Task<IEnumerable<ITurn>>>? SendAsyncFunc { get; set; }
    //     public Task<IEnumerable<ITurn>> SendAsync(Harness harness, IEnumerable<ITurn> turns, CancellationToken token)
    //         => SendAsyncFunc!.Invoke(harness, turns, token);

    //     public Func<Harness, IEnumerable<ITurn>, CancellationToken, IAsyncEnumerable<ITurn>>? StreamAsyncFunc { get; set; }

    //     public IAsyncEnumerable<ITurn> StreamAsync(Harness harness, IEnumerable<ITurn> turn, CancellationToken token)
    //         => StreamAsyncFunc!.Invoke(harness, turn, token);

    // }

}
