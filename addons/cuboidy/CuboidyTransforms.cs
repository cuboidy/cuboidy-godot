// `Cuboidy.Runtime` frames -> `Transform3D`. Two conversions, both of them
// arithmetic the SPEC pins down and neither of them anything to do with how a
// consumer drives its parts.
//
// They sat as private members of `CuboidyModelInstance3D` until a consumer that
// wants its own node — a game placing bodies from its own simulation rather than
// from `_Process` — had to either take that node or copy these. Copying is the
// worse of the two: `TransformOf` cancels a pivot that the placement has already
// applied, and getting that wrong does not throw, it just leaves everything
// slightly out of place.
//
// Names collide here — `Basis`, `Quaternion` and `Transform3D` are Godot's while
// `Quat`, `Frame` and `Placement` are Cuboidy's — so the Cuboidy side is always
// spelled through an alias, the same way `CuboidyMeshBuilder` does it.

using Godot;
using CubRt = Cuboidy.Runtime;

namespace CuboidyGodot;

public static class CuboidyTransforms
{
    /// <summary>
    /// Where a part sits, in the rig's space. `Placements` has already composed
    /// the hierarchy, so this is a conversion and not a walk.
    /// </summary>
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
    public static Transform3D Of(CubRt.Placement placement)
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

    /// <summary>
    /// Where an attachment frame sits — a socket's (§7.8), or a part's own
    /// pivot frame, which is the frame of a socket declared on the pivot with
    /// no turn of its own. Position and orientation, and NO scale:
    /// <paramref name="voxelSize"/> converts where the frame is, and must not
    /// reach whatever is attached to it.
    /// </summary>
    public static Transform3D OfFrame(CubRt.Frame frame, float voxelSize)
    {
        var rotation = new Basis(new Quaternion(
            (float)frame.Quat.X, (float)frame.Quat.Y, (float)frame.Quat.Z, (float)frame.Quat.W));
        var position = new Vector3(
            (float)frame.Pos.X, (float)frame.Pos.Y, (float)frame.Pos.Z);
        return new Transform3D(rotation, position * voxelSize);
    }
}
