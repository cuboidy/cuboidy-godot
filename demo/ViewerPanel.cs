// The demo's controls: pick a model, pick a clip, play it, scrub it.
//
// Built in code rather than authored as a `.tscn`. Two dozen `Control` nodes
// with their layout flags spelled out in a scene file are harder to read than
// the twenty lines that produce them, and none of it is what the addon is for
// — a game embeds `CuboidyModelInstance3D`, not this.
//
// The model list is read from the filesystem rather than exported, so dropping
// a package into `demo/models/` is all it takes to see it here. `DirAccess`
// reads `res://` the same way `CuboidyPackageReader` does, so this survives
// export for the same reason that does.

using Godot;
using Cub = Cuboidy;

namespace CuboidyGodot.Demo;

public partial class ViewerPanel : CanvasLayer
{
    [Export] public DemoRig? Rig { get; set; }

    [Export] public CuboidyModelInstance3D? Model { get; set; }

    [Export] public string ModelsDirectory { get; set; } = "res://demo/models";

    // The label an empty `Clip` gets. Rest is the ABSENCE of a clip, so it
    // cannot be one of the names — but it still needs a row to select.
    private const string RestItem = "(rest pose)";

    private readonly OptionButton _models = new();
    private readonly OptionButton _clips = new();
    private readonly Button _play = new();
    private readonly HSlider _speed = new();
    private readonly HSlider _time = new();
    private readonly CheckButton _grid = new() { Text = "Grid" };
    private readonly Label _info = new();
    private MarginContainer _frame = null!;
    private bool _scrubbing;
    private bool _measured;

    public override void _Ready()
    {
        Build();
        FillModels();
        FillClips();
    }

    public override void _Process(double delta)
    {
        Measure();
        // `G` toggles the same thing, so the button follows the grid rather
        // than the grid following the button.
        if (Rig?.Grid is not null) _grid.SetPressedNoSignal(Rig.Grid.Visible);
        if (Model is null) return;

        _play.Text = Model.Playing ? "Pause" : "Play";

        double duration = Duration();
        _time.MaxValue = duration > 0 ? duration : 1;
        _time.Editable = duration > 0;
        // Not while a drag is in flight: writing the model's time back into the
        // slider under the cursor makes it fight the hand holding it.
        if (!_scrubbing) _time.SetValueNoSignal(Model.Time);

        _info.Text = Describe();
    }

    // Tell the camera how much of the window this covers, and re-fit once the
    // first layout pass has given the panel a width.
    //
    // It cannot be done in `_Ready`: a `Control` has no size until the layout
    // runs, and `DemoRig._Ready` — which does the first fit — happens BEFORE
    // that, being the parent of everything here.
    private void Measure()
    {
        if (Rig?.Camera is null) return;

        float inset = _frame.Size.X + _frame.Position.X;
        if (Mathf.IsEqualApprox(Rig.Camera.LeftInset, inset)) return;

        Rig.Camera.LeftInset = inset;
        if (_measured) return;
        _measured = true;
        Rig.FrameModel();
    }

    private void Build()
    {
        // Full height rather than a floating box in the corner. The camera
        // reserves a COLUMN of the window — reserving one for a panel that
        // only covers its top quarter would throw away more of the view than
        // the panel occupies — so the panel may as well fill the column it
        // costs, and it reads as a tool rather than as something in the way.
        var margin = new MarginContainer();
        margin.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.LeftWide);
        foreach (string side in new[] { "left", "top", "right", "bottom" })
        {
            margin.AddThemeConstantOverride($"margin_{side}", 12);
        }

        AddChild(margin);
        _frame = margin;

        var panel = new PanelContainer();
        margin.AddChild(panel);

        var inner = new MarginContainer();
        foreach (string side in new[] { "left", "top", "right", "bottom" })
        {
            inner.AddThemeConstantOverride($"margin_{side}", 10);
        }

        panel.AddChild(inner);

        var column = new VBoxContainer { CustomMinimumSize = new Vector2(210, 0) };
        inner.AddChild(column);

        column.AddChild(Row("Model", _models));
        column.AddChild(Row("Clip", _clips));

        _play.CustomMinimumSize = new Vector2(70, 0);
        _speed.MinValue = 0.1;
        _speed.MaxValue = 3;
        _speed.Step = 0.1;
        _speed.Value = 1;
        _speed.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        var transport = new HBoxContainer();
        transport.AddChild(_play);
        transport.AddChild(new Label { Text = "Speed" });
        transport.AddChild(_speed);
        column.AddChild(transport);

