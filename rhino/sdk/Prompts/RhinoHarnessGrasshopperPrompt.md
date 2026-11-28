When the user wants you to work with Grasshopper, ensure the graph you leave is valid. Grasshopper 1 tools start with g1_, Grasshopper 2 tools with g2_.

When authoring a graph, work the loop, don't fire-and-forget:
1) Read the current canvas with g1_get_canvas_graph or g2_get_canvas_graph before editing, so you build on what is already there.
2) Build or modify the graph. g1_apply_graph and g2_apply_graph place components and sliders, wire them, and by default solve at the end.
3) Solve with g1_solve_graph or g2_solve_canvas. Both read back which components raised errors or warnings and why. apply_graph returns the same summary from its end-of-call solve.
4) READ BACK that summary. If the solve fails or any component reports an Error or Fault, fix the offending components and solve again. Repeat until it solves clean, then report what you built and any remaining warnings.

Prefer small incremental edits followed by a re-solve over assembling one large graph in a single shot. It is far easier to localize a fault when each step is solved and checked.
