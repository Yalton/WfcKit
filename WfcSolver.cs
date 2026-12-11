#nullable enable
using System;
using System.Collections.Generic;
using Godot;

namespace WfcKit;

/// <summary>
/// The cell storage the solver reads and writes. <see cref="WfcMapGenerator"/> implements this
/// over its own <see cref="GridMap"/>; a test implements it over a dictionary.
/// </summary>
/// <remarks>
/// This interface is the reason the algorithm is testable at all. In the source everything
/// lived on the `GridMap` subclass, so nothing could be exercised without an editor.
/// </remarks>
public interface IWfcGrid
{
    /// <summary>Tile id at a cell, or -1 for empty.</summary>
    int GetCell(Vector3I cell);

    /// <summary>Orientation index at a cell.</summary>
    int GetCellOrientation(Vector3I cell);

    /// <summary>Writes a tile, or -1 to clear.</summary>
    void SetCell(Vector3I cell, int id, int orientation = 0);
}

/// <summary>Which cell the solver collapses next.</summary>
public enum WfcSortingMode
{
    /// <summary>Most constrained first — the standard choice, and the one that fails least.</summary>
    Entropy,

    /// <summary>Positional sweep: X, then Z, then Y.</summary>
    Xzy,

    /// <summary>In the order cells were queued.</summary>
    None,
}

/// <summary>When a neighbouring cell joins the work queue.</summary>
public enum WfcCellAddingMode
{
    Always,
    WhenOneCanAdd,
    WhenAllCanAdd,
}

/// <summary>Tuning for one collapse run.</summary>
public sealed class WfcSettings
{
    public Vector3I MapStart { get; set; } = Vector3I.Zero;
    public Vector3I MapEnd { get; set; } = new(10, 10, 10);
    public WfcSortingMode Sorting { get; set; } = WfcSortingMode.Entropy;
    public WfcCellAddingMode AddingMode { get; set; } = WfcCellAddingMode.Always;
    public bool AllowUp { get; set; } = true;
    public bool AllowDown { get; set; }
    public bool ConflictRepair { get; set; } = true;
}

/// <summary>
/// Wave-function-collapse over a 3D grid, driven one cell per <see cref="Step"/>.
/// </summary>
/// <remarks>
/// Stepped rather than looped on purpose: the source ran one cell per frame with a delay so
/// the editor stayed responsive while a large map collapsed, and you could watch it work.
/// Call <see cref="Step"/> as fast or as slowly as you like; call it in a loop to collapse
/// instantly.
/// </remarks>
public sealed class WfcSolver
{
    private static readonly Vector3I[] Neighbours =
    {
        new(0, 0, -1),  // Front  (Z-)
        new(0, 0, 1),   // Back   (Z+)
        new(-1, 0, 0),  // Left   (X-)
        new(1, 0, 0),   // Right  (X+)
        new(0, -1, 0),  // Down   (Y-)
        new(0, 1, 0),   // Up     (Y+)
    };

    /// <summary>The face of a neighbour that touches us, for each direction we look in.</summary>
    private static readonly WfcFace[] OpposingFace =
    {
        WfcFace.Back,   // the cell in front of us presents its Back
        WfcFace.Front,
        WfcFace.Right,
        WfcFace.Left,
        WfcFace.Up,
        WfcFace.Down,
    };

    private readonly IWfcGrid _grid;
    private readonly MeshLibDefiner _definer;
    private readonly MeshLibRuleSet _rules;
    private readonly WfcSettings _settings;
    private readonly RandomNumberGenerator _rng;

    private readonly List<Vector3I> _waiting = new();
    private readonly List<Vector3I> _upWait = new();
    private readonly List<Vector3I> _downWait = new();
    private bool _seeded;
    private bool _begun;

    public WfcSolver(
        IWfcGrid grid, MeshLibDefiner definer, MeshLibRuleSet rules,
        WfcSettings? settings = null, RandomNumberGenerator? rng = null)
    {
        KitLive.Announce();
        _grid = grid ?? throw new ArgumentNullException(nameof(grid));
        _definer = definer ?? throw new ArgumentNullException(nameof(definer));
        _rules = rules ?? throw new ArgumentNullException(nameof(rules));
        _settings = settings ?? new WfcSettings();
        _rng = rng ?? new RandomNumberGenerator();
    }

