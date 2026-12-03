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
//
// A package can also be asked for AHEAD of the node that draws it (`Prepare`):
// read and meshed on a worker, then its engine meshes made a few at a time on
// the main thread (`Finish`), so the frame the first such body appears on pays
// for its nodes and nothing else.

using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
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

    /// <summary>
    /// The consumer's number for each cell of a part, carried on every vertex of the cell's faces
    /// (<see cref="CuboidyMeshBuilder.Stage(CubRt.MeshData, System.Func{int, int, int, int})"/>):
    /// given the package's path, the model as loaded and a part's name, a function from the cell's
    /// voxel coordinates to its number, or null for a part that carries none. A game that recolours
    /// a body in colours a player chose might answer which of those colours the cell takes; set it
    /// once, before anything is meshed. Called on the worker that reads the package, with the model
    /// it read.
    /// </summary>
    public static System.Func<string, CubRt.CuboidyModel, string, System.Func<int, int, int, int>?>? CellTags
    {
        get;
        set;
    }

    /// <summary>
    /// Whether a part is greedy-meshed (<see cref="CuboidyMeshBuilder.Stage(CubRt.MeshData, System.Func{int, int, int, int}, bool)"/>):
    /// given the package's path, the model as loaded and a part's name. Null -- the default --
    /// merges nothing. <c>(_, _, _) =&gt; true</c> merges every part; answer false for a part
    /// whose faces something reads one cell at a time beyond what <see cref="CellTags"/> keeps
    /// apart (a part that breaks apart voxel by voxel, say). Set before anything is meshed: a
    /// package already in the cache keeps the meshes it was made with until
    /// <see cref="Forget"/>. Called on the worker that reads the package.
    /// </summary>
    public static System.Func<string, CubRt.CuboidyModel, string, bool>? MergeFaces
    {
        get;
        set;
    }

    /// <summary>
    /// Which files a package may read besides its manifest (SPEC §8;
    /// <see cref="Cub.ReferenceScope"/>): given the package's path, the scope to load it
    /// with. Null -- the default -- reads every package with <c>Package</c>, inside its own
    /// folder. A game that draws models other players sent answers <c>None</c> for those, so
    /// a received body cannot name a file at all, and the cache, which is what the drawing
    /// nodes read through, enforces it. Set before anything is read: a package already in the
    /// cache keeps what it was read with until <see cref="Forget"/>. Called on the worker that
    /// reads the package.
    /// </summary>
    public static System.Func<string, Cub.ReferenceScope>? References
    {
        get;
        set;
    }

    // Keyed by the package directory, which is what a caller names. Not
    // synchronised: nodes are built on the main thread, and a lock here would
    // be protecting against a caller that cannot exist yet. The same holds for
    // `Pending`: a worker touches its own task and nothing in here.
    private static readonly Dictionary<string, Entry> Entries = new();
    private static readonly Dictionary<string, Ticket> Pending = new();

    // Packages whose reading THREW -- a CellTags or MergeFaces that failed on
    // them, or the meshing itself -- reported once and not read again until
    // `Forget`. A package that merely does not load is not kept here: that
    // is the file's state, which can change, and it costs a parse to find
    // out. An exception from the consumer's own code is the same on every
    // read, and without this it was thrown again on every draw.
    private static readonly HashSet<string> Faulted = new();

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
    ///
    /// A package already being prepared (<see cref="Prepare"/>) is finished
    /// here, waiting for whatever of the worker's part is left.
    ///
    /// A package whose reading threw is reported once and is null from then
    /// on, until <see cref="Forget"/>; it is not thrown into the caller.
    /// </remarks>
    public static Entry? Get(string modelPath)
    {
        if (string.IsNullOrEmpty(modelPath)) return null;

        bool live = Engine.IsEditorHint();
        if (!live && Entries.TryGetValue(modelPath, out Entry? cached)) return cached;
        if (!live && Faulted.Contains(modelPath)) return null;

        if (!live && Pending.TryGetValue(modelPath, out Ticket? ahead))
        {
            Finish(ahead, double.PositiveInfinity);
            return Entries.GetValueOrDefault(modelPath);
        }

        var ticket = new Ticket(modelPath, ReadNow(modelPath));
        ticket.Put(double.PositiveInfinity);
        Entry? entry = ticket.Complete();
        if (!live) Keep(ticket, entry);
        return entry;
    }

    /// <summary>
    /// Start reading and meshing <paramref name="modelPath"/> on a worker, for a
    /// body that will be put up later: the parse and the meshing are what a
    /// package's first body used to pay for on its own frame, and most of that
    /// is the first time the process runs the code at all. Null when there is
    /// nothing to prepare -- the package is already in, the path is empty, or
    /// this is the editor, which never caches -- and the same ticket for a
    /// package already being prepared.
    /// </summary>
    public static Ticket? Prepare(string modelPath)
    {
        if (string.IsNullOrEmpty(modelPath) || Engine.IsEditorHint()) return null;
        if (Entries.ContainsKey(modelPath) || Faulted.Contains(modelPath)) return null;
        if (Pending.TryGetValue(modelPath, out Ticket? preparing)) return preparing;

        var ticket = new Ticket(modelPath, Task.Run(() => Read(modelPath)));
        Pending[modelPath] = ticket;
        return ticket;
    }

    /// <summary>
    /// Make a prepared package's engine meshes, spending about
    /// <paramref name="budgetMs"/> of this frame on them (at least one part),
    /// and true once the package is in -- or would not load, which has then
    /// been reported. False while the worker is still reading, without waiting
    /// for it, unless the budget is unbounded (<see cref="Get"/>).
    /// </summary>
    public static bool Finish(Ticket ticket, double budgetMs)
    {
        if (ticket.Done) return true;
        if (!ticket.Work.IsCompleted && !double.IsPositiveInfinity(budgetMs)) return false;
        if (!ticket.Put(budgetMs)) return false;

        Pending.Remove(ticket.Path);
        Keep(ticket, ticket.Complete());
        return true;
    }

    // What a finished ticket leaves behind: its entry, or, when reading threw,
    // that it did.
    private static void Keep(Ticket ticket, Entry? entry)
    {
        if (entry != null) Entries[ticket.Path] = entry;
        else if (ticket.Threw) Faulted.Add(ticket.Path);
    }

    /// <summary>
    /// Drop one package, or <paramref name="modelPath"/> null for all of them,
    /// so the next draw reads it again -- and a package whose reading threw is
    /// tried again too. For a consumer that is done with a set of packages --
    /// leaving a world whose bodies other players brought -- or that swaps
    /// model files while running: a mod reload, a test that writes a package
    /// and reads it back. A package still being prepared is not dropped; it
    /// comes in when it is finished.
    /// </summary>
    public static void Forget(string? modelPath = null)
    {
        if (modelPath == null)
        {
            Entries.Clear();
            Faulted.Clear();
        }
        else
        {
            Entries.Remove(modelPath);
            Faulted.Remove(modelPath);
        }
    }

    // What a worker can do with a package: everything but the engine's part.
    // The model, or why it would not load, and every part that resolved to a
    // shape, staged for the engine in the order the model places them.
    internal sealed record Staging(
        Cub.Result<CubRt.CuboidyModel> Loaded,
        IReadOnlyList<KeyValuePair<string, CuboidyMeshBuilder.Staged>> Parts,
        double WorkMs);

    // `Read` on this thread, with what it throws kept in the task rather than
    // thrown here -- the same shape `Prepare`'s worker leaves, so one ticket
    // handles both.
    private static Task<Staging> ReadNow(string modelPath)
    {
        try
        {
            return Task.FromResult(Read(modelPath));
        }
        catch (System.Exception e)
        {
            return Task.FromException<Staging>(e);
        }
    }

    private static Staging Read(string modelPath)
    {
        var clock = Stopwatch.StartNew();
        Cub.ReferenceScope scope = References?.Invoke(modelPath) ?? Cub.ReferenceScope.Package;
        Cub.Result<CubRt.CuboidyModel> loaded = CuboidyPackageReader.LoadModel(modelPath, scope);
        var parts = new List<KeyValuePair<string, CuboidyMeshBuilder.Staged>>();
        if (loaded.Ok)
        {
            // Meshed from the REST placements, and the set of names is the same at
            // any pose: §6.5 moves a part and never adds or removes one. So this is
            // the complete mesh set, not a snapshot of one frame.
            CubRt.CuboidyModel model = loaded.Value;
            foreach (CubRt.Placement placement in model.Placements())
            {
                parts.Add(new KeyValuePair<string, CuboidyMeshBuilder.Staged>(
                    placement.Name, CuboidyMeshBuilder.Stage(model.BuildMesh(placement.Name),
                        CellTags?.Invoke(modelPath, model, placement.Name),
                        MergeFaces?.Invoke(modelPath, model, placement.Name) == true)));
            }
        }

        return new Staging(loaded, parts, clock.Elapsed.TotalMilliseconds);
    }

    /// <summary>
    /// One package on its way in: the worker's task, and what the main thread
    /// has made of it so far. What it cost is kept for whoever prepared it to
    /// report -- the worker's time, how much of it the main thread waited for,
    /// and the engine meshes' time and how many frames they were spread over.
    /// </summary>
    public sealed class Ticket
    {
        internal Ticket(string path, Task<Staging> work)
        {
            Path = path;
            Work = work;
        }

        public string Path { get; }
        internal Task<Staging> Work { get; }

        /// <summary>The package is in, or would not load.</summary>
        public bool Done { get; private set; }

        /// <summary>Whether it loaded; meaningful once <see cref="Done"/>.</summary>
        public bool Loaded { get; private set; }

        /// <summary>Whether reading it threw (reported, and not tried again until
        /// <see cref="Forget"/>); meaningful once <see cref="Done"/>.</summary>
        public bool Threw => Work.IsFaulted;

        public int Parts => _meshes.Count;
        public double WorkMs { get; private set; }
        public double WaitedMs { get; private set; }
        public double PutMs { get; private set; }

        /// <summary>How many calls made engine meshes: one when the body's own frame
        /// had to (<see cref="Get"/>), more when they were spread ahead of it.</summary>
        public int Frames { get; private set; }

        private readonly Dictionary<string, ArrayMesh> _meshes = new();
        private int _next;

        // Engine meshes from the staged parts until the budget is spent, waiting
        // for the worker first if it is not done. True once every part has one.
        // A worker that threw has nothing to put, and is done.
        internal bool Put(double budgetMs)
        {
            var waiting = Stopwatch.StartNew();
            ((System.IAsyncResult)Work).AsyncWaitHandle.WaitOne();
            WaitedMs += waiting.Elapsed.TotalMilliseconds;
            if (Work.IsFaulted) return true;
            Staging staging = Work.Result;
            WorkMs = staging.WorkMs;

            int before = _next;
            var putting = Stopwatch.StartNew();
            while (_next < staging.Parts.Count)
            {
                KeyValuePair<string, CuboidyMeshBuilder.Staged> part = staging.Parts[_next++];
                _meshes[part.Key] = CuboidyMeshBuilder.Build(part.Value);
                if (putting.Elapsed.TotalMilliseconds >= budgetMs) break;
            }

            PutMs += putting.Elapsed.TotalMilliseconds;
            if (_next > before) Frames++;
            return _next >= staging.Parts.Count;
        }

        // The entry, with the package's complaints reported -- here rather than
        // from the node so that twenty bodies do not repeat one package's
        // complaints twenty times, and on the main thread rather than on the
        // worker that read it. Null when the package did not load, or reading
        // it threw.
        internal Entry? Complete()
        {
            Done = true;
            if (Work.IsFaulted)
            {
                System.Exception e = Work.Exception!.GetBaseException();
                GD.PushError($"cuboidy: cannot load '{Path}': reading it threw {e}");
                return null;
            }

            Staging staging = Work.Result;
            if (!staging.Loaded.Ok)
            {
                GD.PushError(
                    $"cuboidy: cannot load '{Path}': [{staging.Loaded.Code}] {staging.Loaded.Message}");
                return null;
            }

            CubRt.CuboidyModel model = staging.Loaded.Value;

            // `LoadModel` fails only on the MANIFEST. Everything it referenced and
            // could not read comes back here, and a part with no shape is simply
            // absent from `Placements` -- so without this the model would draw short
            // and say nothing about it.
            foreach (Cub.ProjectDiagnostic diagnostic in model.Project.Diagnostics)
            {
                GD.PushWarning($"cuboidy: {Path}: {diagnostic}");
            }

            foreach (Cub.UnresolvedPart unresolved in model.Project.Unresolved)
            {
                GD.PushWarning(
                    $"cuboidy: {Path}: part '{unresolved.Name}' has no shape: {unresolved.Message}");
            }

            Loaded = true;
            return new Entry(model, _meshes);
        }
    }
}
