#nullable enable
using Godot;
using Godot.Collections;

namespace WfcKit;

/// <summary>One tile definition: the mesh, its collision, and how the solver may use it.</summary>
[Tool]
[GlobalClass]
public partial class MeshLibItem : Resource
{
    [Export] public Mesh? Mesh { get; set; }
    [Export] public Shape3D? Collision { get; set; }

    /// <summary>Build a trimesh collider from <see cref="Mesh"/> instead of using
    /// <see cref="Collision"/>.</summary>
    [Export] public bool AutoGenerateCollision { get; set; } = true;

    /// <summary>
    /// Treat every orientation of this tile as interchangeable. Rules recorded for one
    /// rotation then apply to all of them, which is what you want for a symmetric tile and
    /// badly wrong for an asymmetric one.
    /// </summary>
    [Export] public bool IgnoreRotation { get; set; } = true;

    /// <summary>May the solver seed an empty map with this tile?</summary>
    [Export] public bool StarterTile { get; set; } = true;

    /// <summary>Selection weight. See the README — fractional weights are honoured here,
    /// unlike in the source.</summary>
    [Export] public float Weight { get; set; } = 1f;

    [Export] public string ObjectName { get; set; } = string.Empty;

    [Export] public Transform3D Transform { get; set; } = Transform3D.Identity;
}

/// <summary>One tile permitted on one face of another tile.</summary>
[Tool]
[GlobalClass]
public partial class MeshLibRuleItem : Resource
{
    [Export] public int Id { get; set; }
    [Export] public string ObjectName { get; set; } = string.Empty;
    [Export] public int Rotation { get; set; }
    [Export] public float Weight { get; set; } = 1f;
}

/// <summary>
/// Everything one tile-and-rotation permits on each of its six faces.
/// </summary>
/// <remarks>
/// Face names are from the tile's own perspective in Godot's axes: Front is −Z, Back +Z,
/// Left −X, Right +X, Down −Y, Up +Y.
/// </remarks>
[Tool]
[GlobalClass]
public partial class MeshLibRule : Resource
{
    [Export] public int Id { get; set; }
    [Export] public string ObjectName { get; set; } = string.Empty;
    [Export] public int Rotation { get; set; }

    [Export] public Array<MeshLibRuleItem> Front { get; set; } = new();   // Z-
    [Export] public Array<MeshLibRuleItem> Back { get; set; } = new();    // Z+
    [Export] public Array<MeshLibRuleItem> Left { get; set; } = new();    // X-
    [Export] public Array<MeshLibRuleItem> Right { get; set; } = new();   // X+
    [Export] public Array<MeshLibRuleItem> Down { get; set; } = new();    // Y-
    [Export] public Array<MeshLibRuleItem> Up { get; set; } = new();      // Y+

    public Array<MeshLibRuleItem> Face(WfcFace face) => face switch
    {
        WfcFace.Front => Front,
        WfcFace.Back => Back,
        WfcFace.Left => Left,
        WfcFace.Right => Right,
        WfcFace.Down => Down,
        _ => Up,
    };

    /// <summary>
    /// Records that <paramref name="item"/> may sit on the given face. Ignores duplicates.
    /// </summary>
    /// <remarks>
    /// A rotation-agnostic tile is deduplicated on id alone, so painting the same neighbour at
    /// four rotations records one rule rather than four. A rotation-sensitive one is
    /// deduplicated on (id, rotation).
    /// </remarks>
    public void AddItem(WfcFace face, int id, MeshLibItem item, int rotation)
    {
        var array = Face(face);
        foreach (var existing in array)
        {
            if (existing is null || existing.Id != id) continue;
            if (item.IgnoreRotation || existing.Rotation == rotation) return;   // already recorded
        }

        array.Add(new MeshLibRuleItem
        {
            Id = id,
            Rotation = rotation,
            ObjectName = item.ObjectName,
            Weight = item.Weight,
        });
    }
}

/// <summary>The six faces a rule can constrain.</summary>
public enum WfcFace { Front, Back, Left, Right, Down, Up }

/// <summary>Every adjacency rule painted for a tile set.</summary>
[Tool]
[GlobalClass]
public partial class MeshLibRuleSet : Resource
{
    [Export] public Array<MeshLibRule> Items { get; set; } = new();

    /// <summary>
    /// Finds the rule for a tile-and-rotation, creating it if absent.
    /// </summary>
    public MeshLibRule AddGetItem(int id, MeshLibItem item, int rotation)
    {
        var found = Find(id, item.IgnoreRotation, rotation);
        if (found is not null) return found;

        var rule = new MeshLibRule
        {
            Id = id,
            ObjectName = item.ObjectName,
            Rotation = item.IgnoreRotation ? 0 : rotation,
        };
        Items.Add(rule);
        return rule;
    }

