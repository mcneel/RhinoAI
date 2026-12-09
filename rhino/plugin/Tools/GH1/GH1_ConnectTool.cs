using Rhino.AI.Resources;

using Grasshopper.Kernel;

namespace Rhino.AI.Tools;

[McpServerToolType]
internal static class GH1_ConnectTool
{
    public record struct Endpoint(Guid Id, string Param);
    public record struct Wired(Endpoint Src, Endpoint Dst);

    [McpServerTool("g1_connect", "Connect GH1 Wire", false, false)]
    [Description("Wire an output parameter to an input parameter on the active GH1 canvas. 'src' and 'dst' may be a numeric index or a Name/NickName. For pure params (e.g. a slider) pass '' or '0'.")]
    public static IToolResult Connect(
        RhinoDoc _,
        [Description("Guid of the source IGH_DocumentObject.")] string src_id,
        [Description("Output identifier: numeric index, output Name, or output NickName. Use '' or '0' for pure params.")] string src,
        [Description("Guid of the destination IGH_DocumentObject.")] string dst_id,
        [Description("Input identifier: numeric index, input Name, or input NickName. Use '' or '0' for pure params.")] string dst,
        [Description("If true (the default), any sources already wired into the destination input are removed first, so this becomes its only wire. Pass false to add alongside them.")] bool replace = true,
        [Description("If true, trigger a new solution after wiring. Set false to batch multiple operations and solve once at the end.")] bool solve = true)
    {
        if (!GH1_Utils.TryGetDoc(out GH_Document doc))
            return GH1_Failures.NoDocument;

        if (!Guid.TryParse(src_id, out Guid srcGuid))
            return Failure(ToolError.BadArgument, $"Invalid src_id guid '{src_id}'");

        if (!Guid.TryParse(dst_id, out Guid dstGuid))
            return Failure(ToolError.BadArgument, $"Invalid dst_id guid '{dst_id}'");

        IGH_DocumentObject srcObj = doc.FindObject(srcGuid, true);
        if (srcObj is null)
            return Failure(ToolError.GH_Object_NotFound, $"Source object '{srcGuid}' not found");

        IGH_DocumentObject dstObj = doc.FindObject(dstGuid, true);
        if (dstObj is null)
            return Failure(ToolError.GH_Object_NotFound, $"Destination object '{dstGuid}' not found");

        if (GH1_GraphOps.WouldCycle(srcObj, dstObj))
            return Failure(ToolError.BadArgument, $"Wiring '{srcGuid}' into '{dstGuid}' would create a cycle, because the source already depends on the destination", "Grasshopper cannot solve a cyclic graph");

        if (!TryResolveOutput(srcObj, src, out IGH_Param? srcParam, out string srcErr))
            return Failure(ToolError.GH_Param_NotFound, srcErr);

        if (!TryResolveInput(dstObj, dst, out IGH_Param? dstParam, out string dstErr))
            return Failure(ToolError.GH_Param_NotFound, dstErr);

        int removed = 0;
        try
        {
            removed = GH1_GraphOps.Connect(srcParam!, dstParam!, replace);

            if (solve)
                doc.NewSolution(false);
            GH1_Utils.Redraw();
        }
        catch (Exception ex)
        {
            return Failure(ex);
        }

        return Success(
            new Wired(
                new Endpoint(srcObj.InstanceGuid, srcParam!.Name),
                new Endpoint(dstObj.InstanceGuid, dstParam!.Name)),
            removed > 0 ? $"Replaced {removed} source(s) already wired into '{dstParam!.Name}'" : null);
    }

    private static bool TryResolveOutput(IGH_DocumentObject obj, string selector, out IGH_Param? param, out string error)
    {
        param = null;
        error = "";
        if (obj is IGH_Component comp)
        {
            return TryPickParam(comp.Params.Output, selector, "output", out param, out error);
        }
        if (obj is IGH_Param p)
        {
            if (selector is null || selector.Length == 0 || selector == "0")
            {
                param = p;
                return true;
            }
            error = $"Object '{obj.InstanceGuid}' is a Param; expected '' or '0' for src, got '{selector}'";
            return false;
        }
        error = $"Object '{obj.InstanceGuid}' has no outputs";
        return false;
    }

    private static bool TryResolveInput(IGH_DocumentObject obj, string selector, out IGH_Param? param, out string error)
    {
        param = null;
        error = "";
        if (obj is IGH_Component comp)
        {
            return TryPickParam(comp.Params.Input, selector, "input", out param, out error);
        }
        if (obj is IGH_Param p)
        {
            if (GH1_Utils.IsValueSource(p))
            {
                error = $"destination '{p.NickName}' is a value source, not an input";
                return false;
            }
            if (selector is null || selector.Length == 0 || selector == "0")
            {
                param = p;
                return true;
            }
            error = $"Object '{obj.InstanceGuid}' is a Param; expected '' or '0' for dst, got '{selector}'";
            return false;
        }
        error = $"Object '{obj.InstanceGuid}' has no inputs";
        return false;
    }

    private static bool TryPickParam(IList<IGH_Param> list, string selector, string kind, out IGH_Param? param, out string error)
    {
        param = null;
        error = "";

        if (selector is null || selector.Length == 0)
        {
            if (list.Count == 0) { error = $"Component has no {kind} params"; return false; }
            param = list[0];
            return true;
        }

        if (int.TryParse(selector, out int idx))
        {
            if (idx < 0 || idx >= list.Count) { error = $"{kind} index {idx} out of range (count {list.Count})"; return false; }
            param = list[idx];
            return true;
        }

        foreach (IGH_Param p in list)
        {
            if (string.Equals(p.Name, selector, StringComparison.OrdinalIgnoreCase)) { param = p; return true; }
        }
        foreach (IGH_Param p in list)
        {
            if (string.Equals(p.NickName, selector, StringComparison.OrdinalIgnoreCase)) { param = p; return true; }
        }

        error = $"No {kind} named '{selector}'. The {kind}s are: {string.Join(", ", list.Select(p => $"{p.Name} ({p.NickName})"))}";
        return false;
    }

}
