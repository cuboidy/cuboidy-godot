// Ride a §6.12 socket: copy its world transform onto another node every frame.
//
// A FOLLOW rather than a reparent, and not `[Tool]`, for the same reason
// `DemoRig` is neither: the socket nodes are generated at runtime and carry no
// `Owner`, so a node moved onto one in the editor would be a saved node given
// an unsaved parent, and its transform would be written back into the `.tscn`
// on every open.
//
// A game that wants real parenting can have it — `CuboidyModelInstance3D.Socket`
// hands back the `Node3D` and `AddChild` does the rest. This is the version
// that leaves an authored scene alone.

using Godot;

namespace CuboidyGodot.Demo;

public partial class SocketFollow : Node3D
{
    [Export] public CuboidyModelInstance3D? Host { get; set; }

    // The PUBLISHED name (§6.12), not the part-local one. `knight` publishes
    // `weapon` for what `hand-r` calls `grip`.
    [Export] public string SocketName { get; set; } = string.Empty;

    [Export] public Node3D? Guest { get; set; }

    private bool _complained;

    // Before `DemoRig._Ready` — every child readies before its parent, and the
    // rig is the scene root — so the camera is fitted to a scene with the
    // guest already on its socket rather than to one with it still at the
    // origin.
    public override void _Ready() => Follow();

    public override void _Process(double delta) => Follow();

    public void Follow()
    {
        if (Host is null || Guest is null) return;

        Node3D? socket = Host.Socket(SocketName);
        if (socket is null)
        {
            if (_complained) return;
            _complained = true;
            GD.PushWarning(
                $"demo: '{Host.Name}' publishes no socket '{SocketName}'" +
                (Host.SocketNames.Count == 0
                    ? " (it publishes none)"
                    : $" (has: {string.Join(", ", Host.SocketNames)})"));
            return;
        }

        Guest.GlobalTransform = socket.GlobalTransform;
    }
}