    /// <summary>
    /// The rule for a tile-and-rotation, or a sentinel with <c>Id == -1</c> when there is
    /// none — an empty rule constrains nothing, which is how an unpainted tile behaves.
    /// </summary>
    public MeshLibRule GetItem(int id, bool ignoreRotation, int rotation) =>
        Find(id, ignoreRotation, rotation) ?? new MeshLibRule { Id = -1 };

    private MeshLibRule? Find(int id, bool ignoreRotation, int rotation)
    {
        MeshLibRule? match = null;
        foreach (var rule in Items)
        {
            if (rule is null || rule.Id != id) continue;
            if (ignoreRotation) { match = rule; continue; }
            if (rule.Rotation == rotation) match = rule;
        }
        return match;
    }

    /// <summary>
    /// A random rule, optionally restricted to a set of tile ids. Used to seed an empty map.
    /// </summary>
    public MeshLibRule? PickRandom(System.Collections.Generic.IReadOnlyList<int>? allowedIds,
                                   RandomNumberGenerator rng)
    {
        var pool = new System.Collections.Generic.List<MeshLibRule>();
        foreach (var rule in Items)
        {
            if (rule is null) continue;
            if (allowedIds is { Count: > 0 } && !ContainsId(allowedIds, rule.Id)) continue;
            pool.Add(rule);
        }
        return pool.Count == 0 ? null : pool[rng.RandiRange(0, pool.Count - 1)];
    }

    private static bool ContainsId(System.Collections.Generic.IReadOnlyList<int> ids, int id)
    {
        for (var i = 0; i < ids.Count; i++)
            if (ids[i] == id) return true;
        return false;
    }
}

/// <summary>
/// The tile catalogue, and the source of the generated <see cref="MeshLibrary"/>.
/// </summary>
[Tool]
[GlobalClass]
public partial class MeshLibDefiner : Resource
{
    [Export] public Array<MeshLibItem> Items { get; set; } = new();

    [Export(PropertyHint.Range, "32,1024,16")]
    public int PreviewResolution { get; set; } = 32;

    /// <summary>
    /// Builds a <see cref="MeshLibrary"/> from the items, with editor previews when running
    /// inside the editor.
    /// </summary>
    /// <remarks>
    /// Preview generation goes through <c>EditorInterface</c>, which does not exist at
    /// runtime. Guarded on <see cref="Engine.IsEditorHint"/> so this method is safe to call
    /// from a shipped game — you just get a library with no thumbnails, which nothing at
    /// runtime looks at anyway.
    /// </remarks>
    public MeshLibrary BuildMeshLibrary()
    {
        var library = new MeshLibrary();

        for (var i = 0; i < Items.Count; i++)
        {
            var item = Items[i];
            if (item is null) continue;

            library.CreateItem(i);
            library.SetItemMesh(i, item.Mesh);
            library.SetItemMeshTransform(i, item.Transform);
            library.SetItemName(i, item.ObjectName);

            if (Engine.IsEditorHint() && item.Mesh is not null)
            {
                var previews = EditorInterface.Singleton.MakeMeshPreviews(
                    new Array<Mesh> { item.Mesh }, PreviewResolution);
                if (previews.Count > 0) library.SetItemPreview(i, previews[0]);
            }

            if (item.AutoGenerateCollision && item.Mesh is not null)
                library.SetItemShapes(i, new Array { item.Mesh.CreateTrimeshShape() });
            else if (item.Collision is not null)
                library.SetItemShapes(i, new Array { item.Collision });
        }

        return library;
    }

    public bool GetItemIgnoreRotation(int id) =>
        Valid(id) ? Items[id].IgnoreRotation : true;

    public float GetItemWeight(int id) =>
        Valid(id) ? Items[id].Weight : 1f;

    public string GetItemName(int id) =>
        Valid(id) ? Items[id].ObjectName : string.Empty;

    /// <summary>Ids of tiles that may seed an empty map.</summary>
    public System.Collections.Generic.List<int> StarterTiles()
    {
        var ids = new System.Collections.Generic.List<int>();
        for (var i = 0; i < Items.Count; i++)
            if (Items[i] is { StarterTile: true }) ids.Add(i);
        return ids;
    }

    private bool Valid(int id)
    {
        if (id >= 0 && id < Items.Count && Items[id] is not null) return true;
        Log.Warn($"tile id {id} is not in the definer; falling back to defaults");
        return false;
    }
}