    /// <summary>Cells still queued.</summary>
    public int RemainingCells => _waiting.Count + _upWait.Count + _downWait.Count;

    /// <summary>True while there is work left.</summary>
    public bool Running { get; private set; }

    /// <summary>The last cell that could not be filled, for debugging a failed collapse.</summary>
    public Vector3I? LastConflict { get; private set; }

    /// <summary>Number of cells that failed to collapse this run.</summary>
    public int ConflictCount { get; private set; }

    /// <summary>Clears the generation area and queues the start cell.</summary>
    public void Begin()
    {
        _waiting.Clear();
        _upWait.Clear();
        _downWait.Clear();
        _seeded = false;
        _begun = true;
        LastConflict = null;
        ConflictCount = 0;

        ClearArea();
        _waiting.Add(_settings.MapStart);
        Running = true;
    }

    /// <summary>Empties every cell in the generation area.</summary>
    public void ClearArea()
    {
        for (var x = _settings.MapStart.X; x < _settings.MapEnd.X; x++)
        for (var y = _settings.MapStart.Y; y < _settings.MapEnd.Y; y++)
        for (var z = _settings.MapStart.Z; z < _settings.MapEnd.Z; z++)
            _grid.SetCell(new Vector3I(x, y, z), -1);
    }

    /// <summary>
    /// Collapses one cell. Returns false once there is nothing left to do.
    /// </summary>
    public bool Step()
    {
        if (!Running) return false;

        if (_waiting.Count == 0)
        {
            // Vertical expansion is deferred so a floor finishes before walls start,
            // which produces far fewer conflicts than interleaving them.
            if (_upWait.Count > 0) { _waiting.AddRange(_upWait); _upWait.Clear(); return true; }
            if (_downWait.Count > 0) { _waiting.AddRange(_downWait); _downWait.Clear(); return true; }
            Running = false;
            return false;
        }

        var index = SelectCellIndex();
        var cell = _waiting[index];

        if (Collapse(cell)) AddAdjacent(cell);
        _waiting.RemoveAt(index);
        return true;
    }

    /// <summary>
    /// Collapses the whole map, calling <see cref="Begin"/> first if it has not been called.
    /// </summary>
    /// <returns>True if the run finished rather than hitting <paramref name="maxSteps"/>.</returns>
    /// <remarks>
    /// The implicit <see cref="Begin"/> exists because <c>Run</c> reads as "generate the map",
    /// and a solver that silently does nothing when you forget to start it is a trap — the
    /// demo fell into it. Calling <see cref="Begin"/> yourself and then <c>Run</c> to finish a
    /// partial collapse still works: the auto-begin fires only on a solver that has never run.
    /// </remarks>
    public bool Run(int maxSteps = 200_000)
    {
        if (!_begun) Begin();
        for (var i = 0; i < maxSteps; i++)
            if (!Step()) return true;
        return false;
    }

    private int SelectCellIndex()
    {
        switch (_settings.Sorting)
        {
            case WfcSortingMode.Entropy:
            {
                var scored = new List<(Vector3I Cell, float Entropy)>(_waiting.Count);
                foreach (var cell in _waiting)
                    scored.Add((cell, Entropy(ValidTiles(NeighbourRules(cell)))));

                scored.Sort((a, b) => a.Entropy.CompareTo(b.Entropy));
                _waiting.Clear();
                foreach (var entry in scored) _waiting.Add(entry.Cell);

                // Pick at random among the cells tied for lowest entropy, so a symmetric map
                // does not collapse in a visibly regular order.
                var tied = 0;
                while (tied < scored.Count && Mathf.IsEqualApprox(scored[tied].Entropy, scored[0].Entropy))
                    tied++;
                return _rng.RandiRange(0, Math.Max(0, tied - 1));
            }

            case WfcSortingMode.Xzy:
                _waiting.Sort((a, b) =>
                    a.X != b.X ? a.X.CompareTo(b.X) :
                    a.Z != b.Z ? a.Z.CompareTo(b.Z) : a.Y.CompareTo(b.Y));
                return 0;

            default:
                return 0;
        }
    }

