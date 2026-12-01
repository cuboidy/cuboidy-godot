// `Cuboidy.Runtime.MeshData` -> `ArrayMesh`. The one place in this addon that
// touches a GPU resource, which is the split the library was built for: it
// hands back arrays, and uploading them is the engine's business.
//
// Names collide badly here — `Mesh`, `Material` and `Color` all exist in both
// `Godot` and the Cuboidy namespaces — so the Cuboidy side is always spelled
// through an alias and `using Cuboidy.Runtime;` is deliberately absent.

using Godot;
using CubRt = Cuboidy.Runtime;

namespace CuboidyGodot;

public static class CuboidyMeshBuilder
{
    // The mesh comes out in PART-LOCAL space, exactly as `BuildMesh` produced
    // it: the pivot and the pose go into the node transform, never into the
    // vertices, so this runs once per part and never again per frame.
    public static ArrayMesh Build(CubRt.MeshData data) => Build(Stage(data));

    // A part's mesh in the layout the engine takes, with nothing of the
    // engine's in it yet: the vertex arrays converted and each surface's
    // indices wound the way Godot faces. Plain arrays of plain structs, so it
    // can be worked out on any thread -- `CuboidyModelCache.Prepare` does it on
    // a worker -- and only `Build` has to run where the scene lives.
    //
    // Public, fields and constructor both, for a consumer that builds a mesh
    // of its own from one: faces laid over a part and moved by its own shader,
    // two parts joined into one draw, numbers of its own carried in a UV
    // channel. That is the consumer's to do; this hands over the arrays.
    public sealed class Staged
    {
        public Staged(
            Vector3[] positions, Vector3[] normals, Color[] colors, Vector2[]? tags, Surface[] surfaces)
        {
            Positions = positions;
            Normals = normals;
            Colors = colors;
            Tags = tags;
            Surfaces = surfaces;
        }

        // Part-local, in voxels, four vertices per face (`BuildMesh`'s layout).
        public Vector3[] Positions { get; }
        public Vector3[] Normals { get; }
        // Linear, alpha in A (see `Stage`).
        public Color[] Colors { get; }
        // The consumer's number for the cell each vertex's face belongs to, in
        // x; null when the part carries none (see `Stage`).
        public Vector2[]? Tags { get; }
        public Surface[] Surfaces { get; }
    }

    // One surface: its index range, already wound, and the finish it is drawn
    // with (a material is made from it in `Build`, on the engine's side).
    public readonly record struct Surface(int[] Indices, CubRt.MeshMaterial Material);

    public static ArrayMesh Build(Staged staged)
    {
        var mesh = new ArrayMesh();
        foreach (Surface surface in staged.Surfaces)
        {
            var arrays = new Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            // Every surface shares the whole vertex buffer and draws its own
            // index range. A surface therefore carries vertices it never
            // touches — bounded by the part, and only paid by a model whose
            // palette mixes materials. Compacting per surface is the fix if a
            // real model ever makes it matter.
            arrays[(int)Mesh.ArrayType.Vertex] = staged.Positions;
            arrays[(int)Mesh.ArrayType.Normal] = staged.Normals;
            arrays[(int)Mesh.ArrayType.Color] = staged.Colors;
            if (staged.Tags != null) arrays[(int)Mesh.ArrayType.TexUV] = staged.Tags;
            arrays[(int)Mesh.ArrayType.Index] = surface.Indices;

            mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
            mesh.SurfaceSetMaterial(mesh.GetSurfaceCount() - 1, MaterialFor(surface.Material));
        }

        return mesh;
    }

    public static Staged Stage(CubRt.MeshData data) => Stage(data, null);

    // The same, greedy-meshed first when `merge` (the library's
    // `MeshMerge.MergeFaces`): coplanar opaque faces of one colour and
    // material drawn as one quad — about four in five gone on the shipped
    // models, the same surface. With `tag`, cells of different numbers are
    // never merged, so every vertex still carries its own cell's number.
    // Translucent faces stay one per voxel side.
    public static Staged Stage(CubRt.MeshData data, System.Func<int, int, int, int>? tag, bool merge) =>
        Stage(merge ? CubRt.MeshMerge.MergeFaces(data, tag) : data, tag);

