// The demo's only script: frame the camera on whatever the model turned out to
// be, so the scene works for any package rather than for the fox's dimensions.
//
// NOT `[Tool]`. It moves the camera, and a tool script moving an owned node
// marks the scene dirty every time the editor opens it.

using System.Collections.Generic;
using System.Globalization;
using Godot;
using Cub = Cuboidy;

namespace CuboidyGodot.Demo;

public partial class DemoRig : Node3D
{
    [Export] public CuboidyModelInstance3D? Model { get; set; }

    [Export] public Camera3D? Camera { get; set; }

    // Degrees around +Y, measured from +Z toward +X. 215 puts the camera off
    // the model's front-left, which is a three-quarter view of anything
    // authored facing -Z — the fox is, and so is every model in the reference
    // repository, but it is an authoring habit rather than a rule the format
    // states. Re-aim it per model.
    [Export] public float Yaw { get; set; } = 215f;

    [Export] public float Pitch { get; set; } = 18f;

    // Slack around the model, as a multiplier on its on-screen extent. 1.0 is
    // an exact fit — the silhouette touches whichever edge it reaches first.
    [Export] public float Margin { get; set; } = 1.1f;

    private string? _screenshot;
    private int _frames;

    public override void _Ready()
    {
        // `godot --headless` is no use here — the point is the pixels — so a
        // verification run is a real windowed run that saves one frame and
        // quits:
        //
        //     godot -- --screenshot=C:\path\shot.png --at=0.3
        //
        // `--at` pauses the clip at a given second, which is what makes two
        // runs comparable: an unpaused capture lands wherever the frame timing
        // put it, and two such stills differ whether or not anything is wrong.
        foreach (string arg in OS.GetCmdlineUserArgs())
        {
            const string shot = "--screenshot=";
            const string at = "--at=";

            if (arg.StartsWith(shot))
            {
                _screenshot = arg.Substring(shot.Length);
            }
            else if (arg.StartsWith(at) && Model is not null)
            {
                // Invariant, because it is a command-line flag rather than
                // something a person typed into a form — `--at=0.3` must not
                // depend on the machine's decimal separator.
                if (double.TryParse(
                        arg.Substring(at.Length),
                        NumberStyles.Float,
                        CultureInfo.InvariantCulture,
                        out double seconds))
                {
                    Model.Playing = false;
                    Model.Time = seconds;
                }
                else
                {
                    GD.PushError($"demo: --at wants a number, got '{arg.Substring(at.Length)}'");
                }
            }
        }

        // After `--at`, which decides what `ClipCorners` restores the model to
        // when it is done sampling.
        FrameModel();
    }

    public override void _Process(double delta)
    {
        if (_screenshot is null) return;

        // Not the first frame: shaders are still compiling and the directional
        // light's shadow map has not been rendered, so an early capture shows
        // a model that is lit wrong rather than one that is drawn wrong.
        if (++_frames < 10) return;

        Image image = GetViewport().GetTexture().GetImage();
        Error error = image.SavePng(_screenshot);
        if (error != Error.Ok) GD.PushError($"screenshot failed: {error}");
        // The time is in the line because a still cannot show whether the clip
        // was advancing: two runs of a paused model and two runs of a playing
        // one look equally different once the camera has refitted to the pose.
        else GD.Print($"screenshot: {_screenshot} (clip time {Model?.Time ?? 0:F3}s)");
        GetTree().Quit();
    }

