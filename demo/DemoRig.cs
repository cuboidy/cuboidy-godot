// The demo's only script: frame the camera on whatever the model turned out to
// be, so the scene works for any package rather than for the fox's dimensions.
//
// NOT `[Tool]`. It moves the camera, and a tool script moving an owned node
// marks the scene dirty every time the editor opens it.

using System.Collections.Generic;
using Godot;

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
        FrameModel();

        // `godot --headless` is no use here — the point is the pixels — so a
        // verification run is a real windowed run that saves one frame and
        // quits: `godot -- --screenshot=C:\path\shot.png`.
        foreach (string arg in OS.GetCmdlineUserArgs())
        {
            const string flag = "--screenshot=";
            if (arg.StartsWith(flag)) _screenshot = arg.Substring(flag.Length);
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
        else GD.Print($"screenshot: {_screenshot}");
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

        // Every PART's box corners, not the model's. The model's own box is
        // mostly air — a fox is four thin legs, a thin tail and a body, and no
        // single part reaches the corner where the widest, the lowest and the
        // frontmost meet. Fitting that corner frames the emptiness with it.
        Transform3D toWorld = Model.GlobalTransform;
        var corners = new List<Vector3>();
        foreach (Aabb part in Model.PartBounds())
        {
            Aabb world = toWorld * part;
            for (int i = 0; i < 8; i++) corners.Add(world.GetEndpoint(i));
        }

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
}
