using System.Drawing;
using System.Drawing.Imaging;
using System.IO;

using Rhino.Display;
using Rhino.DocObjects;
using Rhino.Geometry;

namespace Rhino.AI.Tools;

// TODO : It might make sense to offer a model call from this tool.
//        A smaller, simpler model may be able to summarise what is in the image for the Agent

[McpServerToolType]
internal static class GetViewportImageTool
{

    [McpServerTool("get_viewport_image", "Capture Viewport Image", false, false)]
    [Description("Capture the active Rhino viewport as JPG; a headless document is captured from its own camera, which set_camera and the zoom tools move. The view, display mode and camera options apply to this capture only: every capture starts from the user's current view and leaves it unchanged (use set_camera to change what the user sees). Returns the image plus a JSON metadata block describing the camera used, display mode, framed scene bounds, and on-screen object count; use the metadata to diagnose empty/off-screen captures without re-shooting.")]
    public static IToolResult GetViewportImage(
        RhinoDoc doc,
        [Description("Image width pixels (default 480) (max 1280) increase sparingly")] int width = 480,
        [Description("Image height pixels (default 270) (max 720) increase sparingly")] int height = 270,
        [Description("Standard view: top, bottom, left, right, front, back, perspective")] string? view = null,
        [Description("Display mode by English name: Wireframe, Shaded, Rendered, Ghosted, X-Ray, Technical, Artistic, Pen, Monochrome, Arctic, Raytraced")] string? displayMode = null,
        [Description("Camera position {x,y,z}")] Vector3d? cameraLocation = null,
        [Description("Camera look-at point {x,y,z}")] Vector3d? target = null,
        [Description("Frame this bounding box (min corner). Pair with boxMax. Replaces zoom — agent supplies what to frame, tool computes how far back to stand.")] Vector3d? boxMin = null,
        [Description("Frame this bounding box (max corner). Pair with boxMin.")] Vector3d? boxMax = null,
        [Description("Magnification factor: >1 zoom in, 0<x<1 zoom out. Applied after boxMin/boxMax if both supplied.")] double? zoom = null)
    {
        if (width <= 0)
            return Failure(ToolError.BadArgument, $"{nameof(width)} was {width}", $"Pass a {nameof(width)} greater than 0.");

        if (height <= 0)
            return Failure(ToolError.BadArgument, $"{nameof(height)} was {height}", $"Pass a {nameof(height)} greater than 0.");

        if (zoom is <= 0)
            return Failure(ToolError.BadArgument, $"{nameof(zoom)} was {zoom}", $"Pass a {nameof(zoom)} greater than 0: above 1 zooms in, below 1 zooms out.");

        Coercions coerced = new();
        width = coerced.Clamp(nameof(width), width, 1, 1280);
        height = coerced.Clamp(nameof(height), height, 1, 720);

        CaptureOptions options = new(view, displayMode, cameraLocation, target, boxMin, boxMax, zoom);
        return doc.IsHeadless
            ? CaptureHeadless(doc, width, height, options, coerced)
            : CaptureActiveView(doc, width, height, options, coerced);
    }

    private sealed record CaptureOptions(
        string? View,
        string? DisplayMode,
        Vector3d? CameraLocation,
        Vector3d? Target,
        Vector3d? BoxMin,
        Vector3d? BoxMax,
        double? Zoom);

    private static IToolResult CaptureActiveView(RhinoDoc doc, int width, int height, CaptureOptions options, Coercions coerced)
    {
        RhinoView? activeView = doc.Views.ActiveView;
        if (activeView is null)
            return Failure(ToolError.RH_View_NotFound, guidance: "Ask the user to open a viewport");

        Bitmap? bitmap = null;
        CaptureMetadata? meta = null;

        RhinoViewport vp = activeView.ActiveViewport;
        DisplayModeDescription? userMode = vp.DisplayMode;
        vp.PushViewProjection();

        try
        {
            if (ApplyOptions(vp, options, coerced) is { } failure)
                return failure;

            activeView.Redraw();

            DisplayPipeline pipeline = activeView.DisplayPipeline;
            meta = GatherMetadata(doc, vp, width, height, bb => pipeline is not null && pipeline.IsVisible(bb));

            // Claude likes to "see" GH script creations, which is made impossible with this check
            // Whilst a GH is open or has components could be checked, other 3rd party plugins may also create phantom objects
            // if (meta.VisibleObjectCount == 0)
            // {
            //     return Failure(
            //         ToolError.RH_Nothing_Visible,
            //         ContentBlock.CreateText(SerializeResult(meta)),
            //         "No document objects intersect the view frustum",
            //         "Camera/target may be off the model. See metadata.scene.boundingBox for where geometry actually lives.");
            // }

            // Without an explicit mode the capture is drawn in the mode of the last frame Rhino painted, not the one set above.
            Size size = new(width, height);
            bitmap = vp.DisplayMode is { } mode
                ? activeView.CaptureToBitmap(size, mode)
                : activeView.CaptureToBitmap(size);
        }
        catch (Exception ex)
        {
            return Failure(ToolError.Exception, ContentBlock.CreateText(SerializeResult(meta)), $"Capture failed: {ex.Message}");
        }
        finally
        {
            // A capture is a look, not a move: changing the view the user is looking at is set_camera's job.
            vp.PopViewProjection();
            if (userMode is not null && vp.DisplayMode?.Id != userMode.Id)
                vp.DisplayMode = userMode;
            activeView.Redraw();
        }

        return Encode(bitmap, meta, coerced, null);
    }

