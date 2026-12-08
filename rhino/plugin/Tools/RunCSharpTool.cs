using Rhino.AI.ScriptProjects;

namespace Rhino.AI.Tools;

[McpServerToolType]
internal static class RunCSharpTool
{

    [McpServerTool("run_csharp", "Run C# Script", false, true)]
    [UndoRecord]
    [Description("Execute a C# script (top-level statements) on this document and return its stdout and stderr. `__rhino_doc__` (type `RhinoDoc`) is the document handle; use it instead of `RhinoDoc.ActiveDoc`. Print results with `Console.WriteLine`: `RhinoApp.WriteLine` goes to Rhino's command line and is not returned. Reference assemblies with `#r \"Name\"` lines at the very top. `using System;`, `System.Linq` and `System.Collections.Generic` are added if missing. An uncaught exception fails the call and returns its message.")]
    public static IToolResult RunCSharp(
        RhinoDoc doc,
        [Description("Script")] string script)
    {
        script = InjectUsings(script);

        return ScriptProjectRunner.RunScript(doc, Lang.CSharp, script);
    }

    private static string[] Usings { get; } = [
        "System",
        "System.Linq",
        "System.Collections.Generic",
    ];

    // `#r` must stay ahead of any using, and diagnostics must keep the agent's line numbers, so the usings join the first code line.
    public static string InjectUsings(string script)
    {
        string missing = string.Concat(Usings.Select(name => $"using {name};").Where(line => !script.Contains(line)));
        if (missing.Length == 0)
            return script;

        int index = 0;
        while (index < script.Length)
        {
            int end = script.IndexOf('\n', index);
            string line = script.Substring(index, (end < 0 ? script.Length : end) - index).Trim();
            if (line.Length > 0 && !line.StartsWith("#", StringComparison.Ordinal) && !line.StartsWith("//", StringComparison.Ordinal))
                break;

            index = end < 0 ? script.Length : end + 1;
        }

        return script.Insert(index, missing);
    }

}
