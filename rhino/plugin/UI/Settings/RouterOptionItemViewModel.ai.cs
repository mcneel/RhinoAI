using Rhino.UI;

namespace Rhino.AI.UI.Settings;

internal sealed class RouterOptionItemViewModel : SimpleViewModel
{
    private string text;

    public RouterOptionItemViewModel(RouterEnvOverride option, string value)
    {
        Option = option;
        text = value;
    }

    public RouterEnvOverride Option { get; }

    public string Label => Wording(Option.EnvVars[0]) ?? Option.Label;

    public string Placeholder => Option.Placeholder;

    public string Value
    {
        get => text;
        set
        {
            if (SetProperty(ref text, value))
                RaisePropertyChanged(nameof(IsSet));
        }
    }

    public bool IsSet => Option.IsSet(Value);

    private static string? Wording(string variable) => variable switch
    {
        "RHINO_MCP_DEFAULT_VERSION" => LOC.STR("Rhino version to start"),
        "RHINO_MCP_STARTUP_TIMEOUT" => LOC.STR("Startup wait (seconds)"),
        "RHINO_MCP_TOOL_TIMEOUT" => LOC.STR("Tool wait (seconds)"),
        "RHINO_MCP_RHINO_EXE_8" => LOC.STR("Rhino 8 path"),
        "RHINO_MCP_RHINO_EXE_9" => LOC.STR("Rhino 9 path"),
        _ => null,
    };
}
