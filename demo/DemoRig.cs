// Scene glue: work out what is on screen and hand it to the camera to fit.
//
// The camera owns how it is aimed; this owns what is worth aiming at, which is
// a different question and needs the model, its clip and anything riding a
// socket. It also carries the screenshot flags, because a still is taken of a
// scene rather than of a camera.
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

    [Export] public ViewerCamera? Camera { get; set; }

    [Export] public ViewerGrid? Grid { get; set; }

    private string? _screenshot;
    private int _frames;

    public override void _Ready()
    {
        // `godot --headless` is no use here — the point is the pixels — so a
        // verification run is a real windowed run that saves one frame and
        // quits:
        //
        //     godot -- --screenshot=C:\path\shot.png --at=0.3 --yaw=270 --pitch=0
        //
        // `--at` pauses the clip at a given second, which is what makes two
        // runs comparable: an unpaused capture lands wherever the frame timing
        // put it, and two such stills differ whether or not anything is wrong.
        // `--yaw` and `--pitch` are how a still gets taken from a stated angle
        // — `--yaw=270 --pitch=0` is the view `cuboidy-snap` calls `side`.
        foreach (string arg in OS.GetCmdlineUserArgs())
        {
            if (Take(arg, "--screenshot=", out string path)) _screenshot = path;
            else if (Take(arg, "--at=", out string at) && Number(at, out double seconds))
            {
                if (Model is not null)
                {
                    Model.Playing = false;
                    Model.Time = seconds;
                }
            }
            else if (Take(arg, "--yaw=", out string yaw) && Number(yaw, out double y))
            {
                if (Camera is not null) Camera.Yaw = (float)y;
            }
            else if (Take(arg, "--pitch=", out string pitch) && Number(pitch, out double p))
            {
                if (Camera is not null) Camera.Pitch = (float)p;
            }
        }

        // After the flags, which decide both the angle and the pose
        // `ClipCorners` restores the model to when it is done sampling.
        FrameModel();
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (@event is not InputEventKey { Pressed: true, Echo: false } key) return;

        switch (key.Keycode)
        {
            case Key.F: FrameModel(); break;
            case Key.Space when Model is not null: Model.Playing = !Model.Playing; break;
            case Key.G when Grid is not null: Grid.Visible = !Grid.Visible; break;
        }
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

    public void FrameModel()
    {
        // The grid is sized from the model, so every reason to re-fit the
        // camera — loaded, model swapped, clip swapped, `F` — is a reason to
        // re-size the grid. Before the fit, and harmlessly: `Collect` gathers
        // corners from `CuboidyModelInstance3D` only, so the grid never drags
        // the camera out to frame its own edges.
        Grid?.Rebuild();

        if (Camera is null) return;
        if (Model?.Model is null)
        {
            GD.PushWarning("demo: no model loaded, leaving the camera where it is");
            return;
        }

        List<Vector3> corners = ClipCorners();
        if (corners.Count == 0)
        {
            GD.PushWarning("demo: the model drew nothing, leaving the camera where it is");
            return;
        }

        // The pivot: the model's own origin in X and Z, and the middle of
        // everything the clip reaches in Y.
        //
        // Its origin rather than the middle of its box, because that is the
        // point a package is authored around — every manifest positions its
        // parts from there — and it is where the grid's two axes cross, so the
        // model turns about the crosshair it stands on. It is also the only
        // horizontal pivot that does not move: a box centre shifts with the
        // pose, with the clip, and with the model, so the thing under the
        // cursor slides out from under it.
        //
        // A package authored well off its own origin pays for this, and two of
        // the nine do: the koi's body sits 9.6 forward of it and the orrery's
        // 2.0 to one side, so the camera stands about 1.45x further back than a
        // box centre would need. Every other package is within a voxel or two
        // of symmetric and pays nothing.
        //
        // Y is taken from `corners` — the whole clip — rather than from the
        // current pose, so the height does not drift while an animation plays.
        float low = float.MaxValue;
        float high = float.MinValue;
        foreach (Vector3 corner in corners)
        {
            low = Mathf.Min(low, corner.Y);
            high = Mathf.Max(high, corner.Y);
        }

        Vector3 origin = Model.GlobalTransform.Origin;
        Camera.Frame(corners, new Vector3(origin.X, (low + high) * 0.5f, origin.Z));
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

    private static void Collect(Node node, List<Vector3> into)
    {
        if (node is CuboidyModelInstance3D model)
        {
            Transform3D toWorld = model.GlobalTransform;
            foreach (Vector3 corner in model.PartCorners()) into.Add(toWorld * corner);
        }

        foreach (Node child in node.GetChildren()) Collect(child, into);
    }

    private static bool Take(string arg, string flag, out string value)
    {
        if (arg.StartsWith(flag))
        {
            value = arg.Substring(flag.Length);
            return true;
        }

        value = string.Empty;
        return false;
    }

    // Invariant, because these are command-line flags rather than something a
    // person typed into a form — `--at=0.3` must not depend on the machine's
    // decimal separator.
    private static bool Number(string text, out double value)
    {
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        GD.PushError($"demo: expected a number, got '{text}'");
        return false;
    }
}
