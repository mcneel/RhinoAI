using Rhino.AI.ScriptProjects;

namespace Rhino.AI.Tools;

[McpServerToolType]
internal static class RunPythonTool
{
    [McpServerTool("run_python", "Run Python Script", false, true)]
    [UndoRecord]
    [Description("Execute a Python 3 script targeted at this slot's document. The script editor injects `__rhino_doc__` — use it as your document handle. Do NOT trust `scriptcontext.doc` or `rhinoscriptsyntax` calls.")]
    public static IToolResult RunPython(
        RhinoDoc doc,
        [Description("Script")] string script)
        => ScriptProjectRunner.RunScript(doc, Lang.Python3, script);
}
