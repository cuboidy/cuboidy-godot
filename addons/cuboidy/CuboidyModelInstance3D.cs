// The runtime node: point it at a Cuboidy package directory and it draws.
//
// `[GlobalClass]` puts it in the Add Node dialog on its own, so there is no
// `plugin.cfg` here yet. One arrives with the `EditorImportPlugin`, which is
// the first thing in this addon that an EditorPlugin actually has to register.

using System.Collections.Generic;
using Godot;
using Cub = Cuboidy;
using CubRt = Cuboidy.Runtime;

namespace CuboidyGodot;

[Tool]
[GlobalClass]
public partial class CuboidyModelInstance3D : Node3D
{
    private string _modelPath = string.Empty;
    private float _voxelSize = 1f;
    private Node3D? _rig;
    private readonly Dictionary<string, MeshInstance3D> _parts = new();

    // A package is a DIRECTORY — the one holding `cuboidy.json` (SPEC §3) —
    // not a file, so the inspector offers a folder picker.
    [Export(PropertyHint.Dir)]
    public string ModelPath
    {
        get => _modelPath;
        set
        {
            _modelPath = value;
            if (IsNodeReady()) Rebuild();
        }
    }

    // A model is authored in voxels; a Godot scene is in metres. This is the
    // conversion, and it lives on the rig rather than in the mesh so that
    // changing it costs nothing.
    [Export(PropertyHint.Range, "0.001,1,0.001,or_greater")]
    public float VoxelSize
    {
        get => _voxelSize;
        set
        {
            _voxelSize = value;
            if (_rig is not null) _rig.Scale = Vector3.One * _voxelSize;
        }
    }

    // Null until a package has loaded. Exposed because a caller that wants
    // `Pose`, `Clips` or `PublishedSocketFrame` needs the model itself — this
    // node is a renderer, not a wrapper around the whole library.
    public CubRt.CuboidyModel? Model { get; private set; }

    public override void _Ready() => Rebuild();

    public void Rebuild()
    {
        Clear();
        if (string.IsNullOrEmpty(_modelPath)) return;

        // `PackageLoader` reads through `System.IO`, so it needs a real
        // filesystem path. That holds in the editor and in a debug run and
        // stops holding once the model is inside an exported `.pck` — which is
        // what the import plugin is for.
        string directory = ProjectSettings.GlobalizePath(_modelPath);
        Cub.Result<CubRt.CuboidyModel> loaded = CubRt.CuboidyModel.Load(directory);
        if (!loaded.Ok)
        {
            GD.PushError($"cuboidy: cannot load '{_modelPath}': [{loaded.Code}] {loaded.Message}");
            return;
        }

        CubRt.CuboidyModel model = loaded.Value;
        Model = model;

        // `Load` fails only on the MANIFEST. Everything it referenced and
        // could not read comes back here, and a part with no shape is simply
        // absent from `Placements` — so without this the model would draw
        // short and say nothing about it.
        foreach (Cub.ProjectDiagnostic diagnostic in model.Project.Diagnostics)
        {
            GD.PushWarning($"cuboidy: {_modelPath}: {diagnostic}");
        }

        foreach (Cub.UnresolvedPart unresolved in model.Project.Unresolved)
        {
            GD.PushWarning(
                $"cuboidy: {_modelPath}: part '{unresolved.Name}' has no shape: {unresolved.Message}");
        }

        // The rig is FLAT: `Placements` already returns WORLD transforms, so
        // nesting the parts the way the manifest nests them would apply every
        // parent's transform a second time.
        _rig = new Node3D { Name = "Rig", Scale = Vector3.One * _voxelSize };
        AddChild(_rig);

        foreach (CubRt.Placement placement in model.Placements())
        {
            var instance = new MeshInstance3D
            {
                Name = placement.Name,
                Mesh = CuboidyMeshBuilder.Build(model.BuildMesh(placement.Name)),
            };
            _rig.AddChild(instance);
            _parts[placement.Name] = instance;
        }

        ApplyPose(null);
    }

