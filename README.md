# WfcKit (Godot C# addon)

Wave-function-collapse level generation for Godot 4 / C#, as an **editor
workflow**: define meshes → generate a `MeshLibrary` with previews → paint a
small example map by hand → learn adjacency rules from it → collapse a large one.

Dependency-free — only `using Godot` and `System`.

## Files

| File | Role |
|------|------|
| `MeshLibResources.cs` | `MeshLibItem`, `MeshLibRuleItem`, `MeshLibRule`, `MeshLibRuleSet`, `MeshLibDefiner`, `WfcFace`. |
| `WfcSolver.cs` | `IWfcGrid`, `WfcSettings`, `WfcSolver` — the algorithm, engine-independent. |
| `WfcMapGenerator.cs` | `[Tool] GridMap` node — the inspector workflow. |
| `Log.cs` | Minimal `GD.PushWarning` shim, tagged `[WfcKit]`. |
| `KitLive.cs` | Prints the `[WfcKit] live` marker once per process. |

## Install

```bash
git submodule add git@repo.billbert.co:artifactory/WfcKit.git addons/WfcKit
```

Submodule only: do not copy or edit the kit's files. If you already committed the
folder inline, `git rm -r --cached addons/WfcKit` first; `git submodule add`
refuses a path that is already in the index.

## Wiring

No autoload. Add a `WfcMapGenerator` node (it is a `GridMap`) to your scene,
assign its `MeshLibData` and `RuleSet` resources in the Inspector (see The
workflow), then generate from code:

```csharp
using Godot;
using WfcKit;

public partial class LevelBuilder : Node3D
{
    public override void _Ready()
    {
        var generator = GetNode<WfcMapGenerator>("Level");
        generator.GenerationLock = false;
        generator.MapEnd = new Vector3I(16, 2, 16);
        generator.Seed = 42;   // same seed, same level
        bool solved = generator.GenerateImmediately();   // prints "[WfcKit] live" once
        GD.Print(solved ? "level ready" : "no solution, try another seed");
    }
}
```

Running the game prints `[WfcKit] live` once, when the first generation starts
or the first `WfcSolver` is created.

## The workflow

The algorithm is a weekend project. The workflow around it is not, and that is
what this module is for.

1. Add a `WfcMapGenerator` to your scene. It is a `GridMap`, so it paints like one.
2. Fill `MeshLibData.Items` with your tiles — mesh, weight, whether rotation
   matters, whether it may seed an empty map.
3. Untick **GenerationLock**, click **GenerateMeshLibrary**. You now have a
   `MeshLibrary` with editor previews, so the tile palette is usable.
4. **Paint a small example by hand** — a few dozen cells that look how you want
   the output to look.
5. Click **GenerateRules**. Every painted cell teaches the rule set what may sit
   on each of its six faces. Nobody writes a six-face adjacency table by hand
   twice.
6. Set `MapStart` / `MapEnd`, click **GenerateMap**, and watch it collapse.

## API

At runtime, skip the inspector entirely:

```csharp
var generator = GetNode<WfcMapGenerator>("Level");
generator.GenerationLock = false;
generator.MapEnd = new Vector3I(64, 4, 64);
generator.Seed = runSeed;                 // same seed, same level
generator.GenerateImmediately();
```

Or drive the solver against your own storage — it does not need a `GridMap`:

```csharp
var solver = new WfcSolver(myGrid, definer, rules, settings, rng);
solver.Run();
```

`IWfcGrid` is three methods: read a cell, read its orientation, write a cell.

## Design notes

**Two locks, not one.** `GenerationLock` stops you running anything by accident;
`CleanLock` guards the one irreversible action — wiping a map you hand-edited —
and **re-arms itself after every clear**, so a second wipe is never one click
away. Both are on by default.

**Rules are learned, not authored.** The whole point of step 5.