    // A headless document has no view to capture: shoot a copy of its camera (HeadlessCamera)
    // through ViewCaptureSettings, which draws offscreen (Vulkan on Linux, Metal on macOS,
    // Direct3D on Windows). Adjusting the copy leaves the camera where it was, as above.
    private static IToolResult CaptureHeadless(RhinoDoc doc, int width, int height, CaptureOptions options, Coercions coerced)
    {
        Bitmap? bitmap = null;
        CaptureMetadata? meta = null;
        Size size = new(width, height);

        try
        {
            using RhinoViewport shot = HeadlessCamera.ShotFrom(doc, size);
            if (ApplyOptions(shot, options, coerced) is { } failure)
                return failure;

            // A view's display pipeline fits the near and far planes to the scene before each frame,
            // and IsVisible tests against them; a viewport without a view has to be fitted here.
            BoundingBox scene = HeadlessCamera.SceneBounds(doc);
            if (scene.IsValid)
                shot.SetClippingPlanes(scene);

            meta = GatherMetadata(doc, shot, width, height, shot.IsVisible);

            using ViewCaptureSettings settings = new();
            settings.Document = doc;
            settings.Resolution = 72.0;
            settings.SetLayout(size, new Rectangle(0, 0, width, height));
            settings.SetViewport(shot);
            settings.RasterMode = true;
            settings.DrawBackground = true;
            settings.DrawGrid = true;
            settings.DrawAxis = true;
            bitmap = ViewCapture.CaptureToBitmap(settings);
        }
        catch (Exception ex)
        {
            return Failure(ToolError.Exception, ContentBlock.CreateText(SerializeResult(meta)), $"Capture failed: {ex.Message}");
        }

        return Encode(bitmap, meta, coerced,
            "Headless capture draws offscreen with the GPU. On Linux it needs a Vulkan driver: on a machine without a GPU, " +
            "install Mesa's software driver (the mesa-vulkan-drivers package).");
    }

    // The view, display mode and camera options, applied to the viewport being captured.
    private static IToolResult? ApplyOptions(RhinoViewport vp, CaptureOptions options, Coercions coerced)
    {
        if (!String.IsNullOrEmpty(options.View))
        {
            DefinedViewportProjection proj = ParseProjection(options.View);
            if (proj == DefinedViewportProjection.None)
                return Failure(ToolError.BadArgument, $"Unknown view: {options.View}");

            vp.SetProjection(proj, null, false);
        }

        if (!String.IsNullOrEmpty(options.DisplayMode))
        {
            DisplayModeDescription? mode = FindDisplayMode(options.DisplayMode);
            if (mode is null)
                return Failure(ToolError.BadArgument, $"Unknown display mode: {options.DisplayMode}");

            vp.DisplayMode = mode;
        }

        if (SetCameraTool.Aim(vp, options.CameraLocation, options.Target) is { } aimFailure)
            return aimFailure;

        if (options.BoxMin is null != options.BoxMax is null)
            return Failure(ToolError.BadArgument, "boxMin and boxMax must be supplied together", "Pass both corners, or neither");

        if (options.BoxMin is not null && options.BoxMax is not null)
        {
            BoundingBox bb = new((Point3d)options.BoxMin, (Point3d)options.BoxMax);
            if (!bb.IsValid)
                return Failure(ToolError.BadArgument, "boxMin/boxMax do not form a valid bounding box.");

            vp.ZoomBoundingBox(bb);
        }

        if (options.Zoom.HasValue)
        {
            vp.Magnify(options.Zoom.Value, true);

            double magnified = vp.Camera35mmLensLength;
            double bounded = coerced.Clamp(
                $"the lens length {nameof(options.Zoom).ToLowerInvariant()} produced",
                magnified,
                SetCameraTool.LensMinimum,
                SetCameraTool.LensMaximum);

            if (bounded != magnified)
                vp.Camera35mmLensLength = bounded;
        }

        return null;
    }