    // Null is the rest pose — the library treats "no poses" as rest
    // everywhere, so a still renderer and an animated one run the same code.
    public void ApplyPose(IReadOnlyDictionary<string, CubRt.Pose>? poses)
    {
        if (Model is null) return;

        foreach (CubRt.Placement placement in Model.Placements(poses))
        {
            if (!_parts.TryGetValue(placement.Name, out MeshInstance3D? instance)) continue;
            instance.Transform = TransformOf(placement);
            // §6.5 visibility. Cheap to honour and invisible when it is
            // missing, which is exactly the kind of thing a port drops.
            instance.Visible = placement.Visible;
        }
    }

    // One box per drawn part, in this node's own space, NOT merged.
    //
    // Unmerged because an articulated model is mostly air: a fox is four thin
    // legs, a thin tail and a body, and the box around all of them is roughly
    // twice the volume of their union. A camera fitted to the merged box
    // frames the empty corners along with the animal.
    //
    // Tighter than `CuboidyModel.WorldBounds` for a second, independent
    // reason: that one measures each part's DECLARED size, so a part whose
    // voxels do not fill its grid — which is most of them — is over-counted.
    // These are the boxes around what was actually built.
    public IReadOnlyList<Aabb> PartBounds()
    {
        var boxes = new List<Aabb>();
        if (_rig is null) return boxes;

        foreach (MeshInstance3D instance in _parts.Values)
        {
            if (!instance.Visible) continue;
            // A part every one of whose faces was culled builds an empty mesh,
            // and an empty `Aabb` sits at the origin — including it would drag
            // the framing toward a point nothing is drawn at.
            if (instance.Mesh is ArrayMesh mesh && mesh.GetSurfaceCount() == 0) continue;

            // The parts hang off the rig, so its `VoxelSize` scale is applied
            // on the way out.
            boxes.Add(_rig.Transform * (instance.Transform * instance.GetAabb()));
        }

        return boxes;
    }

    // `PartBounds` merged: the single box the whole model occupies.
    public Aabb VisualBounds()
    {
        Aabb? box = null;
        foreach (Aabb part in PartBounds()) box = box is null ? part : box.Value.Merge(part);
        return box ?? new Aabb();
    }

    // SPEC §7.7, as one transform. A part-local point v lands at
    //
    //     world.Pos + rotate(world.Quat, (v - pivot) * scale)
    //
    // which is `basis * v + (world.Pos - basis * pivot)` with `basis = R * S`.
    //
    // The scale multiplies BEFORE the rotation, on the pivot-relative offset,
    // so it is post-multiplied into the basis rather than set on the node's
    // `Scale`. And it stays on this part: §7.7 says scale does not propagate
    // to children, which the flat rig already guarantees.
    private static Transform3D TransformOf(CubRt.Placement placement)
    {
        CubRt.Quat q = placement.World.Quat;
        // (x, y, z, w) on both sides — the library keeps the SPEC's component
        // order precisely so this needs no rearranging.
        var rotation = new Basis(new Quaternion((float)q.X, (float)q.Y, (float)q.Z, (float)q.W));
        var scale = new Vector3(
            (float)placement.Scale.X, (float)placement.Scale.Y, (float)placement.Scale.Z);
        Basis basis = rotation * Basis.FromScale(scale);

        var pivot = new Vector3(
            (float)placement.Pivot.X, (float)placement.Pivot.Y, (float)placement.Pivot.Z);
        var position = new Vector3(
            (float)placement.World.Pos.X,
            (float)placement.World.Pos.Y,
            (float)placement.World.Pos.Z);

        return new Transform3D(basis, position - basis * pivot);
    }

    private void Clear()
    {
        Model = null;
        _parts.Clear();
        if (_rig is null) return;

        // Removed before it is freed, so a rebuild in the same frame does not
        // briefly have two rigs — `QueueFree` alone runs at the end of it.
        // Nothing here is ever given an `Owner`, which is what keeps generated
        // nodes out of the saved `.tscn` while `[Tool]` builds them in the
        // editor.
        RemoveChild(_rig);
        _rig.QueueFree();
        _rig = null;
    }
}
