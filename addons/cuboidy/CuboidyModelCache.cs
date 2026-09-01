// One package read once, and its meshes built once, however many nodes draw it.
//
// `CuboidyModelInstance3D` used to do both in `Rebuild`, per node. That is right
// for a viewer and wrong for a game: a package is a file to parse and a mesh is
// a GPU upload, and neither depends on which body is wearing it, so twenty
// bodies of one kind paid twenty times for an answer that never differed. An
// `ArrayMesh` is a Resource and several `MeshInstance3D` may share one, which is
// the whole reason this can be a cache rather than a rewrite.
//
// What stays per node is everything that can differ: the instances themselves,
// their transforms, their pose. This holds only what cannot.

using System.Collections.Generic;
using Godot;
using Cub = Cuboidy;
using CubRt = Cuboidy.Runtime;

namespace CuboidyGodot;

public static class CuboidyModelCache
{
    /// <summary>
    /// A package as the renderer wants it: the model to pose against, and one
    /// mesh per part that resolved to a shape. A part with no shape is absent
    /// from both, exactly as it is absent from <c>Placements</c>.
    /// </summary>
    public sealed record Entry(
        CubRt.CuboidyModel Model, IReadOnlyDictionary<string, ArrayMesh> Meshes);

    // Keyed by the package directory, which is what a caller names. Not
    // synchronised: nodes are built on the main thread, and a lock here would
    // be protecting against a caller that cannot exist yet.
    private static readonly Dictionary<string, Entry> Entries = new();

    /// <summary>
    /// The package at <paramref name="modelPath"/>, loaded and meshed the first
    /// time and handed back unchanged after that. Null when the package does not
    /// load; the diagnostic has already been reported.
    /// </summary>
    /// <remarks>
    /// In the editor this always re-reads. `[Tool]` exists so a model can be
    /// judged while a scene is being authored, and a cache that served the
    /// version from when the editor opened would defeat exactly that. The
    /// sharing is for a running game, which is where the same body stands
    /// twenty times over and where nothing edits a package underneath it.
    /// </remarks>
    public static Entry? Get(string modelPath)
    {
        if (string.IsNullOrEmpty(modelPath)) return null;

        bool live = Engine.IsEditorHint();
        if (!live && Entries.TryGetValue(modelPath, out Entry? cached)) return cached;

        Cub.Result<CubRt.CuboidyModel> loaded = CuboidyPackageReader.LoadModel(modelPath);
        if (!loaded.Ok)
        {
            GD.PushError($"cuboidy: cannot load '{modelPath}': [{loaded.Code}] {loaded.Message}");
            return null;
        }

        CubRt.CuboidyModel model = loaded.Value;

        // `LoadModel` fails only on the MANIFEST. Everything it referenced and
        // could not read comes back here, and a part with no shape is simply
        // absent from `Placements` -- so without this the model would draw short
        // and say nothing about it. Reported from here rather than from the node
        // so that twenty bodies do not repeat one package's complaints twenty
        // times; the first read is the only one that says anything.
        foreach (Cub.ProjectDiagnostic diagnostic in model.Project.Diagnostics)
        {
            GD.PushWarning($"cuboidy: {modelPath}: {diagnostic}");
        }

        foreach (Cub.UnresolvedPart unresolved in model.Project.Unresolved)
        {
            GD.PushWarning(
                $"cuboidy: {modelPath}: part '{unresolved.Name}' has no shape: {unresolved.Message}");
        }

        // Meshed from the REST placements, and the set of names is the same at
        // any pose: §6.5 moves a part and never adds or removes one. So this is
        // the complete mesh set, not a snapshot of one frame.
        var meshes = new Dictionary<string, ArrayMesh>();
        foreach (CubRt.Placement placement in model.Placements())
        {
            meshes[placement.Name] = CuboidyMeshBuilder.Build(model.BuildMesh(placement.Name));
        }

        var entry = new Entry(model, meshes);
        if (!live) Entries[modelPath] = entry;
        return entry;
    }

    /// <summary>
    /// Drop one package, or <paramref name="modelPath"/> null for all of them.
    /// For a consumer that swaps model files while running -- a mod reload, a
    /// test that writes a package and reads it back. Nothing calls it in the
    /// ordinary course of a game, where a package outlives the session.
    /// </summary>
    public static void Forget(string? modelPath = null)
    {
        if (modelPath == null) Entries.Clear();
        else Entries.Remove(modelPath);
    }
}
