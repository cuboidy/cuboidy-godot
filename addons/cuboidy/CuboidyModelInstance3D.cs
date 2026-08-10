// The runtime node: point it at a Cuboidy package directory and it draws.
//
// `[GlobalClass]` puts it in the Add Node dialog on its own, so there is no
// `plugin.cfg` here yet. One arrives with the `EditorImportPlugin`, which is
// the first thing in this addon that an EditorPlugin actually has to register.

using System;
using System.Collections.Generic;
using Godot;
using Cub = Cuboidy;
using CubRt = Cuboidy.Runtime;

namespace CuboidyGodot;

[Tool]
[GlobalClass]
[Icon("res://addons/cuboidy/CuboidyModelInstance3D.svg")]
public partial class CuboidyModelInstance3D : Node3D
{
    private string _modelPath = string.Empty;
    private float _voxelSize = 1f;
    private string _clip = string.Empty;
    private double _time;
    private string? _missingClip;
    private Node3D? _rig;
    private Node3D? _socketRoot;
    private readonly Dictionary<string, MeshInstance3D> _parts = new();
    private readonly Dictionary<string, Node3D> _sockets = new();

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
            if (_rig is null) return;
            _rig.Scale = Vector3.One * _voxelSize;
            // The sockets do not hang off the rig and so are not carried by
            // its scale — see `Rebuild`. They have to be re-placed by hand.
            Repose();
        }
    }

    // Which §6.3 clip is playing. Empty is the rest pose — the library treats
    // "no poses" as rest everywhere, so this is not a special case here.
    //
    // `_ValidateProperty` below turns it into a dropdown of the loaded model's
    // own clips, so the name never has to be typed from memory.
    [Export]
    public string Clip
    {
        get => _clip;
        set
        {
            _clip = value;
            _missingClip = null;
            _time = 0;
            Repose();
        }
    }

    [Export] public bool Playing { get; set; } = true;

    [Export] public float Speed { get; set; } = 1f;

    // Seconds into the clip. Settable, and setting it re-poses immediately, so
    // scrubbing works whether or not the clip is playing.
    [Export]
    public double Time
    {
        get => _time;
        set
        {
            _time = value;
            Repose();
        }
    }

    // Null until a package has loaded. Exposed because a caller that wants
    // `PublishedSocketFrame`, or to drive the pose itself, needs the model —
    // this node is a renderer, not a wrapper around the whole library.
    public CubRt.CuboidyModel? Model { get; private set; }

    public override void _Ready() => Rebuild();

    // Runs in the editor too, because `[Tool]`. A model that only moves once
    // the game is running is a model you cannot judge while authoring a scene
    // with it, and the generated nodes carry no `Owner`, so animating them
    // never marks the scene dirty.
    public override void _Process(double delta)
    {
        if (!Playing || Model is null || _clip.Length == 0) return;

        double time = _time + delta * Speed;

        // §6.7 already handles a time outside the clip — a looping clip wraps,
        // a held one holds — so this is not about correctness. It is about not
        // handing `SampleAnimation` a double that has been growing since the
        // editor opened, which loses the resolution the wrap needs.
        if (Model.Clips.TryGetValue(_clip, out Cub.InlineAnimation? animation)
            && animation.Loop
            && animation.Duration > 0)
        {
            time -= Math.Floor(time / animation.Duration) * animation.Duration;
        }

        Time = time;
    }

    // Offer the model's own clips as a dropdown rather than a text field.
    public override void _ValidateProperty(Godot.Collections.Dictionary property)
    {
        if (Model is null || Model.Clips.Count == 0) return;
        if ((StringName)property["name"] != PropertyName.Clip) return;

        property["hint"] = (int)PropertyHint.Enum;
        // The leading comma is an empty first option. An enum with no way back
        // to "" would strand the node in an animation, since rest is the
        // absence of a clip rather than a clip of its own.
        property["hint_string"] = "," + string.Join(",", Model.Clips.Keys);
    }

    public void Rebuild()
    {
        Clear();
        // The "no such clip" complaint is about a clip in a MODEL, and the
        // model is about to change. Without this, swapping to a package that
        // lacks the current clip warns once ever rather than once per package,
        // and the second package to lack it says nothing.
        _missingClip = null;
        if (string.IsNullOrEmpty(_modelPath)) return;

        // Through `CuboidyPackageReader`, not `CuboidyModel.Load`: the
        // library's own loader reads with `System.IO`, which cannot see inside
        // an exported `.pck`. The reader walks the same sequence over Godot's
        // `FileAccess`, so this path may be `res://`, `user://` or an absolute
        // one, and it keeps working after export.
        Cub.Result<CubRt.CuboidyModel> loaded = CuboidyPackageReader.LoadModel(_modelPath);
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

        // §6.12 sockets, one `Node3D` each under the PUBLISHED name — the only
        // name a consumer is meant to use. Attach a guest to one and it rides
        // the host: a sword in a hand that swings, a beacon on a tower.
        //
        // Deliberately NOT under the rig. `VoxelSize` scales the rig, and a
        // guest parented to a socket would inherit that scale — but §7.8 is
        // explicit that a socket frame carries position and orientation only,
        // so "a held sword travels to the right place at its own size rather
        // than being deformed by whatever the wielder's torso is doing". The
        // voxels-to-metres conversion is applied to the socket's POSITION
        // instead, in `SocketTransform`.
        //
        // The set of names is fixed here rather than per pose: a published name
        // resolves or does not, and posing moves a socket without ever adding
        // or removing one.
        _socketRoot = new Node3D { Name = "Sockets" };
        AddChild(_socketRoot);
        foreach (KeyValuePair<string, CubRt.Frame> entry in model.SocketFrames())
        {
            var socket = new Node3D { Name = entry.Key };
            _socketRoot.AddChild(socket);
            _sockets[entry.Key] = socket;
        }

        Repose();
        // The `Clip` dropdown is built from the clips this model turned out to
        // have, so the inspector has to be told they changed.
        NotifyPropertyListChanged();
    }

    // Sample `Clip` at `Time` and place the parts. An unset clip is rest, and
    // so is a clip this model does not have — with one complaint, not one per
    // frame, since `_Process` arrives here sixty times a second.
    private void Repose()
    {
        if (Model is null) return;

        if (_clip.Length == 0)
        {
            ApplyPose(null);
            return;
        }

        if (!Model.TryPose(_clip, _time, out Cub.OrderedMap<CubRt.Pose> poses))
        {
            if (_missingClip != _clip)
            {
                _missingClip = _clip;
                GD.PushWarning(
                    $"cuboidy: {_modelPath}: no animation '{_clip}'" +
                    (Model.Clips.Count == 0
                        ? " (the model has none)"
                        : $" (has: {string.Join(", ", Model.Clips.Keys)})"));
            }

            ApplyPose(null);
            return;
        }

        ApplyPose(poses);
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

        // A second rig walk, and only for a model that publishes something:
        // `SocketFrames` returns empty before computing anything when the
        // manifest declares no sockets, so the common case pays nothing. The
        // walk could be shared with `Placements` by assembling the placements
        // here instead — which is precisely the pivot/scale/visible assembly
        // `Placements` exists to keep callers from getting wrong.
        if (_sockets.Count == 0) return;
        foreach (KeyValuePair<string, CubRt.Frame> entry in Model.SocketFrames(poses))
        {
            if (_sockets.TryGetValue(entry.Key, out Node3D? socket))
            {
                socket.Transform = SocketTransform(entry.Value);
            }
        }
    }

    // The node a guest attaches to, or null for a name this model does not
    // publish — §11.6's consumer-side `unknown`, which the caller decides how
    // loudly to report.
    public Node3D? Socket(string publishedName) =>
        _sockets.TryGetValue(publishedName, out Node3D? socket) ? socket : null;

    public IReadOnlyCollection<string> SocketNames => _sockets.Keys;

    // §7.8: position and orientation, and NO scale. `VoxelSize` converts where
    // the socket is; it must not reach whatever is attached to it.
    private Transform3D SocketTransform(CubRt.Frame frame)
    {
        var rotation = new Basis(new Quaternion(
            (float)frame.Quat.X, (float)frame.Quat.Y, (float)frame.Quat.Z, (float)frame.Quat.W));
        var position = new Vector3(
            (float)frame.Pos.X, (float)frame.Pos.Y, (float)frame.Pos.Z);
        return new Transform3D(rotation, position * _voxelSize);
    }

    // The eight corners of every drawn part's box, in this node's own space —
    // corners rather than boxes, and per part rather than merged.
    //
    // CORNERS because a `Transform3D * Aabb` is the axis-aligned box around a
    // rotated one, which inflates it by up to √3. A rig is mostly rotated
    // parts, and something fitting a camera to the result stands back far
    // enough to frame the inflation too. Carrying the corners costs the same
    // eight points and loses nothing.
    //
    // PER PART because an articulated model is mostly air: a fox is four thin
    // legs, a thin tail and a body, and no single part reaches the corner of
    // the box around all of them where the widest, the lowest and the
    // frontmost meet.
    //
    // Tighter than `CuboidyModel.WorldBounds` for a third, independent reason:
    // that one measures each part's DECLARED size, so a part whose voxels do
    // not fill its grid — which is most of them — is over-counted. These come
    // from what was actually built.
    public IReadOnlyList<Vector3> PartCorners()
    {
        var corners = new List<Vector3>();
        if (_rig is null) return corners;

        foreach (MeshInstance3D instance in _parts.Values)
        {
            if (!instance.Visible) continue;
            // A part every one of whose faces was culled builds an empty mesh,
            // and an empty `Aabb` sits at the origin — including it would drag
            // the framing toward a point nothing is drawn at.
            if (instance.Mesh is ArrayMesh mesh && mesh.GetSurfaceCount() == 0) continue;

            // The parts hang off the rig, so its `VoxelSize` scale is applied
            // on the way out.
            Transform3D toModel = _rig.Transform * instance.Transform;
            Aabb box = instance.GetAabb();
            for (int i = 0; i < 8; i++) corners.Add(toModel * box.GetEndpoint(i));
        }

        return corners;
    }

    // `PartCorners` collapsed: the single box the whole model occupies.
    public Aabb VisualBounds()
    {
        IReadOnlyList<Vector3> corners = PartCorners();
        if (corners.Count == 0) return new Aabb();

        var box = new Aabb(corners[0], Vector3.Zero);
        for (int i = 1; i < corners.Count; i++) box = box.Expand(corners[i]);
        return box;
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
        _sockets.Clear();

        // Removed before they are freed, so a rebuild in the same frame does
        // not briefly have two rigs — `QueueFree` alone runs at the end of it.
        // Nothing here is ever given an `Owner`, which is what keeps generated
        // nodes out of the saved `.tscn` while `[Tool]` builds them in the
        // editor.
        Discard(ref _rig);
        Discard(ref _socketRoot);
    }

    private void Discard(ref Node3D? node)
    {
        if (node is null) return;
        RemoveChild(node);
        node.QueueFree();
        node = null;
    }
}
