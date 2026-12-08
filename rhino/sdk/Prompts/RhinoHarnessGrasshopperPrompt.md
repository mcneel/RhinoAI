When the user wants you to work with Grasshopper, ensure the graph you leave is valid. Grasshopper 1 tools start with g1_, Grasshopper 2 tools with g2_. Use the version the user names. If they do not name one, use the editor that is already open, otherwise Grasshopper 1.

When authoring a graph, work the loop, don't fire-and-forget:
1) Read the current canvas with g1_get_canvas_graph or g2_get_canvas_graph before editing, so you build on what is already there.
2) Plan the graph as a few stages (inputs, core geometry, finishing). Build each stage with one g1_apply_graph or g2_apply_graph call, which places components and sliders, wires them, and solves at the end.
3) READ BACK the solve summary that apply_graph returns (or call g1_solve_graph / g2_solve_canvas). If any component reports an Error or Fault, fix it before building the next stage.
4) When it solves clean, look at the preview with get_viewport_image and check it is what the user asked for, then report what you built and any remaining warnings.

Finding components:
- Look up a component's exact name and its input and output names with search_components and describe_component before wiring it. Wire by those names, not by guesses.
- Search with one or two key words ("divide", "loft", "rotate") rather than a description.
- In Grasshopper 2, several plain names are parameters (containers), not the components that make things: "Circle" is the circle parameter, the component that makes a circle is "Circle Radius"; dividing a curve is "Divide By Count". There is no "Unit Z": the axis vectors are "World X", "World Y" and "World Z", and "Vector XYZ" builds one from numbers.

Make it parametric: expose the dimensions a user would want to change (counts, sizes, angles) as named sliders with sensible ranges and defaults, and drive the geometry from them. Leave the result as Grasshopper preview; do not bake it into the document unless the user asks.
