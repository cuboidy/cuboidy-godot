// `PackageLoader.LoadDirectory` read through Godot's `FileAccess` instead of
// `System.IO`, so a package can be loaded from `res://` — including from
// inside an exported `.pck`, where the files have no path on disk at all.
//
// This REPLICATES that method's sequence rather than wrapping it, and the
// library is explicit that this is the supported way in: "`ResolveProject`
// takes a map of file texts and never touches IO — which is exactly why a C#
// loader can reuse the decomposition... the SEQUENCE is the contract, not that
// code." Everything below `LoadDirectory` is public and IO-free. The eight
// steps below are its eight steps, in its order, and its comments are worth
// reading before changing any of them.
//
// It also removes `ProjectSettings.GlobalizePath` from the addon: `FileAccess`
// takes `res://`, `user://` and an absolute OS path alike, so one reader
// covers a model shipped in the game and a model sitting somewhere on the
// machine, which the globalized form only ever half-covered.

using System;
using System.Collections.Generic;
using System.Text;
using Godot;
using Cub = Cuboidy;
using CubRt = Cuboidy.Runtime;

namespace CuboidyGodot;

public static class CuboidyPackageReader
{
    public static Cub.Result<CubRt.CuboidyModel> LoadModel(string directory)
    {
        Cub.Result<Cub.CuboidyPackage> package = LoadDirectory(directory);
        return package.Ok
            ? Cub.Result.Ok(CubRt.CuboidyModel.From(package.Value))
            : package.ToError<CubRt.CuboidyModel>();
    }

    // Fails only on the MANIFEST — absent, not JSON, or not a valid §6
    // document. Everything the manifest referenced and could not be read comes
    // back as a diagnostic on `Project`, because a package with one unreadable
    // geometry file still has a manifest and a part list, and a caller
    // deciding what to do about it needs both.
    public static Cub.Result<Cub.CuboidyPackage> LoadDirectory(string directory)
    {
        if (directory is null) throw new ArgumentNullException(nameof(directory));

        string manifestPath = Combine(directory, Cub.Project.ManifestFile);
        Cub.Result<string> manifestText = ReadPackageFile(manifestPath);
        if (!manifestText.Ok) return manifestText.ToError<Cub.CuboidyPackage>();

        Cub.Result<Cub.Manifest> parsed = Cub.ManifestReader.ParseManifestText(manifestText.Value);
        if (!parsed.Ok)
        {
            return Cub.Result.Err<Cub.CuboidyPackage>(
                parsed.Code, $"{manifestPath}: {parsed.Message}", parsed.Path);
        }

        Cub.Manifest manifest = parsed.Value;
        var files = new Dictionary<string, string>(StringComparer.Ordinal);

        // Round one: everything the manifest names directly.
        Cub.ProjectPaths paths = Cub.Project.ProjectFilePaths(manifest);
        foreach (string reference in paths.Geometry) Stage(directory, reference, files);
        foreach (string reference in paths.Animations) Stage(directory, reference, files);

        // Round two: the §7.4 palette references, which only became visible
        // once the geometry files above were parsed. The parse is thrown away
        // — a package is a handful of small files, and parsing twice is
        // cheaper than threading a callback through the resolver.
        Cub.GeometryStage staged = Cub.Project.ResolveGeometries(manifest, files);
        foreach (string reference in Cub.Project.PalettePathsOf(staged.Geometries))
        {
            Stage(directory, reference, files);
        }

        return Cub.Result.Ok(new Cub.CuboidyPackage(
            directory, manifest, Cub.Project.ResolveProject(manifest, files), files));
    }

    // An unreadable reference is NOT reported here: `ResolveProject` already
    // reports an absent map entry as `missing` against the package-relative
    // path — the path the author wrote — and duplicating it would say the same
    // thing twice in two vocabularies.
    private static void Stage(
        string directory,
        string reference,
        Dictionary<string, string> files)
    {
        if (files.ContainsKey(reference)) return;
        Cub.Result<string> text = ReadPackageFile(Combine(directory, reference));
        if (text.Ok) files[reference] = text.Value;
    }

    // UTF-8, and the BOM is NOT stripped — the whole reason this reads BYTES
    // rather than calling `FileAccess.GetAsText`.
    //
    // SPEC §9 forbids a BOM. The reference enforces it only by `JSON.parse`
    // throwing on the U+FEFF it finds at the head of the text, so leaving the
    // character in the string is what makes every implementation agree: the
    // failure arrives from the JSON parser, with the same code, against the
    // same file. A reader that quietly strips it accepts what the reference
    // rejects, and nothing downstream ever notices.
    //
    // Decoding is lossy for the same reason — `throwOnInvalidBytes: false`, so
    // a corrupt byte becomes U+FFFD and reaches the JSON parser instead of
    // failing here. Both flags mirror `PackageLoader.ReadPackageFile` exactly.
    private static Cub.Result<string> ReadPackageFile(string path)
    {
        byte[] bytes = FileAccess.GetFileAsBytes(path);
        if (FileAccess.GetOpenError() != Error.Ok)
        {
            return Cub.Result.Err<string>(Cub.CuboidyErrorCode.Missing, $"cannot read {path}");
        }

        return Cub.Result.Ok(new UTF8Encoding(false, false).GetString(bytes));
    }

    // A package-relative §8 path is forward-slashed, and so is every path
    // Godot takes — `res://`, `user://` and an OS path alike — so unlike
    // `PackageLoader` there is no platform separator to translate to.
    //
    // `SimplifyPath` is here because §8 permits a leading `..`: a package can
    // name a file beside it, `NormalizeRefPath` preserves that, and it reaches
    // here. `System.IO` leaves the segment for the OS to resolve; Godot's
    // virtual filesystem has no OS to hand it to, and a `.pck` lookup is a
    // literal match on the stored path.
    private static string Combine(string directory, string reference) =>
        $"{directory.TrimEnd('/')}/{reference}".SimplifyPath();
}