    // The same, with a number for each cell carried on the vertices of its faces as UV.x: `tag`
    // answers for the cell at voxel (x, y, z), and null carries none (no UV array at all). The
    // cell is read back off the face itself -- every face has four vertices of its own, in the
    // part's voxel coordinates, so the cell is the one half a voxel behind the face's middle along
    // its normal -- which keeps the library's mesh as it is and puts what the numbers mean wholly
    // with the consumer. A merged face spans cells of one number only, so the one behind its
    // middle answers for all of them.
    public static Staged Stage(CubRt.MeshData data, System.Func<int, int, int, int>? tag)
    {
        int vertexCount = data.Positions.Length / 3;
        var positions = new Vector3[vertexCount];
        var normals = new Vector3[vertexCount];
        var colors = new Color[vertexCount];

        for (int i = 0; i < vertexCount; i++)
        {
            positions[i] = new Vector3(
                data.Positions[i * 3], data.Positions[i * 3 + 1], data.Positions[i * 3 + 2]);
            normals[i] = new Vector3(
                data.Normals[i * 3], data.Normals[i * 3 + 1], data.Normals[i * 3 + 2]);
            // SPEC §7.4 colors are sRGB, and `Mesh.cs` says so in as many
            // words: "Renderers that need linear values must convert at upload
            // time." Godot's renderer works in linear space, so this is that
            // conversion. `SrgbToLinear` leaves alpha alone, which is right —
            // opacity is not a gamma-encoded quantity.
            colors[i] = new Color(
                data.Colors[i * 3],
                data.Colors[i * 3 + 1],
                data.Colors[i * 3 + 2],
                data.Alphas[i]).SrgbToLinear();
        }

        Vector2[]? tags = null;
        if (tag != null)
        {
            tags = new Vector2[vertexCount];
            for (int v = 0; v + 3 < vertexCount; v += 4)
            {
                Vector3 middle = (positions[v] + positions[v + 1] + positions[v + 2] + positions[v + 3]) * 0.25f
                                 - normals[v] * 0.5f;
                int number = tag(
                    Mathf.FloorToInt(middle.X), Mathf.FloorToInt(middle.Y), Mathf.FloorToInt(middle.Z));
                var carried = new Vector2(number, 0f);
                tags[v] = carried;
                tags[v + 1] = carried;
                tags[v + 2] = carried;
                tags[v + 3] = carried;
            }
        }

        var surfaces = new Surface[data.Groups.Count];
        for (int g = 0; g < surfaces.Length; g++)
        {
            CubRt.MeshGroup group = data.Groups[g];
            surfaces[g] = new Surface(Winding(data, group), data.Materials[group.Material]);
        }

        return new Staged(positions, normals, colors, tags, surfaces);
    }

    // Whether the surface at `index` was built from a TRANSLUCENT material
    // group — §7.4's alpha, which is the one material field that decides a
    // render pass rather than a shading term.
    //
    // Read back off the material this file hung on the surface rather than
    // carried beside the mesh, because an `ArrayMesh` is what every consumer
    // here is handed (`CuboidyModelCache` caches meshes, not `MeshData`) and a
    // parallel list of flags is a second thing that can disagree with the first.
    // The builder wrote the flag; the builder reads it.
    //
    // A consumer that replaces these materials with its own — a game that
    // lights its world with its own shader rather than scene lights — asks this
    // first and then sets a SURFACE override rather than a `MaterialOverride`:
    // an override replaces all of them at once, and that is exactly how the
    // alpha used to be lost.
    public static bool IsBlended(Mesh mesh, int surface)
        => mesh.SurfaceGetMaterial(surface)
            is BaseMaterial3D { Transparency: BaseMaterial3D.TransparencyEnum.Alpha };

    // Hang `opaque` on every solid surface of `part` and `blended` on every
    // see-through one. The two-material form of `MaterialOverride`, and the
    // reason it cannot BE `MaterialOverride`.
    public static void Repaint(MeshInstance3D part, Material opaque, Material blended)
    {
        Mesh? mesh = part.Mesh;
        if (mesh == null) return;

        // Cleared rather than left standing: a body rebuilt onto a different
        // package keeps its node, and an override that outlived the mesh it was
        // chosen for would paint a surface it was never asked about.
        part.MaterialOverride = null;
        for (int surface = 0; surface < mesh.GetSurfaceCount(); surface++)
            part.SetSurfaceOverrideMaterial(surface, IsBlended(mesh, surface) ? blended : opaque);
    }

    // §7.4 winds a face counter-clockwise seen from OUTSIDE; Godot's front
    // faces are clockwise. Swapping the last two indices of each triangle is
    // the whole conversion — the normals are supplied explicitly and do not
    // move, so this decides culling and nothing else.
    //
    // Get it wrong and the model renders inside-out: you see the far wall of
    // every part and nothing of the near one.
    private static int[] Winding(CubRt.MeshData data, CubRt.MeshGroup group)
    {
        var indices = new int[group.Count];
        for (int t = 0; t + 2 < group.Count; t += 3)
        {
            indices[t] = data.Indices[group.Start + t];
            indices[t + 1] = data.Indices[group.Start + t + 2];
            indices[t + 2] = data.Indices[group.Start + t + 1];
        }

        return indices;
    }

    // §7.4 material names follow glTF's metal-rough workflow, which is what
    // `StandardMaterial3D` already speaks, so the mapping is field for field.
    private static StandardMaterial3D MaterialFor(CubRt.MeshMaterial material)
    {
        var mat = new StandardMaterial3D
        {
            // The color is per vertex — one palette entry per voxel — so the
            // albedo comes from the mesh rather than from the material. Two
            // voxels with the same finish and different colors share a
            // material, which is why §7.4 keys materials on the finish alone.
            VertexColorUseAsAlbedo = true,
            Metallic = (float)material.Metallic,
            Roughness = (float)material.Roughness,
        };

        if (material.Emissive > 0)
        {
            // §7.4: glTF's `emissiveFactor` is `color × emissive`, and the
            // color is the vertex color. `Multiply` is what makes the emission
            // take it; a flat `Emission` would make every glowing voxel in the
            // part glow the same color.
            mat.EmissionEnabled = true;
            mat.Emission = Colors.White;
            mat.EmissionEnergyMultiplier = (float)material.Emissive;
            mat.EmissionOperator = BaseMaterial3D.EmissionOperatorEnum.Multiply;
        }

        if (material.Translucent)
        {
            mat.Transparency = BaseMaterial3D.TransparencyEnum.Alpha;
        }

        return mat;
    }
}
