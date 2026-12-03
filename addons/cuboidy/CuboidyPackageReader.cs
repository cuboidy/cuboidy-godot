// A package read through Godot's `FileAccess` instead of `System.IO`, so it
// can be loaded from `res://` — including from inside an exported `.pck`,
// where the files have no path on disk at all — or from `user://` or an
// absolute OS path, which `FileAccess` takes alike.
//
// The walk itself is the library's: `PackageLoader.Load(directory, read)`
// reads the manifest, the files it names and the palettes those name, and
// resolves the project. This file only supplies `read`. It used to copy the
// walk step for step, and a copy is how a palette the manifest names went
// unread here as it did everywhere else (cuboidy aabae4d); handing over a
// reader means the next such fix arrives with the library.

using System;
using System.Text;
using Godot;
using Cub = Cuboidy;
using CubRt = Cuboidy.Runtime;

namespace CuboidyGodot;

public static class CuboidyPackageReader
{
    public static Cub.Result<CubRt.CuboidyModel> LoadModel(
        string path, Cub.ReferenceScope scope = Cub.ReferenceScope.Package)
    {
        Cub.Result<Cub.CuboidyPackage> package = LoadDirectory(path, scope);
        return package.Ok
            ? Cub.Result.Ok(CubRt.CuboidyModel.From(package.Value))
            : package.ToError<CubRt.CuboidyModel>();
    }

    // `path` is a package directory — the folder holding `cuboidy.json` (SPEC
    // §3) — or one `.json` file that is a whole model of one file.
    //
    // Fails only on the MANIFEST — absent, not JSON, or not a valid §6
    // document. Everything the manifest referenced and could not be read comes
    // back as a diagnostic on `Project`, because a package with one unreadable
    // geometry file still has a manifest and a part list, and a caller
    // deciding what to do about it needs both.
    //
    // References stay inside the package's folder unless `scope` says
    // otherwise (SPEC §8): a `../` path is never opened by default. For a
    // model received from elsewhere — a player's import filed under a name of
    // its own beside other imports — pass `ReferenceScope.None`, so it is read
    // from its one file and can name nothing beside it.
    public static Cub.Result<Cub.CuboidyPackage> LoadDirectory(
        string path, Cub.ReferenceScope scope = Cub.ReferenceScope.Package)
    {
        if (path is null) throw new ArgumentNullException(nameof(path));

        // A package may also be ONE file, and then the path names that file
        // rather than the folder holding it. This is not a relaxation of the
        // format: §6.9 is explicit that an all-inline manifest never looks in
        // the geometry list, which is what makes the one-file form possible.
        // What is added here is only that such a manifest need not be CALLED
        // `cuboidy.json` — a game keeping models people imported may file each
        // under a name of its own (a content hash), and a folder of packages
        // cannot hold twenty files of one name. So the reader answers the
        // manifest's name with the file it was given.
        //
        // Everything else is unchanged: references still resolve against the
        // folder the manifest sits in (§8), so a one-file package that names a
        // file beside it still reads it, and one that names a file that is not
        // there gets the same `missing` diagnostic any other package would.
        // Hence `scope`: the folder of a one-file model is often not its own.
        bool single = path.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
        string root = single ? Parent(path) : path;

        Cub.Result<Cub.CuboidyPackage> loaded = Cub.PackageLoader.Load(root, reference =>
            ReadPackageFile(single && reference == Cub.Project.ManifestFile ? path : Combine(root, reference)), scope);

        // A manifest failure names `<root>/cuboidy.json`; for a file under a
        // name of its own, say that name instead.
        if (!loaded.Ok && single)
        {
            // The label `PackageLoader.Load` writes.
            string named = root.Length == 0
                ? Cub.Project.ManifestFile
                : $"{root.TrimEnd(Separators)}/{Cub.Project.ManifestFile}";
            return Cub.Result.Err<Cub.CuboidyPackage>(
                loaded.Code, loaded.Message.Replace(named, path), loaded.Path);
        }

        return loaded;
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
    //
    // Opened as a file of its own rather than through
    // `FileAccess.GetFileAsBytes`, whose failure is read back off
    // `FileAccess.GetOpenError` — one answer for the whole process, so a
    // package read on a worker (`CuboidyModelCache.Prepare`) could be told of
    // a failure the main thread had at the same moment, or miss its own. A
    // file that does not open is null, and that is the answer.
    private static string? ReadPackageFile(string path)
    {
        using FileAccess? file = FileAccess.Open(path, FileAccess.ModeFlags.Read);
        if (file == null) return null;

        byte[] bytes = file.GetBuffer((long)file.GetLength());
        return new UTF8Encoding(false, false).GetString(bytes);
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
        directory.Length == 0 ? reference : $"{directory.TrimEnd('/')}/{reference}".SimplifyPath();

    // The folder a one-file package sits in, which is what its own references
    // resolve against (§8). Empty for a bare file name, which `Combine` then
    // turns back into that same name.
    //
    // Both separators, because this is the one path that may have come from
    // `System.IO.Path.Combine` — a package sitting in the player's own folder,
    // rather than one addressed with a `res://` the engine spells itself.
    private static string Parent(string file)
    {
        int cut = file.LastIndexOfAny(Separators);
        return cut <= 0 ? string.Empty : file.Substring(0, cut);
    }

    private static readonly char[] Separators = { '/', '\\' };
}
