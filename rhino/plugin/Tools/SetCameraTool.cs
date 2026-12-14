using Rhino.Display;
using Rhino.Geometry;

namespace Rhino.AI.Tools;

[McpServerToolType]
internal static class SetCameraTool
{
    internal const double LensMinimum = 1;

    internal const double LensMaximum = 10_000;

    [McpServerTool("set_camera", "Set Camera", false, false)]
    [Description("Set the active viewport camera. Any subset of position, target, up vector, lens length, projection, or framing bounding-box may be supplied.")]
    public static IToolResult SetCamera(
        RhinoDoc doc,
        [Description("Camera position {x,y,z}")] Vector3d? location = null,
        [Description("Camera look-at point {x,y,z}")] Vector3d? target = null,
        [Description("Camera up vector {x,y,z}")] Vector3d? up = null,
        [Description("35mm-equivalent lens length (perspective only)")] double? lensLength = null,
        [Description("Projection: 'parallel' or 'perspective'")] string? projection = null,
        [Description("Frame this bounding box (min corner). Pair with boxMax. Applied last so it dominates location/target if both supplied.")] Vector3d? boxMin = null,
        [Description("Frame this bounding box (max corner). Pair with boxMin.")] Vector3d? boxMax = null)
    {
        // A headless document has no view: its camera is the one get_viewport_image shoots from.
        RhinoView? view = doc.IsHeadless ? null : doc.Views.ActiveView;
        if (view is null && !doc.IsHeadless)
            return Failure(ToolError.RH_View_NotFound, guidance: "Ask the user to open a viewport");

        RhinoViewport vp = view?.ActiveViewport ?? HeadlessCamera.Place(doc);
        Coercions coerced = new();

        if (!String.IsNullOrEmpty(projection))
        {
            if (projection.Equals("parallel", StringComparison.OrdinalIgnoreCase))
                vp.ChangeToParallelProjection(true);
            else if (projection.Equals("perspective", StringComparison.OrdinalIgnoreCase))
                vp.ChangeToPerspectiveProjection(true, vp.Camera35mmLensLength > 0 ? vp.Camera35mmLensLength : 50.0);
            else
                return Failure(ToolError.BadArgument, $"Unknown projection: {projection}", "Use 'parallel' or 'perspective'");
        }

        if (Aim(vp, location, target) is { } aimFailure)
            return aimFailure;

        if (up is not null)
            vp.CameraUp = (Vector3d)up;
        

        if (lensLength is > 0)
            vp.Camera35mmLensLength = coerced.Clamp(nameof(lensLength), lensLength.Value, LensMinimum, LensMaximum);
        else if (lensLength.HasValue)
            coerced.Note($"{nameof(lensLength)} {lensLength.Value} is not positive, so it was left unchanged");

        if (boxMin is null != boxMax is null)
            return Failure(ToolError.BadArgument, "boxMin and boxMax must be supplied together", "Pass both corners, or neither");

        if (boxMin is not null && boxMax is not null)
        {
            BoundingBox bb = new((Point3d)boxMin, (Point3d)boxMax);
            if (bb.IsValid)
                vp.ZoomBoundingBox(bb);
            else
                return Failure(ToolError.BadArgument, "boxMin/boxMax do not form a valid bounding box.");
        }

        view?.Redraw();

        return Success(ContentBlock.CreateText("Camera updated."), coerced.Guidance);
    }

    // Points the camera from location at target. CRhinoViewport.SetCameraLocation and SetTarget each
    // move one point and leave the direction alone, so calling them in turn moved the camera without
    // turning it toward the target: an orbit lost the model after its first step.
    //   location and target: look from location at target.
    //   target only: turn to look at target from where the camera is.
    //   location only: move there, looking the same way (the target moves with the camera).
    internal static IToolResult? Aim(RhinoViewport vp, Vector3d? location, Vector3d? target)
    {
        if (target is null)
        {
            if (location is not null)
                vp.SetCameraLocation((Point3d)location, true);
            return null;
        }

        Point3d to = (Point3d)target;
        Point3d from = location is null ? vp.CameraLocation : (Point3d)location;
        if (from.DistanceTo(to) <= RhinoMath.ZeroTolerance)
            return Failure(ToolError.BadArgument, "The camera location and target are the same point", "Pass a target away from the camera location");

        vp.SetCameraLocations(to, from);
        return null;
    }
}
