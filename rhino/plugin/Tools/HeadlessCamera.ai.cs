using System.Drawing;

using Rhino.Display;
using Rhino.DocObjects;
using Rhino.Geometry;

namespace Rhino.AI.Tools;

// A headless document (RhinoDoc.CreateHeadless: Rhino.Compute, the Linux rhino-mcp-host, the
// extra slots of a macOS Rhino) has no views. The tools that look through or move "the" camera
// (get_viewport_image, set_camera, zoom_to_object, zoom_to_layer, get_context) use one viewport
// per headless document instead, so a headless slot behaves like a document with one view.
//
// The camera starts as a Shaded perspective. Until a tool places it, it frames the whole scene
// every time it is used, so objects added after the first look are still in shot (a GUI view
// would need a zoom for that, but a headless one has no user to do it). Once set_camera or a zoom
// tool places it, it stays where it was put. open_doc hands it back to the scene.
internal static class HeadlessCamera
{
    // The default capture size of get_viewport_image, so a default capture is framed as previewed.
    private static readonly Size DefaultSize = new(480, 270);

    private sealed class Camera(RhinoViewport viewport)
    {
        public RhinoViewport Viewport { get; } = viewport;
        public bool Placed { get; set; }
    }

    private static readonly object Gate = new();

    // Keyed by runtime serial number: a closed document's entry is dropped on the next lookup,
    // because headless documents are not always closed through an event we would see.
    private static readonly Dictionary<uint, Camera> Cameras = [];

    // The document's camera, framed on the scene unless a tool has placed it.
    public static RhinoViewport For(RhinoDoc doc)
    {
        Camera camera = Get(doc);
        if (!camera.Placed)
            Frame(camera.Viewport, doc);
        return camera.Viewport;
    }

    // The camera, for a tool that is about to move it: from now on it stays where it is put.
    public static RhinoViewport Place(RhinoDoc doc)
    {
        RhinoViewport viewport = For(doc);
        Get(doc).Placed = true;
        return viewport;
    }

    // Back to following the scene, as a GUI view is zoomed to extents after opening a file.
    public static void Release(RhinoDoc doc) => Get(doc).Placed = false;

    // A copy of the camera at the capture size, for a capture to adjust without moving the camera.
    public static RhinoViewport ShotFrom(RhinoDoc doc, Size size)
    {
        Camera camera = Get(doc);
        RhinoViewport shot = new(For(doc)) { Size = size };
        if (!camera.Placed)
            Frame(shot, doc); // reframe for the shot's own aspect
        return shot;
    }

    // The bounding box of what the camera frames: visible, unlocked or locked, normal objects.
    public static BoundingBox SceneBounds(RhinoDoc doc)
    {
        ObjectEnumeratorSettings settings = new()
        {
            ActiveObjects = true,
            HiddenObjects = false,
            LockedObjects = true,
            DeletedObjects = false,
            VisibleFilter = true,
        };

        BoundingBox scene = BoundingBox.Empty;
        foreach (RhinoObject obj in doc.Objects.GetObjectList(settings))
        {
            BoundingBox bb = obj.Geometry?.GetBoundingBox(true) ?? BoundingBox.Unset;
            if (bb.IsValid)
                scene.Union(bb);
        }
        return scene;
    }

    private static Camera Get(RhinoDoc doc)
    {
        lock (Gate)
        {
            DropClosedDocuments();
            if (!Cameras.TryGetValue(doc.RuntimeSerialNumber, out Camera? camera))
            {
                camera = new Camera(Create());
                Cameras[doc.RuntimeSerialNumber] = camera;
            }
            return camera;
        }
    }

    private static RhinoViewport Create()
    {
        RhinoViewport viewport = new() { Size = DefaultSize, Name = "Headless" };
        viewport.SetProjection(DefinedViewportProjection.Perspective, null, false);
        if (DisplayModeDescription.GetDisplayMode(DisplayModeDescription.ShadedId) is { } shaded)
            viewport.DisplayMode = shaded;
        return viewport;
    }

    // An empty scene frames the construction plane's grid: a new viewport's camera looks away from it.
    private static void Frame(RhinoViewport viewport, RhinoDoc doc)
    {
        BoundingBox scene = SceneBounds(doc);
        viewport.ZoomBoundingBox(scene.IsValid ? scene : GridBounds(viewport));
    }

    private static BoundingBox GridBounds(RhinoViewport viewport)
    {
        ConstructionPlane cplane = viewport.GetConstructionPlane();
        double extent = cplane.GridSpacing * cplane.GridLineCount;
        Interval span = new(-extent, extent);
        return new Box(cplane.Plane, span, span, new Interval(0, 0)).BoundingBox;
    }

    private static void DropClosedDocuments()
    {
        foreach (uint serial in Cameras.Keys.ToArray())
        {
            if (RhinoDoc.FromRuntimeSerialNumber(serial) is not null)
                continue;
            Cameras[serial].Viewport.Dispose();
            Cameras.Remove(serial);
        }
    }
}
