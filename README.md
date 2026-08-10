# cuboidy-godot

A Godot 4 addon for the [Cuboidy](https://github.com/) voxel model format, and
a demo project that exercises it.

```
addons/cuboidy/     the addon. Depends on the `Cuboidy` C# library, nothing else
demo/               a scene that draws a fox. Not part of the addon
demo/models/fox/    a COPY of cuboidy/models/fox — Godot cannot reach outside res://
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

The demo also renders one frame and quits, which is how a change to either
conversion below gets checked against a picture rather than against a feeling:

```sh
godot --path . --resolution 1280x800 -- --screenshot=shot.png --at=0.3
```

`--at` pauses the clip at a given second. Without it the capture lands wherever
frame timing put it, and two such stills differ whether or not anything broke.

## Status

Drawing and animation both work. A package loads, every resolved part becomes
a `MeshInstance3D`, and `Clip` / `Time` / `Playing` / `Speed` on the node play
a §6.3 clip — in the editor viewport too, since the node is `[Tool]`.

Not yet here, in the order it is wanted:

- **An `EditorImportPlugin`.** Until it exists, a model is read through
  `System.IO` from a globalized `res://` path, which holds in the editor and in
  a debug run and stops holding the moment the model is inside an exported
  `.pck`. This is the one thing between here and a shipping game.
- **Sockets.** `CuboidyModel.PublishedSocketFrame` is there; a `Node3D` marker
  per socket is not.
- **`plugin.cfg`.** `[GlobalClass]` is enough to register the node type, so
  there is nothing for an `EditorPlugin` to do until the import plugin needs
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