    private bool Collapse(Vector3I cell)
    {
        if (_grid.GetCell(cell) != -1) return false;
        if (_seeded && !HasNeighbours(cell)) return false;

        var neighbourRules = NeighbourRules(cell);
        var allEmpty = true;
        foreach (var face in neighbourRules)
            if (face.Count > 0) { allEmpty = false; break; }

        if (!_seeded)
        {
            _seeded = true;
            if (allEmpty)
            {
                var starter = _rules.PickRandom(_definer.StarterTiles(), _rng);
                if (starter is null) return false;
                _grid.SetCell(cell, starter.Id, starter.Rotation);
                return true;
            }
        }

        if (allEmpty) return false;

        var valid = ValidTiles(neighbourRules);
        if (valid.Count == 0)
        {
            LastConflict = cell;
            ConflictCount++;
            Log.Warn($"no valid tile at {cell}");
            if (_settings.ConflictRepair) RepairAround(cell);
            return false;
        }

        var picked = PickWeighted(valid);
        _grid.SetCell(cell, picked.Id, picked.Rotation);
        return true;
    }

    /// <summary>What each of the six neighbours permits on the face it presents to this cell.</summary>
    private List<MeshLibRuleItem>[] NeighbourRules(Vector3I cell)
    {
        var faces = new List<MeshLibRuleItem>[6];
        for (var i = 0; i < 6; i++)
        {
            var rule = RuleAt(cell + Neighbours[i]);
            var list = new List<MeshLibRuleItem>();
            if (rule.Id >= 0)
                foreach (var entry in rule.Face(OpposingFace[i]))
                    if (entry is not null) list.Add(entry);
            faces[i] = list;
        }
        return faces;
    }

    private MeshLibRule RuleAt(Vector3I cell)
    {
        var id = _grid.GetCell(cell);
        if (id < 0) return new MeshLibRule { Id = -1 };

        var ignoreRotation = _definer.GetItemIgnoreRotation(id);
        var rotation = ignoreRotation ? 0 : _grid.GetCellOrientation(cell);
        return _rules.GetItem(id, ignoreRotation, rotation);
    }

    /// <summary>
    /// Tiles permitted by every neighbour that has an opinion. Neighbours with no rules —
    /// empty cells — do not constrain anything.
    /// </summary>
    private List<MeshLibRuleItem> ValidTiles(List<MeshLibRuleItem>[] neighbourRules)
    {
        var active = new List<List<MeshLibRuleItem>>();
        foreach (var face in neighbourRules)
            if (face.Count > 0) active.Add(face);

        var valid = new List<MeshLibRuleItem>();
        if (active.Count == 0) return valid;

        foreach (var candidate in active[0])
        {
            var ok = true;
            for (var i = 1; i < active.Count && ok; i++)
                ok = Contains(active[i], candidate);
            if (ok) valid.Add(candidate);
        }
        return valid;
    }

    private bool Contains(List<MeshLibRuleItem> list, MeshLibRuleItem tile)
    {
        foreach (var entry in list)
        {
            if (entry.Id != tile.Id) continue;
            if (_definer.GetItemIgnoreRotation(tile.Id)) return true;
            if (entry.Rotation == tile.Rotation) return true;
        }
        return false;
    }

    /// <summary>
    /// Shannon entropy over the candidate weights. Fewer, more lopsided options give lower
    /// entropy, so entropy sorting collapses the most-constrained cell first.
    /// </summary>
    public static float Entropy(IReadOnlyList<MeshLibRuleItem> candidates)
    {
        if (candidates.Count == 0) return 0f;

        var total = 0f;
        foreach (var candidate in candidates) total += Math.Max(0f, candidate.Weight);
        if (total <= 0f) return 0f;

        var entropy = 0f;
        foreach (var candidate in candidates)
        {
            var probability = Math.Max(0f, candidate.Weight) / total;
            if (probability > 0f) entropy -= probability * MathF.Log(probability) / MathF.Log(2f);
        }
        return entropy;
    }

