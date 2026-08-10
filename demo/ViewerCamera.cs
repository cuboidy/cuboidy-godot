// An orbit camera: drag to turn, wheel to zoom, right- or middle-drag to pan,
// and `Frame` to fit a set of points.
//
// It owns yaw, pitch, distance and target rather than a transform, because
// every one of those is a thing the user turns a knob on directly. The
// transform is derived in `Apply` and never read back — a camera that decoded
// its own matrix to answer "which way am I facing" would drift.
//
// Input arrives through `_UnhandledInput`, so a `Control` on top gets first
// refusal: dragging a slider in the panel must not also spin the model.

using System.Collections.Generic;
using Godot;

namespace CuboidyGodot.Demo;

public partial class ViewerCamera : Camera3D
{
    // Degrees around +Y, measured from +Z toward +X. 215 is a three-quarter
    // view of anything authored facing -Z, which every model in the reference
    // repository is — an authoring habit rather than a rule the format states.
    [Export] public float Yaw { get; set; } = 215f;

    [Export] public float Pitch { get; set; } = 18f;

    // Slack around what `Frame` was given, as a multiplier on its on-screen
    // extent. 1.0 is an exact fit.
    //
    // Small on purpose: what `Frame` is handed is the union of every pose in
    // the clip, so a model at any one instant already sits well inside it, and
    // adding much here only pushes the camera further back than the wheel then
    // has to bring it in.
    [Export] public float Margin { get; set; } = 1.05f;

    [Export] public float DegreesPerPixel { get; set; } = 0.35f;

    [Export] public float ZoomStep { get; set; } = 1.12f;

    // Pixels along the left edge that something else is drawn over — the
    // control panel. `Frame` reserves them, so a model is fitted into the part
    // of the window it can actually be seen in rather than into the middle of
    // one with a panel sitting on top of its head.
    [Export] public float LeftInset { get; set; }

    private Vector3 _target;
    private float _distance = 10f;
    private float _extent = 1f;
    private bool _orbiting;
    private bool _panning;

    public override void _UnhandledInput(InputEvent @event)
    {
        switch (@event)
        {
            case InputEventMouseButton button:
                switch (button.ButtonIndex)
                {
                    case MouseButton.Left: _orbiting = button.Pressed; break;
                    case MouseButton.Middle:
                    case MouseButton.Right: _panning = button.Pressed; break;
                    // A wheel "release" arrives right behind the press; acting
                    // on both would zoom twice per notch.
                    case MouseButton.WheelUp when button.Pressed: Zoom(1f / ZoomStep); break;
                    case MouseButton.WheelDown when button.Pressed: Zoom(ZoomStep); break;
                }

                break;

            case InputEventMouseMotion motion when _orbiting:
                // Dragging right turns the model to the right, which means the
                // camera goes the other way around it.
                Yaw -= motion.Relative.X * DegreesPerPixel;
                // ±90 is straight down and straight up, and both are reachable:
                // the orientation is built from these two angles rather than
                // aimed with a world up-vector, so nothing degenerates there.
                // Past them the model would hang upside down, which is not a
                // view anyone drags towards on purpose.
                Pitch = Mathf.Clamp(Pitch + motion.Relative.Y * DegreesPerPixel, -90f, 90f);
                Apply();
                break;

            case InputEventMouseMotion motion when _panning:
                Pan(motion.Relative);
                break;
        }
    }

    // Put every one of `corners` inside the frustum, aimed at `center`.
    public void Frame(IReadOnlyList<Vector3> corners, Vector3 center)
    {
        if (corners.Count == 0) return;

        // The camera's own axes, taken from the orientation it is about to
        // have rather than reconstructed from a world up-vector.
        Basis orientation = Orientation();
        Vector3 right = orientation.X;
        Vector3 up = orientation.Y;
        Vector3 direction = orientation.Z;
        (float tanH, float tanV) = Tangents();

        Vector2 viewport = GetViewport().GetVisibleRect().Size;
        float width = Mathf.Max(viewport.X, 1f);
        float visible = Mathf.Clamp((width - LeftInset) / width, 0.05f, 1f);

        // A corner at camera-space depth `distance - depth` fits laterally when
        // `lateral <= (distance - depth) * tan`, so each corner sets a floor of
        // `depth + lateral / tan`, and the distance is the largest of them.
        // `visible` narrows the horizontal half-angle to the uncovered strip.
        float distance = 0.001f;
        float extent = 0.001f;
        foreach (Vector3 corner in corners)
        {
            Vector3 v = corner - center;
            float depth = v.Dot(direction);
            distance = Mathf.Max(distance, depth + Mathf.Abs(v.Dot(right)) * Margin / (tanH * visible));
            distance = Mathf.Max(distance, depth + Mathf.Abs(v.Dot(up)) * Margin / tanV);
            extent = Mathf.Max(extent, v.Length());
        }

        // `_target` is the model's own centre and nothing else. The panel
        // offset used to be folded in here, and that is exactly wrong: the
        // target is what an orbit turns AROUND, so a model shifted by baking
        // the offset into it swung about a point off to its left. `Apply`
        // slides the eye and the aim by the same vector instead, which moves
        // the picture without moving the pivot.
        _target = center;
        _distance = distance;
        _extent = extent;
        Apply();
    }

