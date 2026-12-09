using System.Text.Json;
using System.Text.Json.Nodes;

using Rhino.AI;
using Rhino.AI.Models;

namespace sdk.tests;

public class ToolArgsParseTests
{

    [Test]
    public void RepeatedKeyKeepsTheLastValue()
    {
        JsonNode? args = ToolArgs.Parse("test", "edit", "{\"new\": \"a\", \"old\": \"b\", \"new\": \"c\"}");

        Assert.That(args?["new"]?.GetValue<string>(), Is.EqualTo("c"));
        Assert.That(ToolArgs.FromJson((ITool?)null, args), Has.Count.EqualTo(2));
    }

    [Test]
    public void RepeatedNestedKeyKeepsTheLastValue()
    {
        JsonNode? args = ToolArgs.Parse("test", "apply", "{\"graph\": {\"x\": 1, \"x\": 2}, \"list\": [{\"y\": 3, \"y\": 4}]}");

        Assert.That(args?["graph"]?["x"]?.GetValue<int>(), Is.EqualTo(2));
        Assert.That(args?["list"]?[0]?["y"]?.GetValue<int>(), Is.EqualTo(4));
        Assert.That(ToolArgs.FromJson((ITool?)null, args), Has.Count.EqualTo(2));
    }

    [Test]
    public void ValuesKeepTheirKinds()
    {
        JsonNode? args = ToolArgs.Parse("test", "call", "{\"text\": \"t\", \"count\": 3, \"ratio\": 0.5, \"flag\": true, \"none\": null}");

        Assert.That(args?.ToJsonString(), Is.EqualTo("{\"text\":\"t\",\"count\":3,\"ratio\":0.5,\"flag\":true,\"none\":null}"));
    }

    [Test]
    public void MalformedArgumentsNameTheTool()
    {
        JsonException error = Assert.Throws<JsonException>(() => ToolArgs.Parse("test", "edit", "{\"new\": "))!;

        Assert.That(error.Message, Does.Contain("'edit'"));
    }

}