        _time.MinValue = 0;
        _time.Step = 0.001;
        _time.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        var scrub = new HBoxContainer();
        scrub.AddChild(new Label { Text = "Time" });
        scrub.AddChild(_time);
        column.AddChild(scrub);

        column.AddChild(_grid);

        _info.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        column.AddChild(_info);

        column.AddChild(new Control { SizeFlagsVertical = Control.SizeFlags.ExpandFill });
        column.AddChild(new Label
        {
            Text = "drag  turn\nwheel  zoom\nright-drag  pan\nF  fit\nSpace  play\nG  grid",
            Modulate = new Color(1, 1, 1, 0.5f),
        });

        _models.ItemSelected += OnModelChosen;
        _clips.ItemSelected += OnClipChosen;
        _play.Pressed += () => { if (Model is not null) Model.Playing = !Model.Playing; };
        _speed.ValueChanged += value => { if (Model is not null) Model.Speed = (float)value; };
        _time.ValueChanged += value => { if (Model is not null) Model.Time = value; };
        _time.DragStarted += () => _scrubbing = true;
        _time.DragEnded += _ => _scrubbing = false;
        _grid.Toggled += on => { if (Rig?.Grid is not null) Rig.Grid.Visible = on; };
    }

    private static Control Row(string label, Control control)
    {
        var row = new HBoxContainer();
        row.AddChild(new Label { Text = label, CustomMinimumSize = new Vector2(48, 0) });
        control.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        row.AddChild(control);
        return row;
    }

    private void FillModels()
    {
        _models.Clear();
        string root = ModelsDirectory.TrimEnd('/');
        foreach (string name in DirAccess.GetDirectoriesAt(root))
        {
            // A directory is a package when it has the §3 anchor in it, which
            // is the only test there is — the name means nothing.
            if (!FileAccess.FileExists($"{root}/{name}/{Cub.Project.ManifestFile}")) continue;
            _models.AddItem(name);
            if (Model is not null && Model.ModelPath.TrimEnd('/') == $"{root}/{name}")
            {
                _models.Selected = _models.ItemCount - 1;
            }
        }

        if (_models.ItemCount == 0) GD.PushWarning($"demo: no packages under {root}");
    }

    private void FillClips()
    {
        _clips.Clear();
        _clips.AddItem(RestItem);
        if (Model?.Model is null) return;

        foreach (string clip in Model.Model.Clips.Keys)
        {
            _clips.AddItem(clip);
            if (clip == Model.Clip) _clips.Selected = _clips.ItemCount - 1;
        }
    }

    private void OnModelChosen(long index)
    {
        if (Model is null) return;

        Model.ModelPath = $"{ModelsDirectory.TrimEnd('/')}/{_models.GetItemText((int)index)}";
        // A model that has one clip should arrive playing it; a model with none
        // arrives at rest. Either way the previous model's clip name is gone.
        // `Clips` is an ordered LIST of pairs as well as a map, which is the
        // only way to ask for "the first one" — `Keys` is an `IEnumerable`.
        Model.Clip = Model.Model?.Clips.Count > 0 ? Model.Model.Clips[0].Key : string.Empty;
        FillClips();
        Rig?.FrameModel();
    }

    private void OnClipChosen(long index)
    {
        if (Model is null) return;
        string chosen = _clips.GetItemText((int)index);
        Model.Clip = chosen == RestItem ? string.Empty : chosen;
        // The clip decides how far the model travels, so it decides the fit.
        Rig?.FrameModel();
    }

    private double Duration() =>
        Model?.Model is not null
        && Model.Clip.Length > 0
        && Model.Model.Clips.TryGetValue(Model.Clip, out Cub.InlineAnimation? clip)
            ? clip.Duration
            : 0;

    private string Describe()
    {
        if (Model?.Model is null) return "no model";

        Cub.ResolvedProject project = Model.Model.Project;
        int clips = Model.Model.Clips.Count;
        string text = $"{project.Parts.Count} parts · {clips} clip{(clips == 1 ? "" : "s")}";
        if (Model.SocketNames.Count > 0) text += $" · sockets: {string.Join(", ", Model.SocketNames)}";
        if (!Model.Model.Resolved) text += "\nunresolved — see the output panel";
        return text;
    }
}
