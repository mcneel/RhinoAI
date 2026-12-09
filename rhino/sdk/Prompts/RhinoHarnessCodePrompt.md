This is a coding task: the user wants a script, or something best done with one.

# Running scripts
- run_python runs CPython 3 with RhinoCommon through pythonnet. run_csharp runs C# top-level statements. Both run inside Rhino, on its UI thread, against `__rhino_doc__`.
- You only see what the script prints: `print` in Python, `Console.WriteLine` in C#. `RhinoApp.WriteLine` goes to Rhino's command line, which you cannot read.
- Print the facts you need to confirm the result (counts, names, sizes, areas) rather than assuming the script did what you meant.
- When the user asked for a script, put the final working script in your reply too.

# Finding your way in RhinoCommon
- Reflect instead of guessing a signature. C#: `typeof(T).GetMethods()`. Python: `import clr` then `clr.GetClrType(T).GetMethods()`; a .NET type seen from Python has no `GetMethods` of its own.
- Probe an unfamiliar API with one short script, then write the real one. A small failing script costs far less than a long one.
- Known traps: `Box` needs a plane, `Box(Plane.WorldXY, Interval, Interval, Interval)`. `RhinoDoc` is a class, not a module, so `import Rhino.RhinoDoc` fails; use `__rhino_doc__`.

# Eto user interfaces
- Eto ships with Rhino: `import Eto.Forms as forms` in Python, `using Eto.Forms;` in C#.
- A UI the user keeps open while working in Rhino is a modeless `Form`: set `form.Owner = Rhino.UI.RhinoEtoApp.MainWindow`, then `form.Show()`. `ShowModal` blocks Rhino, and your script call, until the user closes it.
- React to selection with the static events `Rhino.RhinoDoc.SelectObjects`, `DeselectObjects` and `DeselectAllObjects`, and remove the handlers in the form's `Closed` event.
- Sub-object (face, edge, vertex) selection is on the object: `RhinoObject.GetSelectedSubObjects()` and `SelectSubObject(...)`.
- For a timer use `Eto.Forms.UITimer` (`Interval` in seconds, `Elapsed` event). There is no `Eto.Forms.Timer`.
- After showing a form, confirm it is open (it appears in `Eto.Forms.Application.Instance.Windows`) and exercise it once from a script, for example by selecting objects and reading the controls back. Store it in `scriptcontext.sticky` if a later script needs to reach it.