    private static IToolResult Encode(Bitmap? bitmap, CaptureMetadata? meta, Coercions coerced, string? failureGuidance)
    {
        if (bitmap is null)
            return Failure(ToolError.Failed, ContentBlock.CreateText(SerializeResult(meta)), "Could not capture image", failureGuidance);

        using MemoryStream ms = new();
        bitmap.Save(ms, ImageFormat.Jpeg);
        bitmap.Dispose();

        return Success(
            [
                ContentBlock.CreateText(SerializeResult(meta)),
                ContentBlock.CreateImage(ms.ToArray(), "image/jpeg"),
            ],
            coerced.Guidance);
    }

    private sealed class CaptureMetadata(GetContextTool.ViewportSummary viewport)
    {
        public GetContextTool.ViewportSummary Viewport { get; } = viewport;
        public int ImageWidth { get; set; }
        public int ImageHeight { get; set; }
        public BoundingBox SceneBoundingBox { get; set; } = BoundingBox.Empty;
        public int VisibleObjectCount { get; set; }
        public int TotalObjectCount { get; set; }
    }

    private static CaptureMetadata GatherMetadata(RhinoDoc doc, RhinoViewport vp, int width, int height, Func<BoundingBox, bool> isVisible)
    {
        CaptureMetadata meta = new(GetContextTool.SummarizeViewport(vp))
        {
            ImageWidth = width,
            ImageHeight = height,
        };

        BoundingBox sceneBox = BoundingBox.Empty;
        int total = 0;
        int visible = 0;

        ObjectEnumeratorSettings settings = new()
        {
            ActiveObjects = true,
            HiddenObjects = false,
            LockedObjects = true,
            DeletedObjects = false,
            VisibleFilter = true,
        };

        foreach (RhinoObject obj in doc.Objects.GetObjectList(settings))
        {
            BoundingBox bb = obj.Geometry.GetBoundingBox(true);
            if (!bb.IsValid)
                continue;
            total++;
            sceneBox.Union(bb);
            if (isVisible(bb))
                visible++;
        }

        meta.SceneBoundingBox = sceneBox;
        meta.TotalObjectCount = total;
        meta.VisibleObjectCount = visible;
        return meta;
    }

    private static string SerializeResult(CaptureMetadata? meta)
    {
        var payload = new
        {
            metadata = meta is null ? null : new
            {
                viewport = new
                {
                    name = meta.Viewport.Name,
                    displayMode = meta.Viewport.DisplayMode,
                    projection = meta.Viewport.Camera.Projection,
                    width = meta.ImageWidth,
                    height = meta.ImageHeight,
                },
                camera = new
                {
                    location = meta.Viewport.Camera.Location,
                    target = meta.Viewport.Camera.Target,
                    up = meta.Viewport.Camera.Up,
                    lensLength = meta.Viewport.Camera.LensLength,
                },
                scene = new
                {
                    boundingBox = meta.SceneBoundingBox.IsValid ? new
                    {
                        min = GetContextTool.XYZ(meta.SceneBoundingBox.Min),
                        max = GetContextTool.XYZ(meta.SceneBoundingBox.Max),
                    } : null,
                    visibleObjectCount = meta.VisibleObjectCount,
                    totalObjectCount = meta.TotalObjectCount,
                },
            },
        };
        return JsonSerializer.Serialize(payload);
    }

    private static DefinedViewportProjection ParseProjection(string s) => s.ToLowerInvariant() switch
    {
        "top" => DefinedViewportProjection.Top,
        "bottom" => DefinedViewportProjection.Bottom,
        "left" => DefinedViewportProjection.Left,
        "right" => DefinedViewportProjection.Right,
        "front" => DefinedViewportProjection.Front,
        "back" => DefinedViewportProjection.Back,
        "perspective" => DefinedViewportProjection.Perspective,
        _ => DefinedViewportProjection.None,
    };

    private static DisplayModeDescription? FindDisplayMode(string name)
    {
        foreach (DisplayModeDescription mode in DisplayModeDescription.GetDisplayModes())
        {
            if (string.Equals(mode.EnglishName, name, StringComparison.OrdinalIgnoreCase))
                return mode;
        }
        return null;
    }
}
