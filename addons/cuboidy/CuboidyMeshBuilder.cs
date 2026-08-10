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
    public static ArrayMesh Build(CubRt.MeshData data)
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

        var mesh = new ArrayMesh();
        foreach (CubRt.MeshGroup group in data.Groups)
        {
            var arrays = new Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            // Every surface shares the whole vertex buffer and draws its own
            // index range. A surface therefore carries vertices it never
            // touches — bounded by the part, and only paid by a model whose
            // palette mixes materials. Compacting per surface is the fix if a
            // real model ever makes it matter.
            arrays[(int)Mesh.ArrayType.Vertex] = positions;
            arrays[(int)Mesh.ArrayType.Normal] = normals;
            arrays[(int)Mesh.ArrayType.Color] = colors;
            arrays[(int)Mesh.ArrayType.Index] = Winding(data, group);

            mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
            mesh.SurfaceSetMaterial(
                mesh.GetSurfaceCount() - 1, MaterialFor(data.Materials[group.Material]));
        }

        return mesh;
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
