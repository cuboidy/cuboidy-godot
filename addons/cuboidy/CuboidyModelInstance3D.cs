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
    private string _onlyPart = string.Empty;
    private float _voxelSize = 1f;
    private string _clip = string.Empty;
    private double _time;
    private string? _missingClip;
    private Node3D? _rig;
    private Node3D? _socketRoot;
    private Node3D? _frameRoot;
    private readonly Dictionary<string, MeshInstance3D> _parts = new();
    private readonly Dictionary<string, Node3D> _sockets = new();
    private readonly Dictionary<string, Node3D> _frames = new();
    private readonly HashSet<string> _hidden = new();
    // The last pose's placements, so a part frame asked for between two
    // poses starts where its part is — see `PartFrame`. Kept and refilled by
    // every pose rather than handed back new, and the published socket frames
    // beside them: `ApplyPose` runs every frame, and the library writes both
    // into lists the caller keeps.
    private readonly List<CubRt.Placement> _placements = new();
    private readonly List<KeyValuePair<string, CubRt.Frame>> _socketFrames = new();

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

    // The one part of the package this instance draws, and the only one it
    // builds; empty for every part the package has.
    //
    // For a guest that hangs ONE piece of a package on another model's part
    // and has no use for the rest. Hiding the rest (`SetHiddenParts`) still
    // builds them, and a hidden part is still an instance of the renderer's:
    // one whose material declares a per-instance uniform holds a block of the
    // renderer's single instance-uniform buffer whether or not it is drawn
    // (in Godot 4.7, 16 of the 65536 slots
    // `rendering/limits/global_shader_variables/buffer_size` gives by default).
    // Thirteen pieces of one package hung that way, each hiding the other
    // twelve, are 169 instances, 156 of them never drawn.
    //
    // Set before `ModelPath`, or the parts are built again.
    [Export]
    public string OnlyPart
    {
        get => _onlyPart;
        set
        {
            _onlyPart = value ?? string.Empty;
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

    // The drawn parts by name, rebuilt with the model. Exposed for a consumer
    // that has to reach the instances themselves — a game whose world is lit by
    // its own shader has to hang a `MaterialOverride` on each one, and the
    // palette materials this addon resolves are no use to it. Read-only because
    // the set is the package's to decide: `Rebuild` fills it -- with the one
    // part `OnlyPart` names, when it names one -- and `Clear` empties it, and a
    // caller adding to it would be adding a part the model does not have.
    public IReadOnlyDictionary<string, MeshInstance3D> Parts => _parts;

    // Parts this INSTANCE does not draw, whatever the pose says.
    //
    // The format has no rest-pose visibility -- `visible` is a keyframe field (SPEC 6.5) -- so a
    // package holding several hairs draws all of them at once and there is nowhere in the file to
    // say otherwise. Choosing between them is therefore the consumer's, and this is where the
    // choice is kept so that the next `ApplyPose` cannot undo it: visibility is written on every
    // pose, sixty times a second, and a caller setting `Visible` on the instances directly would
    // be overwritten before the frame was out.
    //
    // Per instance and not per package: two bodies from one package wear different hair, and the
    // meshes under them are shared.
    public void SetHiddenParts(IEnumerable<string>? names)
    {
        _hidden.Clear();
        if (names is not null)
        {
            foreach (string name in names) _hidden.Add(name);
        }

        // Applied now as well as on the next pose, because a still model may never pose again.
        foreach (KeyValuePair<string, MeshInstance3D> part in _parts)
        {
            if (_hidden.Contains(part.Key)) part.Value.Visible = false;
        }

        Repose();
    }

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

        // Through `CuboidyModelCache`, which reads a package once and meshes it
        // once however many nodes draw it -- and which reads through
        // `CuboidyPackageReader` rather than `CuboidyModel.Load`, because the
        // library's own loader uses `System.IO` and cannot see inside an
        // exported `.pck`. The diagnostics a package carries are reported from
        // there too, on the read that produced them, so twenty bodies do not
        // repeat one package's complaints twenty times.
        CuboidyModelCache.Entry? package = CuboidyModelCache.Get(_modelPath);
        if (package is null) return;

        CubRt.CuboidyModel model = package.Model;
        Model = model;

        // The rig is FLAT: `Placements` already returns WORLD transforms, so
        // nesting the parts the way the manifest nests them would apply every
        // parent's transform a second time.
        _rig = new Node3D { Name = "Rig", Scale = Vector3.One * _voxelSize };
        AddChild(_rig);

        foreach (KeyValuePair<string, ArrayMesh> part in package.Meshes)
        {
            if (_onlyPart.Length > 0 && part.Key != _onlyPart) continue;
            var instance = new MeshInstance3D { Name = part.Key, Mesh = part.Value };
            _rig.AddChild(instance);
            _parts[part.Key] = instance;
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

        // ONE walk down the rig for the parts and the sockets both, into the
        // lists this node keeps, so a pose allocates nothing. A model that
        // publishes no socket is not asked for socket frames at all.
        Model.Placements(poses, _placements, _sockets.Count > 0 ? _socketFrames : null);
        foreach (CubRt.Placement placement in _placements)
        {
            if (!_parts.TryGetValue(placement.Name, out MeshInstance3D? instance)) continue;
            instance.Transform = CuboidyTransforms.Of(placement);
            // §6.5 visibility, and the consumer's own mask over it. The mask only ever takes
            // away: a part the clip has hidden stays hidden whether or not it was chosen.
            instance.Visible = placement.Visible && !_hidden.Contains(placement.Name);
            // A part frame somebody asked for rides the placement just computed, so it costs
            // no walk of its own.
            if (_frames.Count > 0 && _frames.TryGetValue(placement.Name, out Node3D? frame))
            {
                PlaceFrame(frame, placement);
            }
        }

        if (_sockets.Count == 0) return;
        foreach (KeyValuePair<string, CubRt.Frame> entry in _socketFrames)
        {
            if (_sockets.TryGetValue(entry.Key, out Node3D? socket))
            {
                socket.Transform = CuboidyTransforms.OfFrame(entry.Value, _voxelSize);
            }
        }
    }

    // The node a guest attaches to, or null for a name this model does not
    // publish — §11.6's consumer-side `unknown`, which the caller decides how
    // loudly to report.
    public Node3D? Socket(string publishedName) =>
        _sockets.TryGetValue(publishedName, out Node3D? socket) ? socket : null;

    public IReadOnlyCollection<string> SocketNames => _sockets.Keys;

    // The node a guest attaches to when it hangs on a PART itself rather than
    // on a socket: origin on the part's pivot, the part's orientation, no
    // scale, and shown while the pose shows the part (`PlaceFrame`). That is
    // the frame a socket declared on the pivot with no turn of
    // its own would give (§7.8), so a package needs no such socket for it —
    // the pivot already says where the joint is. `@cuboidy/three` offers the
    // same frame as `partObjects`. Null for a part this model does not draw.
    //
    // Made on first ask and kept until the model changes, so a model nobody
    // hangs anything on pays nothing: one node per part asked for, placed on
    // every pose from the placement `ApplyPose` already computed. Beside the
    // sockets and not under the rig, for their reason: a guest must not
    // inherit `VoxelSize`.
    public Node3D? PartFrame(string part)
    {
        if (_frames.TryGetValue(part, out Node3D? frame)) return frame;
        if (!_parts.ContainsKey(part)) return null;

        if (_frameRoot is null)
        {
            _frameRoot = new Node3D { Name = "Frames" };
            AddChild(_frameRoot);
        }

        frame = new Node3D { Name = part };
        _frameRoot.AddChild(frame);
        _frames[part] = frame;

        // Where the part is now rather than at the origin until the next pose,
        // because a still model may never pose again. Before the first pose
        // the list is empty and the frame waits for it.
        foreach (CubRt.Placement placement in _placements)
        {
            if (placement.Name != part) continue;
            PlaceFrame(frame, placement);
            break;
        }

        return frame;
    }

    // A part frame goes where its part goes, and is there when its part is:
    // the pose's §6.5 visibility carries over, so a guest hung on a part a
    // clip hides — the arrow on a bow's string before it is nocked — is hidden
    // with it. The consumer's mask (`SetHiddenParts`) does NOT: that chooses
    // which of the package's own drawings this instance shows, and a part it
    // hides can still be the seat a guest is meant to be seen on.
    private void PlaceFrame(Node3D frame, CubRt.Placement placement)
    {
        frame.Transform = CuboidyTransforms.OfFrame(placement.World, _voxelSize);
        frame.Visible = placement.Visible;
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

    private void Clear()
    {
        Model = null;
        _parts.Clear();
        _sockets.Clear();
        _frames.Clear();
        _placements.Clear();
        _socketFrames.Clear();
        // The mask names parts of the package that is going away. Kept would be a set of names
        // the next package has never heard of, quietly hiding whichever of them it happens to
        // share.
        _hidden.Clear();

        // Removed before they are freed, so a rebuild in the same frame does
        // not briefly have two rigs — `QueueFree` alone runs at the end of it.
        // Nothing here is ever given an `Owner`, which is what keeps generated
        // nodes out of the saved `.tscn` while `[Tool]` builds them in the
        // editor.
        Discard(ref _rig);
        Discard(ref _socketRoot);
        Discard(ref _frameRoot);
    }

    private void Discard(ref Node3D? node)
    {
        if (node is null) return;
        RemoveChild(node);
        node.QueueFree();
        node = null;
    }
}
