#nullable enable
using Godot;

namespace WfcKit;

/// <summary>
/// A <see cref="GridMap"/> that builds its own mesh library, learns adjacency rules from a
/// hand-painted example, and collapses a map from them — all from the inspector, in the editor.
/// </summary>
/// <remarks>
/// The editor workflow is the point of this module: define meshes → generate a library with
/// previews → paint a small example map by hand → generate rules from it → collapse a large
/// one. The algorithm on its own is a weekend project; the workflow around it is not.
/// <para>
/// The action properties (<see cref="GenerateMeshLibrary"/> and friends) are exported bools
/// that run on assignment and immediately reset themselves. That is the Godot idiom for an
/// inspector button, and it is why they always read false.
/// </para>
/// </remarks>
[Tool]
[GlobalClass]
public partial class WfcMapGenerator : GridMap, IWfcGrid
{
    private WfcSolver? _solver;
    private double _timeSinceStep;

    // ─────────────────────────────────────────────────────────────── safety

    /// <summary>
    /// Blocks every action while set. On by default so that dropping this node into a scene
    /// and clicking around the inspector cannot destroy anything.
    /// </summary>
    [Export] public bool GenerationLock { get; set; } = true;

    /// <summary>
    /// A second lock, specific to clearing, that re-arms itself after every clear.
    /// </summary>
    /// <remarks>
    /// Two locks rather than one because they guard different mistakes: the generation lock
    /// stops you running anything by accident, and this one stops the single irreversible
    /// action — wiping a map you hand-edited — from being one click away even after you have
    /// deliberately unlocked generation.
    /// </remarks>
    [Export] public bool CleanLock { get; set; } = true;

    /// <summary>Print conflicts as they happen.</summary>
    [Export] public bool DebugPrintErrors { get; set; } = true;

    // ──────────────────────────────────────────────────────── mesh library

    [ExportCategory("Mesh Library")]

    /// <summary>Tile definitions: meshes, collisions, weights, rotation and starter flags.</summary>
    [Export] public MeshLibDefiner MeshLibData { get; set; } = new();

    /// <summary>Inspector button: rebuild <see cref="GridMap.MeshLibrary"/> from the definer.</summary>
    [Export]
    public bool GenerateMeshLibrary
    {
        get => false;
        set
        {
            if (!value || GenerationLock || IsRunning) return;
            MeshLibrary = MeshLibData.BuildMeshLibrary();
        }
    }

    // ──────────────────────────────────────────────────────────── rules

    [ExportCategory("Rules")]

    /// <summary>Adjacency rules, normally produced by <see cref="GenerateRules"/>.</summary>
    [Export] public MeshLibRuleSet RuleSet { get; set; } = new();

    /// <summary>Add to the existing rules instead of replacing them.</summary>
    [Export] public bool AddMode { get; set; }

    /// <summary>
    /// Inspector button: read every painted cell and record what sits on each of its faces.
    /// </summary>
    [Export]
    public bool GenerateRules
    {
        get => false;
        set
        {
            if (!value || GenerationLock || IsRunning) return;
            LearnRules();
        }
    }

    // ─────────────────────────────────────────────────────── generation

    [ExportCategory("Generation")]

    [Export] public Vector3I MapStart { get; set; } = Vector3I.Zero;
    [Export] public Vector3I MapEnd { get; set; } = new(10, 10, 10);
    [Export] public WfcSortingMode Sorting { get; set; } = WfcSortingMode.Entropy;
    [Export] public WfcCellAddingMode AddingMode { get; set; } = WfcCellAddingMode.Always;
    [Export] public bool AllowUp { get; set; } = true;
    [Export] public bool AllowDown { get; set; }
    [Export] public bool ConflictRepair { get; set; } = true;

    /// <summary>
    /// Seconds between collapsed cells. Non-zero keeps the editor responsive on a large map
    /// and lets you watch the collapse happen; zero collapses as fast as frames allow.
    /// </summary>
    [Export] public double DelayBetweenSteps { get; set; } = 0.05;

    /// <summary>Optional fixed seed. Zero randomises.</summary>
    [Export] public ulong Seed { get; set; }

    /// <summary>Inspector button: clear the area and start collapsing.</summary>
    [Export]
    public bool GenerateMap
    {
        get => false;
        set
        {
            if (!value || GenerationLock || MeshLibData.Items.Count == 0) return;
            BeginGeneration();
        }
    }

