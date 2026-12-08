namespace Rhino.AI.Models;

/// <summary>A Claude Desktop Model</summary>
internal sealed class ClaudeDesktopModel(string name, string? exePath, string? effort) : DesktopModel(name, "Anthropic", exePath, effort)
{
}