    private void FrameModel()
    {
        if (Camera is null) return;
        if (Model?.Model is null)
        {
            GD.PushWarning("demo: no model loaded, leaving the camera where it is");
            return;
        }

        Vector3 direction =
            Basis.FromEuler(new Vector3(Mathf.DegToRad(-Pitch), Mathf.DegToRad(Yaw), 0f))
            * Vector3.Back;

        // The camera's own axes, needed because the fit below is done in them.
        // `Up` degenerates when the camera is directly overhead, which `Pitch`
        // is allowed to ask for.
        Vector3 reference = Mathf.Abs(direction.Dot(Vector3.Up)) > 0.999f
            ? Vector3.Forward
            : Vector3.Up;
        Vector3 right = reference.Cross(direction).Normalized();
        Vector3 up = direction.Cross(right);

        // Half-angles. Godot's `Fov` is vertical under the default
        // `KeepHeight` and horizontal under `KeepWidth`, and reading which is
        // in force costs one branch — guessing costs a model cropped on the
        // axis nobody tested.
        Vector2 viewport = GetViewport().GetVisibleRect().Size;
        float aspect = viewport.Y > 0f ? viewport.X / viewport.Y : 1f;
        float tan = Mathf.Tan(Mathf.DegToRad(Camera.Fov) * 0.5f);
        bool keepWidth = Camera.KeepAspect == Camera3D.KeepAspectEnum.Width;
        float tanH = keepWidth ? tan : tan * aspect;
        float tanV = keepWidth ? tan / aspect : tan;

        // EVERY model under the rig, not just `Model` — a sword riding a
        // knight's socket is a second one, and framing only the knight cuts
        // the blade off at the edge of the picture. `Model` still decides
        // where the camera AIMS; this decides how far back it stands.
        List<Vector3> corners = ClipCorners();

        if (corners.Count == 0)
        {
            GD.PushWarning("demo: the model drew nothing, leaving the camera where it is");
            return;
        }

        // Aim at the middle of the model and fit around it. A corner at
        // camera-space depth `distance - depth` fits laterally when `lateral <=
        // (distance - depth) * tan`, so each corner sets a floor of `depth +
        // lateral / tan`, and the distance is the largest of them.
        //
        // The model ends up slightly off-centre, because the near half of it
        // subtends more of the frame than the far half and the middle of the
        // model is therefore not the middle of the picture. Correcting that
        // means aiming and fitting together — each decides the other — and it
        // buys a demo nothing. `Yaw` is the knob if a particular model frames
        // badly.
        Vector3 center = Model.GlobalTransform * Model.VisualBounds().GetCenter();
        float distance = 0.001f;
        foreach (Vector3 corner in corners)
        {
            Vector3 v = corner - center;
            float depth = v.Dot(direction);
            distance = Mathf.Max(distance, depth + Mathf.Abs(v.Dot(right)) * Margin / tanH);
            distance = Mathf.Max(distance, depth + Mathf.Abs(v.Dot(up)) * Margin / tanV);
        }

        Camera.GlobalPosition = center + direction * distance;
        Camera.LookAt(center, reference);
        // The near plane defaults to 0.05, which z-fights badly once the camera
        // has backed off far enough to frame a model authored in whole voxels.
        Camera.Near = Mathf.Max(distance * 0.01f, 0.05f);
        Camera.Far = distance * 4f;
    }

    // Every corner the clip ever reaches, sampled across its whole duration —
    // the same choice `cuboidy-gif` makes, and for the same reason it states:
    // the camera is fixed across every frame "so the model does not rescale as
    // it moves and you can compare a foot's height between frames".
    //
    // Fitting one pose instead is not merely less stable, it is wrong here. A
    // knight's sword swings through an arc several times its own length; a
    // frame that fits the arm down has the blade leaving the picture on the
    // way up.
    private List<Vector3> ClipCorners()
    {
        var corners = new List<Vector3>();
        double duration = ClipDuration();

        if (duration <= 0)
        {
            Settle(this);
            Collect(this, corners);
            return corners;
        }

        double resume = Model!.Time;
        const int samples = 24;
        for (int i = 0; i <= samples; i++)
        {
            Model.Time = duration * i / samples;
            Settle(this);
            Collect(this, corners);
        }

        Model.Time = resume;
        Settle(this);
        return corners;
    }

    private double ClipDuration()
    {
        if (Model?.Model is null || Model.Clip.Length == 0) return 0;
        return Model.Model.Clips.TryGetValue(Model.Clip, out Cub.InlineAnimation? clip)
            ? clip.Duration
            : 0;
    }

    // The guests ride sockets, and `_Process` has not run yet — Godot calls it
    // parents-first, so this node's own would come before theirs anyway. Ask
    // them to catch up, or the camera is fitted to a sword hanging where the
    // scene file left it rather than where the pose puts it.
    private static void Settle(Node node)
    {
        if (node is SocketFollow follow) follow.Follow();
        foreach (Node child in node.GetChildren()) Settle(child);
    }

    // Every PART's box corners, not each model's own box. A model's box is
    // mostly air — a fox is four thin legs, a thin tail and a body, and no
    // single part reaches the corner where the widest, the lowest and the
    // frontmost meet. Fitting that corner frames the emptiness with it.
    private static void Collect(Node node, List<Vector3> into)
    {
        if (node is CuboidyModelInstance3D model)
        {
            Transform3D toWorld = model.GlobalTransform;
            foreach (Aabb part in model.PartBounds())
            {
                Aabb world = toWorld * part;
                for (int i = 0; i < 8; i++) into.Add(world.GetEndpoint(i));
            }
        }

        foreach (Node child in node.GetChildren()) Collect(child, into);
    }
}
