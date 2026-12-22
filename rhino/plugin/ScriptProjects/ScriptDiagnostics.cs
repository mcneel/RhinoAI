using Rhino.AI.Tools;
using Rhino.Runtime.Code;
using Rhino.Runtime.Code.Diagnostics;
using Rhino.Runtime.Code.Execution;

namespace Rhino.AI.ScriptProjects;

internal static class ScriptDiagnostics
{

    public static IToolResult CreateFailed(Code code)
        => Failure(ToolError.Failed, "Could not create code from the supplied script.", Describe(code.Diagnostics));

    public static IToolResult CompileFailed(CompileException exception)
        => Failure(ToolError.BadArgument, "The script did not compile.", Describe(exception.Diagnosis));

    private static string? Describe(IEnumerable<Diagnostic> diagnostics)
    {
        string[] lines = diagnostics.Select(Describe).ToArray();
        return lines.Length == 0 ? null : string.Join("\n", lines);
    }

    private static string Describe(Diagnostic diagnostic)
    {
        string where = diagnostic.HasReference
            ? $"({diagnostic.Reference.Position.LineNumber},{diagnostic.Reference.Position.ColumnNumber}): "
            : "";
        string id = diagnostic.HasId ? $" {diagnostic.Id}" : "";
        return $"{where}{diagnostic.Severity.ToString().ToLowerInvariant()}{id}: {diagnostic.Message}";
    }

}
