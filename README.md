# cuboidy-godot

A Godot 4 addon for the [Cuboidy](https://github.com/cuboidy/cuboidy) voxel
model format, and a demo project that exercises it.

**The addon is not developed here.** Its source is `godot/addons/cuboidy/` in
the cuboidy repository, with its tests; `addons/cuboidy/` and `demo/models/`
here are written from it by `python godot/publish.py` there, one way, and are
not edited in this repository. A fix to the addon goes to cuboidy and is
published; this repository is the demo, and what the Godot Asset Library
takes (it wants `addons/` at a repository root).

```
addons/cuboidy/     the addon. Depends on the `Cuboidy` C# library, nothing else
demo/Demo.tscn      a viewer: pick any of the models, pick a clip, play it
demo/Sockets.tscn   a knight walking with a sword on its §6.12 `weapon` socket
demo/models/        COPIES of all nine cuboidy/models — Godot cannot reach
                    outside res://
```

The split is one-directional and worth keeping that way: `demo/` may reference
`addons/`, and `addons/` references nothing outside itself. A grep for `demo`
under `addons/` should stay empty — that is what makes the addon installable on
its own even though it is developed inside a project that also has a demo.

## Running it

Godot 4.7 **.NET/mono** build, and a sibling checkout of the `cuboidy`
repository — `CuboidyGodot.csproj` reaches it by relative path:

```
Documents/
  cuboidy/          the format, the reference implementation, the C# library
  cuboidy-godot/    this
```

```sh
dotnet build CuboidyGodot.csproj
godot --path . demo/Demo.tscn
```

Being C#, this addon reaches Godot's .NET build only. The standard build and
the web export are out of range, which is the trade the C# library's plan
document records and accepts.

Drag to turn the model, wheel to zoom, right- or middle-drag to pan, `F` to
re-fit the camera to whatever is on screen, `Space` to play or pause, `G` for
the ground grid. The sidebar picks the model and the clip and scrubs the time;
its model list is read off `demo/models/`, so a package dropped in there turns
up in it.

The grid sits on `y = 0` — the plane a package is authored against, so a koi
that swims above it and a knight that stands on it are each saying something —
and its squares are a whole number of voxels, chosen per model so that a
nine-voxel orrery and a sixty-six-voxel windmill both get a readable one.

The demo also renders one frame and quits, which is how a change to either
conversion below gets checked against a picture rather than against a feeling:

```sh
godot --path . --resolution 1280x800 -- --screenshot=shot.png --at=0.3 --yaw=270 --pitch=0
```

`--at` pauses the clip at a given second. Without it the capture lands wherever
frame timing put it, and two such stills differ whether or not anything broke.
`--yaw` and `--pitch` aim the camera: `--yaw=270 --pitch=0` is the view
`cuboidy-snap` calls `side`, which is what makes the two renderers comparable.

## Status

Drawing, animation and sockets all work. A package loads, every resolved part
becomes a `MeshInstance3D`, `Clip` / `Time` / `Playing` / `Speed` play a §6.3
clip — in the editor viewport too, since the node is `[Tool]` — and every
§6.12 published socket becomes a `Node3D` that `Socket(name)` hands back for a
guest to be attached to.

Models are read through Godot's `FileAccess`, so `ModelPath` may be `res://`,
`user://` or an absolute path, and a `res://` model keeps working once it is
inside an exported `.pck` — verified by packing a model with `PCKPacker` under
a path that exists nowhere on disk and reading it back.

One thing there is untested, because it is about the EXPORTER rather than the
reader: whether Godot puts loose `.json` files into the `.pck` by default, or
whether `*.json` has to be added to the export preset's non-resource filter.
Godot runs no import step on them — there are no `.import` sidecars beside the
models — so check it against a real export before shipping a game with this.

Not yet here, in the order it is wanted:

- **An `EditorImportPlugin`.** No longer needed to reach a `.pck`, so what is
  left for it is baking — a resolved model as a Godot resource, so the runtime
  parses no JSON and builds no mesh at load. Worth doing when a model is big
  enough to notice, not before. Note that a Godot importer hooks a FILE
  EXTENSION and a Cuboidy package is a DIRECTORY, so it would have to claim
  `.json` or require SPEC §13's packed `.cuboidy` form.
- **`plugin.cfg`.** `[GlobalClass]` is enough to register the node type, so
  there is nothing for an `EditorPlugin` to do until something needs
  registering.

## Notes for anyone changing the addon

The Cuboidy library is engine-neutral on purpose and this addon is the only
thing here that knows about a GPU. Two conversions live in
`CuboidyMeshBuilder`, and both are silent when wrong:

- **Winding.** §7.4 faces are counter-clockwise seen from outside; Godot's
  front faces are clockwise. Get it backwards and the model renders inside-out.
- **Color space.** §7.4 colors are sRGB and Godot's renderer is linear.

And one in `CuboidyModelInstance3D`: §7.7 scale applies to the pivot-relative
offset *before* the rotation and does not propagate to children, which is why
the rig is a flat list of parts rather than the manifest's tree.

`CuboidyPackageReader` is a third: it replicates `PackageLoader.LoadDirectory`
step for step over `FileAccess`, and the library's own comments are the
specification for what those steps have to be. The subtle one is that it reads
BYTES and decodes them itself rather than calling `FileAccess.GetAsText` —
SPEC §9 forbids a byte-order mark, and the reference enforces that only by the
JSON parser choking on the U+FEFF, so a reader that strips it accepts what
every other implementation rejects. If that file changes, check it the way it
was checked here: load the same package through `CuboidyModel.Load` and
through this reader, with and without a BOM, and compare the error codes.