    /// <summary>
    /// Weighted pick over candidates.
    /// </summary>
    /// <remarks>
    /// Proportional over the real weights. The source built a pool by repeating each entry
    /// <c>int(weight)</c> times, which truncates: a weight of 1.5 counted as 1, and anything
    /// below 1.0 counted as **zero** and could never be chosen at all. Authoring a rare tile
    /// at weight 0.2 silently removed it from the map.
    /// </remarks>
    private MeshLibRuleItem PickWeighted(IReadOnlyList<MeshLibRuleItem> candidates)
    {
        var total = 0f;
        foreach (var candidate in candidates) total += Math.Max(0f, candidate.Weight);

        if (total <= 0f) return candidates[_rng.RandiRange(0, candidates.Count - 1)];

        var roll = _rng.RandfRange(0f, total);
        var accumulated = 0f;
        foreach (var candidate in candidates)
        {
            accumulated += Math.Max(0f, candidate.Weight);
            if (roll <= accumulated) return candidate;
        }
        return candidates[^1];
    }

    private bool HasNeighbours(Vector3I cell)
    {
        foreach (var offset in Neighbours)
            if (_grid.GetCell(cell + offset) != -1) return true;
        return false;
    }

    private void AddAdjacent(Vector3I cell)
    {
        var start = _settings.MapStart;
        var end = _settings.MapEnd;

        if (cell.X - 1 >= start.X) TryQueue(cell + new Vector3I(-1, 0, 0), _waiting);
        if (cell.X + 1 < end.X) TryQueue(cell + new Vector3I(1, 0, 0), _waiting);
        if (cell.Z - 1 >= start.Z) TryQueue(cell + new Vector3I(0, 0, -1), _waiting);
        if (cell.Z + 1 < end.Z) TryQueue(cell + new Vector3I(0, 0, 1), _waiting);

        if (_settings.AllowDown && cell.Y - 1 >= start.Y) TryQueue(cell + new Vector3I(0, -1, 0), _downWait);
        if (_settings.AllowUp && cell.Y + 1 < end.Y) TryQueue(cell + new Vector3I(0, 1, 0), _upWait);
    }

    private void TryQueue(Vector3I cell, List<Vector3I> queue)
    {
        if (_grid.GetCell(cell) != -1) return;
        if (!HasNeighbours(cell)) return;
        if (!ShouldQueue(cell)) return;
        if (!queue.Contains(cell)) queue.Add(cell);
    }

    private bool ShouldQueue(Vector3I cell)
    {
        switch (_settings.AddingMode)
        {
            case WfcCellAddingMode.Always:
                return true;

            case WfcCellAddingMode.WhenOneCanAdd:
                foreach (var face in NeighbourRules(cell))
                    if (face.Count > 0) return true;
                return false;

            case WfcCellAddingMode.WhenAllCanAdd:
            {
                var rules = NeighbourRules(cell);
                for (var i = 0; i < 6; i++)
                    if (_grid.GetCell(cell + Neighbours[i]) != -1 && rules[i].Count == 0) return false;
                return true;
            }

            default:
                return false;
        }
    }

    /// <summary>
    /// Clears a 3×3 column around a failed cell and re-queues it, so the solver can try a
    /// different arrangement instead of leaving a hole.
    /// </summary>
    private void RepairAround(Vector3I cell)
    {
        for (var x = -1; x <= 1; x++)
        for (var z = -1; z <= 1; z++)
        {
            var target = cell + new Vector3I(x, 0, z);
            if (target.X < _settings.MapStart.X || target.X >= _settings.MapEnd.X) continue;
            if (target.Z < _settings.MapStart.Z || target.Z >= _settings.MapEnd.Z) continue;
            if (_grid.GetCell(target) == -1) continue;

            _grid.SetCell(target, -1);
            if (HasNeighbours(target) && ShouldQueue(target) && !_waiting.Contains(target))
                _waiting.Add(target);
        }
    }
}
