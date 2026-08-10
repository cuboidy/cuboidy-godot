// A ground grid on the y = 0 plane, in the model's own units.
//
// y = 0 rather than the bottom of whatever is loaded: it is the plane a model
// is authored against, so a koi that swims above it and a knight that stands on
// it are both telling you something. Sizing it to the model instead would hide
// exactly that.
//
// Demo furniture, not part of the addon — a game wants its own floor.

using Godot;

namespace CuboidyGodot.Demo;

public partial class ViewerGrid : MeshInstance3D
{
    [Export] public CuboidyModelInstance3D? Model { get; set; }

    // Voxels, not metres. A package is authored in whole voxels, so the step
    // that reads as "one square" is a voxel count; `VoxelSize` converts it on
    // the way out.
    private static readonly float[] Steps = { 1, 2, 4, 8, 16, 32, 64, 128, 256 };

    // Every fourth line is drawn heavier, so the eye can count in blocks
    // without counting lines.
    private const int Major = 4;

    private static readonly Color Minor = new Color(1f, 1f, 1f, 0.07f);
    private static readonly Color Heavy = new Color(1f, 1f, 1f, 0.16f);
    private static readonly Color AxisX = new Color(0.90f, 0.36f, 0.36f, 0.55f);
    private static readonly Color AxisZ = new Color(0.40f, 0.56f, 0.95f, 0.55f);

    public void Rebuild()
    {
        Mesh = null;
        if (Model?.Model is null) return;

        float unit = Mathf.Max(Model.VoxelSize, 0.0001f);
        Aabb box = Model.VisualBounds();

        // Far enough out to reach under the model wherever it sits, plus a
        // margin, and never so small that a tiny package gets four squares.
        float reach = Mathf.Max(
            Mathf.Max(Mathf.Abs(box.Position.X), Mathf.Abs(box.End.X)),
            Mathf.Max(Mathf.Abs(box.Position.Z), Mathf.Abs(box.End.Z))) / unit;
        reach = Mathf.Max(reach * 1.3f, 8f);

        float step = StepFor(reach);
        // Rounded out to a whole block, so the outermost line is a heavy one
        // and the grid ends on a corner rather than mid-square.
        int count = Mathf.CeilToInt(Mathf.CeilToInt(reach / step) / (float)Major) * Major;
        float half = count * step * unit;

        var material = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            VertexColorUseAsAlbedo = true,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
        };

        var mesh = new ImmediateMesh();
        mesh.SurfaceBegin(Godot.Mesh.PrimitiveType.Lines, material);
        for (int i = -count; i <= count; i++)
        {
            float at = i * step * unit;
            Color tint = i % Major == 0 ? Heavy : Minor;

            // The line running along X sits at z = at, so the one through the
            // origin IS the x axis. Same the other way.
            Line(mesh, i == 0 ? AxisX : tint, new Vector3(-half, 0, at), new Vector3(half, 0, at));
            Line(mesh, i == 0 ? AxisZ : tint, new Vector3(at, 0, -half), new Vector3(at, 0, half));
        }

        mesh.SurfaceEnd();
        Mesh = mesh;
    }

    private static void Line(ImmediateMesh mesh, Color color, Vector3 from, Vector3 to)
    {
        mesh.SurfaceSetColor(color);
        mesh.SurfaceAddVertex(from);
        mesh.SurfaceSetColor(color);
        mesh.SurfaceAddVertex(to);
    }

    // The smallest step that keeps the grid to sixteen squares across. A
    // windmill is sixty-six voxels tall and an orrery is nine, and one fixed
    // step cannot serve both without being a haze under one of them.
    //
    // Sixteen rather than something finer because this is a floor to judge
    // height and footprint against, not graph paper: past about that many
    // divisions the lines stop reading as squares and start reading as a
    // screen door.
    private static float StepFor(float reach)
    {
        foreach (float step in Steps)
        {
            if (2f * reach / step <= 16f) return step;
        }

        return Steps[^1];
    }
}
