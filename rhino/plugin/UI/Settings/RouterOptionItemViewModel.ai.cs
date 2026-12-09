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
        "RHINO_MCP_DEFAULT_VERSION" => Localization.LocalizeString("Rhino version to start", 455),
        "RHINO_MCP_STARTUP_TIMEOUT" => Localization.LocalizeString("Startup wait (seconds)", 456),
        "RHINO_MCP_TOOL_TIMEOUT" => Localization.LocalizeString("Tool wait (seconds)", 457),
        "RHINO_MCP_RHINO_EXE_8" => Localization.LocalizeString("Rhino 8 path", 458),
        "RHINO_MCP_RHINO_EXE_9" => Localization.LocalizeString("Rhino 9 path", 459),
        _ => null,
    };
}