    private void Pan(Vector2 delta)
    {
        (_, float tanV) = Tangents();
        Vector2 viewport = GetViewport().GetVisibleRect().Size;
        // One pixel, in world units, at the depth being aimed at — so the point
        // under the cursor keeps up with it.
        float perPixel = 2f * _distance * tanV / Mathf.Max(viewport.Y, 1f);

        // The scene follows the cursor, so the target goes the other way. Screen
        // y runs downward and the camera's up does not, which is why only one
        // of these is negated.
        _target += (-GlobalBasis.X * delta.X + GlobalBasis.Y * delta.Y) * perPixel;
        Apply();
    }

    private void Zoom(float factor)
    {
        _distance = Mathf.Max(_distance * factor, 0.001f);
        Apply();
    }

    private void Apply()
    {
        // Built from yaw and pitch, NOT aimed with `LookAt` and a world
        // up-vector. That is the whole reason looking from overhead works:
        // `LookAt` needs an up that is not parallel to the view, so it needs a
        // second one near the poles, and swapping between them rolls the
        // picture 90° a few degrees before the limit — the camera appeared to
        // seize up when it was really flipping and then hitting the clamp.
        // Two angles with no roll between them have no such case.
        Basis orientation = Orientation();
        GlobalTransform = new Transform3D(orientation, _target + (orientation.Z * _distance));

        // Both planes track the distance, because a model authored in whole
        // voxels is framed from far enough away that the 0.05 default z-fights,
        // and one zoomed into from close enough that a fixed far plane cuts the
        // back off. `_extent` is what keeps the far plane behind the model
        // rather than behind the point it is aimed at.
        float near = Mathf.Max(_distance * 0.005f, 0.01f);
        float far = _distance + (_extent * 4f) + 1f;
        (float tanH, float tanV) = Tangents();

        if (LeftInset <= 0f)
        {
            SetPerspective(Fov, near, far);
            return;
        }

        // A LENS SHIFT, not a step sideways.
        //
        // Moving the eye sideways would be the obvious way to slide the model
        // clear of the panel, and it is wrong: in a perspective projection that
        // is not a translation of the picture. Only points at the target's
        // depth move rigidly; everything nearer or further shears, so looking
        // straight down at a model from a viewpoint ten units to its side shows
        // the model's SIDES. It stops being a top view while still pointing
        // straight down, which is exactly what it looked like.
        //
        // An off-centre frustum moves the image rectangle instead. The eye does
        // not move, the view direction does not move, and a top view stays one.
        Vector2 viewport = GetViewport().GetVisibleRect().Size;
        float width = Mathf.Max(viewport.X, 1f);
        // Frustum extents are measured at the NEAR plane, and `size` is the
        // vertical one under the default `KeepHeight`. Negative x moves the
        // window left, which moves the picture right.
        float shift = -(LeftInset * 0.5f / width) * (2f * near * tanH);
        SetFrustum(2f * near * tanV, new Vector2(shift, 0f), near, far);
    }

    // The camera's orientation, straight from the two angles. Its columns are
    // the camera's own axes — X right, Y up, Z back — so `Z` is the direction
    // from the target towards the eye, which is what everything here calls the
    // view direction. The euler's third angle is zero, which is what says the
    // camera never rolls.
    private Basis Orientation() =>
        Basis.FromEuler(new Vector3(Mathf.DegToRad(-Pitch), Mathf.DegToRad(Yaw), 0f));

    // Godot's `Fov` is vertical under the default `KeepHeight` and horizontal
    // under `KeepWidth`. Reading which is in force costs one branch; guessing
    // costs a model cropped on the axis nobody tested.
    private (float H, float V) Tangents()
    {
        Vector2 viewport = GetViewport().GetVisibleRect().Size;
        float aspect = viewport.Y > 0f ? viewport.X / viewport.Y : 1f;
        float tan = Mathf.Tan(Mathf.DegToRad(Fov) * 0.5f);
        return KeepAspect == KeepAspectEnum.Width ? (tan, tan / aspect) : (tan * aspect, tan);
    }
}