    /// <summary>Inspector button: wipe the generation area. Requires both locks released.</summary>
    [Export]
    public bool ClearMap
    {
        get => false;
        set
        {
            if (!value || GenerationLock || CleanLock || IsRunning) return;
            BuildSolver().ClearArea();
            ClearBakedMeshes();
            CleanLock = true;      // re-arm, so a second wipe is never one click away
        }
    }

    // ───────────────────────────────────────────────────────── readouts

    /// <summary>True while a collapse is in progress.</summary>
    public bool IsRunning => _solver is { Running: true };

    /// <summary>Cells still queued — a live progress readout during generation.</summary>
    public int RemainingCells => _solver?.RemainingCells ?? 0;

    /// <summary>Cells that could not be filled this run.</summary>
    public int ConflictCount => _solver?.ConflictCount ?? 0;

    /// <summary>Where the last conflict happened, for inspecting a failed collapse.</summary>
    public Vector3I? LastConflict => _solver?.LastConflict;

    // ────────────────────────────────────────────────────────── driving

    public override void _Process(double delta)
    {
        if (_solver is not { Running: true }) return;

        _timeSinceStep += delta;
        if (_timeSinceStep < DelayBetweenSteps) return;
        _timeSinceStep = 0;

        _solver.Step();
    }

    /// <summary>Starts a collapse, clearing the area first.</summary>
    public void BeginGeneration()
    {
        KitLive.Announce();
        _solver = BuildSolver();
        ClearBakedMeshes();
        _solver.Begin();
        _timeSinceStep = 0;
    }

    /// <summary>
    /// Collapses the whole map immediately rather than one cell per frame. For runtime use,
    /// where nobody is watching the editor viewport.
    /// </summary>
    public bool GenerateImmediately(int maxSteps = 200_000)
    {
        _solver = BuildSolver();
        ClearBakedMeshes();
        _solver.Begin();
        return _solver.Run(maxSteps);
    }

    private WfcSolver BuildSolver()
    {
        var rng = new RandomNumberGenerator();
        if (Seed != 0) rng.Seed = Seed; else rng.Randomize();

        return new WfcSolver(this, MeshLibData, RuleSet, new WfcSettings
        {
            MapStart = MapStart,
            MapEnd = MapEnd,
            Sorting = Sorting,
            AddingMode = AddingMode,
            AllowUp = AllowUp,
            AllowDown = AllowDown,
            ConflictRepair = ConflictRepair,
        }, rng);
    }

    /// <summary>
    /// Learns adjacency rules from the cells currently painted into this GridMap.
    /// </summary>
    /// <remarks>
    /// This is the workflow's centre: you paint a small, correct example by hand, and the
    /// rules fall out of it. Nobody writes a six-face adjacency table by hand twice.
    /// </remarks>
    public void LearnRules()
    {
        if (!AddMode) RuleSet = new MeshLibRuleSet();

        foreach (var cell in GetUsedCells())
        {
            var id = GetCellItem(cell);
            if (id < 0 || id >= MeshLibData.Items.Count) continue;

            var item = MeshLibData.Items[id];
            if (item is null) continue;

            var rule = RuleSet.AddGetItem(id, item, GetCellItemOrientation(cell));

            Record(rule, cell, new Vector3I(0, 0, -1), WfcFace.Front);
            Record(rule, cell, new Vector3I(0, 0, 1), WfcFace.Back);
            Record(rule, cell, new Vector3I(-1, 0, 0), WfcFace.Left);
            Record(rule, cell, new Vector3I(1, 0, 0), WfcFace.Right);
            Record(rule, cell, new Vector3I(0, -1, 0), WfcFace.Down);
            Record(rule, cell, new Vector3I(0, 1, 0), WfcFace.Up);
        }
    }

    private void Record(MeshLibRule rule, Vector3I cell, Vector3I offset, WfcFace face)
    {
        var neighbour = cell + offset;
        var id = GetCellItem(neighbour);
        if (id < 0 || id >= MeshLibData.Items.Count) return;

        var item = MeshLibData.Items[id];
        if (item is null) return;

        rule.AddItem(face, id, item, GetCellItemOrientation(neighbour));
    }

    // ─────────────────────────────────────────────────────────── IWfcGrid

    int IWfcGrid.GetCell(Vector3I cell) => GetCellItem(cell);
    int IWfcGrid.GetCellOrientation(Vector3I cell) => GetCellItemOrientation(cell);
    void IWfcGrid.SetCell(Vector3I cell, int id, int orientation) => SetCellItem(cell, id, orientation);
}