**Collapse is stepped, not looped.** One cell per `_Process` with a configurable
delay, so the editor stays responsive on a large map and you can watch it work —
which is also how you see *where* a bad rule set goes wrong. `GenerateImmediately`
skips that for runtime use.

**Entropy sorting picks at random among ties.** Sorting by entropy alone collapses
a symmetric map in a visibly regular order; breaking ties randomly does not.

**Vertical expansion is deferred.** Cells above and below go to separate queues
that are only drained once the current layer is exhausted, so a floor finishes
before walls start. Interleaving them produces far more conflicts.

**Conflict repair clears a 3×3 column and re-queues it**, so a dead end becomes a
retry rather than a hole. `ConflictCount` and `LastConflict` tell you when it is
happening, which usually means a missing rule.

**Rotation-agnostic tiles are deduplicated on id alone.** Painting the same
symmetric neighbour at four rotations records one rule, not four. Get
`IgnoreRotation` wrong on an asymmetric tile and the output will look subtly
scrambled — it is the first thing to check.

## Porting caveats

Hand-ported from GDScript: `akashic/Subsytems/WFC/` — `WFCMapGenerator.gd` (576
lines, `@tool extends GridMap`) plus five `Resource` types. The catalog rated its
coupling as *"none — the cleanest thing in the entire back-catalog"*, and that
held: nothing had to be cut. The work was the translation.

- **The solver was split out from the node.** In the source everything lived on
  the `GridMap` subclass, so no part of the algorithm could run without an editor.
  `IWfcGrid` is the seam; the demo implements it over a dictionary and exercises
  the whole thing headless in 45 assertions.
- **`@export var x := false : set = run_x` → an exported bool with a setter that
  runs and returns false.** That is the Godot C# idiom for an inspector button,
  and it is why those properties always read false.
- **`EditorInterface.make_mesh_previews` is guarded on `Engine.IsEditorHint()`.**
  It does not exist at runtime; in GDScript that was an editor-only script so the
  question never arose. A shipped game calling `BuildMeshLibrary` now gets a
  library without thumbnails rather than a crash.
- **Untyped `Array` → `Array<T>`.** The source's `@export var items := []` with a
  hand-written integrity-checking setter (`force_list_fix`, `force_integrity_check`)
  existed to catch nulls and wrong types that a typed array makes impossible.
  Both flags are gone; the type system does that job.
- **⚠ A real bug was fixed: weights below 1.0 were silently impossible.** The
  source picked a tile by building a pool that repeated each candidate
  `int(weight)` times. A weight of 1.5 counted as 1, and **anything below 1.0
  counted as zero** — so authoring a rare tile at weight 0.2 removed it from the
  map entirely, with no error. This port picks proportionally over the real
  weights. The demo asserts a 0.2-weight tile is rare but reachable.
- **`Run()` begins itself if you have not called `Begin()`.** The demo fell into
  the trap first: a solver that silently does nothing when you forget to start it
  is worse than one that starts.
- **`MeshLibRule.add_item`'s double-add was cleaned up.** The source called
  `add_rule` for a rotation-agnostic tile and then fell through to a second loop
  that would have added it again — saved only by the second loop happening to find
  what the first had just inserted. Correct by accident; now correct on purpose.
- **`Vector3` → `Vector3I` for cell coordinates.** The source used float vectors
  for grid cells throughout, with `int()` casts at the loop boundaries.
- **`error_out`, `running`, `time`, `remaining_cells` were exported for debugging;
  they are now plain properties.** Exporting mutable runtime state means the
  editor serialises it into the scene file.

**Not ported:** nothing. Every behaviour of the original is here.

## Provenance

From `akashic/Subsytems/WFC/`, the first of two GDScript hand-ports in
`CATALOG.md`. It was promoted because no C# project in the back-catalog generates
levels spatially — `SolvabilityKit` rejects-and-rerolls, `ProcGenItemKit` rolls
stat blocks, and neither places anything in a world.
