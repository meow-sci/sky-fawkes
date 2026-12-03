# KSA aero mesh: a source-based deep dive for falling-star

- **Build analysed:** `2026.11.25.5949` (`repos/ksa-game-assemblies/current/version.json`).
- **Paths:** source paths are relative to `repos/ksa-game-assemblies/current/decomp/` unless they start with `Content/`. Line numbers refer to that snapshot.
- **Assembly:** the `KSA.Aero` namespace is compiled into `KSA.dll`. Most of its types also expose BepuUtilities types (`Vector3Wide`, `Buffer<T>`, `BufferPool`), so add a compile-only reference to `BepuUtilities.dll` alongside `KSA.dll` and `Brutal.Numerics.dll`.
- **Tags:** **[V]** = verified by reading the cited source. **[I]** = inference or estimate, not verified at runtime.
- **The older skill reference is out of date.** `.claude/skills/ksa/references/atmosphere-aero-thermal.md` (build 5801) mentions `PartTree.AeroMesh`, `KSA.Aero/AeroMeshBuilder.cs`, and says the force path uses only bounding-box CdA. None of that holds in 5949:
  - There is no `AeroMeshBuilder` and no `PartTree.AeroMesh` property. The API is `PartTree.Aerodynamics` → `Aerodynamics.Mesh`, built by `AerodynamicsBuilder`.
  - `PhysicsStates.ComputeDerivatives` now does use the aero mesh (§4.1).

---

## 0. Summary

1. **[V] The mesh is built from collision primitives, not render meshes.** `AeroMeshSource.Gather(PartTree)` collects every non-sub-part's `ColliderModule` shapes (Box, Sphere, Capsule, Cylinder, ConvexHull) in the vehicle assembly frame (`VehicleAsmb`). `AeroAssembly.Build` then panels them:
   - Bodies that do not touch are panelled as lone bodies.
   - Touching bodies are merged into one contoured "junction" surface.
   - Thin plates (fins) become two-sided "sheets".
   - Very thin rods are dropped ("erased").
2. **[V] What a finished `AeroMesh` holds:**
   - `AeroVertices Vertices`: SIMD-bundled `float` positions in metres, VehicleAsmb frame.
   - Two quad-or-triangle index arrays: `PanelCorners[] SolidPanels` and `PanelCorners[] SheetPanels`.
   - A precomputed `AeroSurface`: per-panel normal, area, centroid and edge normals, in unmanaged `BufferPool` memory.
   - **It has no vertex normals, no UVs and no per-panel part ownership.**
   - Total panels are capped at `MaxPanelCount = 1500`, so there are at most about 3,000 triangles.
3. **[V] Access path:** `vehicle.Parts` (`PartTree`) → `.Aerodynamics` (`Aerodynamics?`, read with `Volatile.Read`) → `.Mesh` (`AeroMesh`, null after `Clear()`). All of these are public.
   - Builds run on `JobSystems.VehicleWorkerPool`.
   - **In flight, the published object is set to `null` for the whole rebuild.**
   - The `Aerodynamics` object is recycled across builds, but each build creates a new `AeroMesh`. So **`ReferenceEquals(aero.Mesh, cached)` is the change signal.** There is no version counter and no event.
4. **[V] Memory-lifetime hazard.** All per-panel geometry (`AeroSurface`) and flow results (`AeroSurfaceFlow`) live in a Bepu `BufferPool` (native memory) owned by the `Aerodynamics` object. When that object is retired, `Clear()` calls `BufferPool.Clear()`, which runs `NativeMemory.AlignedFree`.
   - Holding on to an old `AeroSurface` is a use-after-free.
   - The managed arrays (`Vertices.Bundles`, `SolidPanels`, `SheetPanels`) are safe to keep.
5. **[V] Frame:** vertices are in VehicleAsmb, in metres. The render transform is `Vehicle.GetMatrixAsmb2Ego(camera)`: rotation `Body2Cce`, then a translation that subtracts the centre of mass and adds the camera-relative vehicle position. It is exactly the matrix the game passes to `PartTree.UpdateRenderData` for part models.
6. **[V] Physics computes per-panel data now** (local-inclination pressure law, Mach ≥ 1.3 clamp; shielding; running length; skin friction) in `PhysicsStates.ComputeAerodynamicLoads`. The per-panel results sit in the physics thread's `AeroSurfaceFlow` and are not safe to read from render code.
   - **A mod can build its own** `AeroSurface`/`AeroSurfaceFlow`/`LocalInclinationLaw` from the managed mesh arrays. Every type needed is public.
7. **[V] No re-entry heating exists in this build.** There is no hull temperature, ablation or plasma.
   - `FxTemperature` is only an emissivity/frost effect for parts with dynamic models (engine nozzles), driven by exhaust heat.
   - The heat shields (`CoreThermalA_*`) are cosmetic plus mass.

---

## 1. What the aero mesh is

### 1.1 Build pipeline

1. **[V] Gather.** `AeroMeshSource.Gather(PartTree tree)` (`KSA.Aero/AeroMeshSource.cs:30-55`):
   - Iterates `tree.Parts`, skips sub-parts, and records `part.Template.Id` into `PartNames`.
   - For each `ColliderModule` in `part.SubtreeModules`, it decomposes `colliderModule.Parent.ComputeMatrixAsmb2VehicleAsmb()` into a rotation and a position (`DecomposeRigid`, `:70-78`; the translation comes from `M41..M43`).
   - Adds `Collider2PartAsmb`/`PositionPartAsmb`.
   - Calls `AeroShapeSetBuilder.TryAdd(template, (float)scale, orientation, position, partIndex)`.
2. **[V] Shapes.** `AeroShapeSetBuilder.TryAdd` (`KSA.Aero/AeroShapeSetBuilder.cs:23-63`) maps `Box`/`Sphere`/`Capsule`/`Cylinder`/`ConvexHull` collider templates to `AeroShape(AeroShapeKind, Quaternion Orientation, Vector3 Position, Vector3 Parameters, int HullIndex)` (`AeroShape.cs:6-28`). Other templates return `false`.
   - Part collider XML only allows those five kinds (`KSA/ColliderModule.cs:15-19`), so every part collider is covered.
   - `MeshColliderTemplate` (statics) is not.
   - Hull colliders are scaled copies cached in `AeroHulls` (`AeroHulls.cs:19-40`).
3. **[V] Source object.**
   - `AeroMeshSource(AeroShapeSet Shapes, string[] PartNames, ulong Hash, …)`:
     - `public readonly (Vector3 Min, Vector3 Max) Bounds` (`AeroMeshSource.cs:13-23`).
     - `Hash` is an XxHash3 over every shape's orientation, position, parameters, kind, hull index and source part index, plus the hull points (`:80-111`).
   - `AeroShapeSet` (`AeroShapeSet.cs:6-17`): `AeroShape[] Shapes`, `int[] SourcePartIndices`, `ConvexHull[] Hulls`.
4. **[V] Assemble.** `AeroAssembly.Build(AeroShapeSet all, in AeroBodySettings settings, float? startWidth, BufferPool meshPool, out AeroBuildTimings timings, DynamicWorkerPool? pool = null, CancellationToken cancellation = default)` (`AeroAssembly.cs:19-36`) loops over `TryBuildAtWidth` (`:38-99`):
   1. **Erase/classify** (`AeroErasure.Apply`, `AeroErasure.cs:16-50`).
      - A shape whose minimum extent is below `0.25 * panelWidth` (`:18`) counts as thin.
      - If it is thin but its middle extent is at least that threshold, it becomes a **plate** (sheet).
      - If it is thin in two dimensions it is **erased** (`:41-46`).
      - Shapes contained in others are dropped (`DropContained`).
   2. **Per-shape bodies:** `AeroBody.Build` (`AeroBody.cs:44-79`).
      - Boxes are built directly.
      - Hulls go through `RivaraRefiner` longest-edge bisection, then `PairIntoQuads` (`AeroBody.cs` hull path ~`:353-412`; `RivaraRefiner.cs:7,55-107`).
      - Spheres, capsules and cylinders become surfaces of revolution with `ComputeSectorCount` sectors (`AeroBody.cs:81-88`, `BuildRevolution` `:142+`).
      - Each body is placed into VehicleAsmb (`PanelMesh.PlaceInto`, `PanelMesh.cs:63-73`) and checked to face outward: positive signed volume, otherwise it throws (`PanelMesh.cs:75-83`).
   3. **Pairing:** touching pairs are found (`AeroPairFinder`), plates are placed (`AeroSheets.Place`, `AeroAssembly.cs:62`), and clusters are built with union-find (`AeroClusters.Build`, `AeroClusters.cs:15+`).
   4. **Junctions:** each cluster is sampled on a lattice (`AeroJunctionSampler.Sample/Close`, lattice from `AeroLatticePlanner.Plan`), then contoured into a single surface (`AeroJunctionContour.Build`) with sheets contoured alongside (`AeroSheets.Contour`) (`AeroAssembly.cs:73-95`).
   5. **Combine** (`AeroAssembly.cs:144-195`): appends lone-body vertices and panels first, then junction patches, then sheets. `StraightenQuadFolds` (`:197-226`) splits quads whose fold exceeds 30° into two triangles.
   6. **Panel budget:** if the panel count exceeds `MaxPanelCount`, the build retries with the panel width multiplied by `max(1.02, 1.02*sqrt(count/max))` (`:33`).
5. **[V] Empty source.** If there are zero shapes, an `AeroMesh` with zero vertices and zero panels is returned (`AeroAssembly.cs:45-48`).

### 1.2 `AeroMesh` members (`KSA.Aero/AeroMesh.cs:5-28`, all public)

```csharp
public sealed class AeroMesh(AeroVertices vertices, PanelCorners[] solidPanels, PanelCorners[] sheetPanels,
    AeroVertexMask isVertexOnBridge, int structuralPanels, float panelWidth, int loneBodyCount,
    int clusterCount, AeroShapeSet erased, BufferPool pool)
{
    public readonly AeroVertices Vertices;          // positions (VehicleAsmb, metres, float)
    public readonly PanelCorners[] SolidPanels;     // closed shells, outward-facing
    public readonly PanelCorners[] SheetPanels;     // two-sided open surfaces (fins/plates)
    public readonly AeroSurface Surface = AeroSurface.Compute(in vertices, solidPanels, sheetPanels, pool); // pool-backed!
    public readonly AeroVertexMask IsVertexOnBridge;
    public readonly int StructuralPanels;           // SolidPanels[0..StructuralPanels) = lone bodies
    public readonly float PanelWidth;               // metres
    public readonly int LoneBodyCount;
    public readonly int ClusterCount;
    public readonly AeroShapeSet Erased;            // shapes dropped as too thin
    public int ContouredPanels => SolidPanels.Length - StructuralPanels;
}
```

**[V] Supporting types:**

- `public readonly struct AeroVertices(Vector3Wide[] bundles, int count)` (`AeroVertices.cs:7-40`):
  - `public readonly Vector3Wide[] Bundles`
  - `public readonly int Count`
  - indexer `Vector3 this[int]`
  - Each `Vector3Wide` holds `Vector<float>.Count` positions in SoA form (X, Y and Z as `Vector<float>`).
  - **The lane width depends on the machine:** 4 on ARM64/NEON, 8 on AVX2 x64 [I: standard .NET behaviour]. Always use `Vector<float>.Count`, never a constant.
- `public readonly struct PanelCorners(int a, int b, int c, int d)` (`PanelCorners.cs:5-36`):
  - `A`, `B`, `C`, `D`
  - `IsTriangle => C == D`; the triangle constructor sets `D = C`.
  - indexer `[0..3]`
- `public readonly struct AeroVertexMask(Vector<int>[] bundles, int count)` (`AeroVertexMask.cs:7-47`): a per-vertex bool mask. In `AeroMesh` it only flags "bridge" vertices.
  - Per-body crease flags (`AeroBody.VertexIsCrease`) are **not** carried into `AeroMesh`.
- `public sealed class AeroShapeSet` (`AeroShapeSet.cs`), shown above.

### 1.3 Per-panel geometry: `AeroSurface` / `AeroPanelGeometry`

**[V]** `public sealed class AeroSurface(AeroPanelGeometry solids, AeroPanelGeometry sheets, Buffer<int> oppositeEdges)` (`AeroSurface.cs:9-38`):

- `public readonly AeroPanelGeometry Solids`, `Sheets`.
- `public readonly Buffer<int> OppositeEdges`: four slots per face; the neighbour across each edge as `4*face+edge`, or -1.
- `public int FaceCount => Solids.Count + 2 * Sheets.Count`.
- `public static AeroSurface Compute(in AeroVertices, ReadOnlySpan<PanelCorners> solidPanels, ReadOnlySpan<PanelCorners> sheetPanels, BufferPool pool)`.
- **Face indexing** (`LocateFace`, `:40-54`): faces `[0, S)` are solids, `[S, S+H)` are sheet fronts, `[S+H, S+2H)` are sheet backs. Here S = solid count and H = sheet count.

**[V]** `public readonly struct AeroPanelGeometry(...)` (`AeroPanelGeometry.cs:8-73`), one bundle per `Vector<float>.Count` panels:

| field | type | meaning |
|---|---|---|
| `Corners` | `Buffer<Vector3Wide>` (4 per bundle) | panel corners; triangles repeat C |
| `Normals` | `Buffer<Vector3Wide>` | unit normal = normalize(0.5·(C−A)×(D−B)) |
| `Areas` | `Buffer<Vector<float>>` | \|vector area\| in m² |
| `Centroids` | `Buffer<Vector3Wide>` | area-weighted centroid |
| `EdgeNormals` | `Buffer<Vector3Wide>` (4 per bundle) | in-plane outward edge normals |
| `Count` | `int` | panel count |

**[V] Every one of these `Buffer<T>`s comes from the `BufferPool` passed in.** For the game's mesh that is the private `Aerodynamics._pool` (`Aerodynamics.cs:11,36`).

You can rebuild the same data from managed arrays without touching pool memory:

- `ClosedSurfaceChecks.PanelVectorArea(in AeroVertices, in PanelCorners)` = `0.5f * Cross(c - a, d - b)` (`ClosedSurfaceChecks.cs:241-249`). Its direction is the panel normal and its length is the area.
- Or call `AeroSurface.Compute(...)` yourself with your own pool. It is public static.

### 1.4 Topology and closure

- **[V] Solids form outward-facing closed shells**, one per lone body or cluster.
  - Each body is checked with `ComputeSignedVolume ≥ 0` (`PanelMesh.cs:75-83`). Signed volume is `Σ a·(b×c)/6` (`ClosedSurfaceChecks.cs:189-212`), so outward faces are counter-clockwise when seen from outside in right-handed maths.
  - Closure is **intended but not guaranteed.** The debug readout reports `ClosedSurfaceChecks.IsClosed(SolidPanels, out pinchedEdgeCount)` as "closed" or "OPEN" plus a pinched-edge count (`AeroMeshDebugDraw.cs:254,284-287`; `ClosedSurfaceChecks.cs:119-160`).
- **[V] Shells do not share vertices with each other.** `Append` copies each body's or patch's vertex block (`AeroAssembly.cs:240-259`).
- **[V] Sheets can reuse vertices from their cluster's junction patch.** Sheet indices are offset relative to the patch's first vertex (`precedingVertices = patches[j].Vertices.Count`, `AeroAssembly.cs:181,243`), so fin roots share vertices with the hull.
  - [I] If you average vertex normals, leave sheet panels out of the solid accumulation, otherwise fin-root normals bend.
- **[V] Sheets have two sides.** In `AeroSurface` and `AeroSurfaceFlow` each sheet panel is two faces (front and back).
- **[V] Erased shapes** (very thin rods etc.) have no panels at all (`AeroMesh.Erased`).

### 1.5 Ownership

**[V] Panels have no per-part or per-body ownership.**

- `AeroBody` has `SourcePartIndex`/`ShapeIndex` (`AeroBody.cs:17-19`), and `AeroShapeSet.SourcePartIndices` maps shapes to the `PartNames` index.
- `Combine` drops body ranges, and junction patches merge several shapes, so `AeroMesh` keeps nothing per panel (`AeroAssembly.cs:144-195`).
- [I] For per-part effects, approximate by testing panel centroids against `Part.BoundingBoxVehicleAsmb` (`(double3 Min, double3 Max)`, public, `KSA/Part.cs:895`).

### 1.6 Resolution: how panel size is chosen

**[V] Defaults** in `AeroPanelSizing` (`AeroPanelSizing.cs:8-24`):

| setting | default |
|---|---|
| `PanelsAcrossSection` | 8 |
| `MaxPanelCount` | 1500 |
| `MinEdgeLength` | 0.1 |
| `MaxPanelLength` | 2 (× panelWidth) |
| `MaxGradedPanelLength` | 8 (× panelWidth) |
| `PanelLengthGrowth` | 1.5 |
| `MaxDeviation` | 0.1 (× panelWidth) |
| `MaxNormalDeviation` | π/18 (10°) |
| `CreaseLockAngle` | π/6 |

`AeroBodySettings` (`AeroBodySettings.cs:5-12`) adds `MinSectors = 8` and `SeparationAngle = π/3`.

**[V] Starting width** (`AeroAssembly.ComputeWidth`, `:101-142`):

- For each shape, take `sqrt(|localExtents|² − maxExtent²)`, which is the cross-section diagonal of its full extents (`AeroShapes.ComputeLocalExtents`, `AeroShapes.cs:210-228`).
- Pick the value of the shape at the **volume-weighted median**.
- Divide by `PanelsAcrossSection` (8).

**[V] Reuse.** `AerodynamicsBuilder.FindReusableWidth` (`AerodynamicsBuilder.cs:125-164`) reuses the previous `PanelWidth` when the source bounds moved by less than one panel width, which keeps resolution stable across small edits.

**[V] Chord rules:**

- Curved surfaces: `ComputeMaxChord`/`ComputeMaxArcAngle` (`AeroPanelSizing.cs:30-70`).
- Lattice planes: graded towards features (`AeroLatticePlanner.Plan/PlanAxis`, `AeroLatticePlanner.cs:14-190`). The main axis is the axis with the largest volume-weighted alignment; plates and box corners and hull stations are kept off lattice planes.

**[I] Worked example: one cylinder, 2.5 m diameter by 10 m.**

- Panel width = √(2.5²+2.5²)/8 ≈ 0.44 m.
- 18 sectors.
- About 16 profile segments.
- Result: about 290 panels.

Multi-part rockets whose parts touch become one cluster and are contoured, so most of their panels count as "contoured". Expect a few hundred to 1,500 panels, i.e. ≤ 3,000 triangles. Vertices are roughly equal to panels (closed meshes made mostly of quads).

### 1.7 Triangulation helper

**[V]** `public static int[] AeroMeshTriangulation.AllocateTriangles(in AeroVertices vertices, ReadOnlySpan<PanelCorners> panels)` (`AeroMeshTriangulation.cs:13-54`):

- A triangle panel gives `(A,B,C)`.
- A quad is split along its shorter diagonal, giving `(A,B,C),(A,C,D)` or `(B,C,D),(B,D,A)`.
- Winding is preserved.
- The game uses this itself (`PanelMesh.cs:77`).

---

## 2. Getting the mesh from a vehicle

### 2.1 Access path

**[V] Public members:**

- `Vehicle.Parts`: `public PartTree Parts { get; set; }` (`KSA/Vehicle.cs:786`).
- `PartTree.Aerodynamics`: `public Aerodynamics? Aerodynamics => Volatile.Read(in _aerodynamics);` (`KSA/PartTree.cs:231`).
- `PartTree.IsRebuildingAerodynamics` and `HasAerodynamicsBuildFailed` (`:233-235`).
- `PartTree.IsDisposed` (`:239`).
- `Aerodynamics` (`KSA.Aero/Aerodynamics.cs:9-49`):
  - `public AeroMesh Mesh { get; private set; }`. **Declared non-nullable, but it is null after `Clear()`** (`:42-48`) and during a build into a recycled shell.
  - `public AeroMeshSource Source { get; private set; }`, `public (Vector3 Min, Vector3 Max) WidthBounds`, `public double BuildMillis`.
  - `public AeroSurfaceFlow? GetSurfaceFlow()`: lazily creates the flow from `_pool`, and returns null when `FaceCount == 0` (`:23-30`).
  - `internal void Build(...)`, `internal void Clear()`.
  - `private BufferPool _pool`, `private AeroSurfaceFlow? _surfaceFlow`.

**[V] Other public helpers:**

- `PartTree.AwaitAerodynamics()` (`:763-771`): **blocks** until an in-flight build finishes, then publishes it.
- `PartTree.RefreshAndAwaitAerodynamics()` (`:773-777`).
- `PartTree.ExchangeAerodynamics(Aerodynamics)` (`:779-782`).
- `AerodynamicsBuilder` (`AerodynamicsBuilder.cs`) is public apart from `Finish()`/`Fail()` (internal).

### 2.2 When it is (re)built: dirtying

**[V] The trigger is the `DerivedData.AeroMesh` flag (0x200)** (`KSA/DerivedData.cs:18`). It gets set in these places:

- **`PartTree.RecomputeAllDerivedData()` → `MarkDerivedDirty(All)`** (`PartTree.cs:642-664`). This is called when:
  - a tree is created or deserialised (`:374,434,555,597`);
  - a subtree is split into a new tree, e.g. decoupling or debris (`:1933-1944`), plus other structural paths (`:1963,1987,2003`);
  - a staging or sequence edit happens (`InputEvents.cs:165-362`);
  - many editor operations run.
- **`Part.ResetCachedPosMatrixValues()`** marks `AeroMesh` dirty for **non-sub-parts only** (`KSA/Part.cs:1311-1316`). It runs from the setters of `PositionParentAsmb`, `Asmb2ParentAsmb` and `Scale` (`:826-846, 882-891`) and from `PartTree.ResetCachedPosMatrixValues` (`PartTree.cs:569-583`).
- **`Part.RefreshScaleAndReposition()`** marks it dirty for sub-parts (`Part.cs:1858-1864`).
- **[V] Keyframe animations do *not* mark the aero mesh dirty.**
  - `KeyframeAnimationModule.ApplyAnimationTransforms` sets the sub-parts' `PositionParentAsmb`/`Asmb2ParentAsmb`, and those setters skip the dirty mark for sub-parts.
  - It then only sets `ColliderModule.NeedsColliderUpdate = true` (`KSA/KeyframeAnimationModule.cs:322-368`).
  - **Result: deployables, folding fins and similar parts keep a stale aero mesh** until another dirtying event happens.

**[V] Flush.** Once per frame, on the main thread, `PartTree.FlushDirtyDerived()` (`Program.cs:2590`; `PartTree.cs:666-686`) runs `EnsureDerived(All)` on enrolled trees. That calls `RefreshAerodynamics()` (`:736-739, 753-761`):

```csharp
AeroMeshSource source = AeroMeshSource.Gather(this);
if (!_aerodynamicsBuilder.IsUpToDate(source, Aerodynamics)) {          // hash compare
    Aerodynamics aerodynamics = Interlocked.Exchange(ref _aerodynamics, null);   // UNPUBLISH
    _aerodynamicsBuilder.Start(source, aerodynamics, aerodynamics, JobSystems.VehicleWorkerPool);
}
```

**[V] If the hash is unchanged, nothing is rebuilt** (`IsUpToDate`, `AerodynamicsBuilder.cs:37-49`).

### 2.3 Build job and publication

**[V] Starting a build.** `AerodynamicsBuilder.Start` (`AerodynamicsBuilder.cs:51-80`):

1. Cancels any previous build and awaits its batch.
2. **Recycles the previous published `Aerodynamics` as the build target ("shell")**. If a build object is already held, it calls `shell.Clear()` directly instead.
3. Posts an `AeroMeshBuildJob` to a `PersistentBatch` on `VehicleWorkerPool`.
4. `AeroMeshBuildJob.Execute` (`AeroMeshBuildJob.cs:12-34`) calls `Aerodynamics.Build`, which calls **`Clear()` first** (`Aerodynamics.cs:32-40`): `Mesh = null; _surfaceFlow = null; _pool.Clear()`. Then `AeroAssembly.Build` runs and `Finish()` is called. On an exception it calls `Fail()`.

**[V] Publication.** The finished product is published by whichever of these calls `TryTakeFinished` first (an interlocked compare-exchange, `AerodynamicsBuilder.cs:82-92`):

- **`PartTree.UpdateFromTaskResults`** (`PartTree.cs:1593-1600`) does `Volatile.Write(ref _aerodynamics, product)`. It is called from `Vehicle.UpdateFromTaskResultsUnsynchronized` (`Vehicle.cs:2801`).
  - That runs inside `PhysicsBubble.ApplyResultsToVehicles` (`PhysicsBubble.cs:1075-1103`).
  - That is executed by `VehicleUpdateTask.ApplyResultsToMainThread` as a **parallel batch on worker threads that the main thread waits for** (`VehicleUpdateTask.cs:234-245`), during `Universe.ApplyVehicleSolvers()` (`Program.cs:2537`).
- **`PartTree.AwaitAerodynamics()`** (`PartTree.cs:763-771`).
  - It is called by **the physics solver on a worker thread** from `PhysicsStates.ComputeDerivatives` whenever atmospheric aero is evaluated (`PhysicsStates.cs:1049`).
  - It blocks until the build completes and then publishes.
- **Editor:** `VehicleEditor.UpdateAerodynamics()` (`VehicleEditor.cs:2790-2819`) runs its own builder for the edited tree and *swaps* via `ExchangeAerodynamics`.
  - The old mesh stays published until the new one is ready.
  - The retired object goes to `KeepAerodynamicsSpare` → `retired.Clear()` (`:2862-2872`).
- **Dump/debug:** `RefreshAndAwaitAerodynamics` from the `dumpaero` path (`AeroMeshDebugDraw.cs:320-330`).

**[V] Disposal.** `PartTree.Dispose()` calls `_aerodynamicsBuilder.Dispose()` and then `Interlocked.Exchange(ref _aerodynamics, null)?.Clear()` (`PartTree.cs:2131-2135`).

### 2.4 Frame timeline (main thread `Program.PrepareFrame` and the frame)

**[V] Order of events within one frame:**

1. `JobSystems.VehicleSolver.Wait()` (`Program.cs:2528`). The previous frame's physics is finished.
2. `Universe.ApplyVehicleSolvers()` (`:2537`). A finished aero build may be **published** here, on workers inside a batch the main thread waits on.
3. `Editor?.UpdateAerodynamics()` (`:2589`).
4. `PartTree.FlushDirtyDerived()` (`:2590`). The aero mesh may be **unpublished**, and a rebuild starts on `VehicleWorkerPool`.
5. `Universe.ExecuteNextVehicleSolvers(...)` (`:2592`; `Universe.cs:2277-2290`). Physics is queued for the next step and runs asynchronously. **[I]** It overlaps with rendering until step 1 of the next frame. During that time the physics worker may call `AwaitAerodynamics()`, which publishes a mesh and mutates the shared `AeroSurfaceFlow`.
6. `UpdateRenderingResources(frameIndex)` (`:2840` → `:4769+`). For each visible viewport and each `Vehicle` in `Program.VehiclesInFrame` that is not a `KittenEva`, it calls `vehicle.UpdateRenderData(viewport, frameIndex)` (`:4807-4818`). This is all on the main thread.

**[V] What this means for render code:** retiring a published `Aerodynamics` (unpublish, then `Clear`) only ever starts on the main thread, in steps 3 and 4, from `PartTree.Dispose`, or from a debug dump.

- [I] So a mod that reads `tree.Aerodynamics?.Mesh` freshly **on the main thread after step 4** can use that mesh's `Surface` safely for the rest of the frame.
- It must never use a `Surface` it cached in an earlier frame without first re-checking identity.

### 2.5 Nullability: when there is no mesh

| situation | `tree.Aerodynamics` | `.Mesh` |
|---|---|---|
| tree created, before first flush | null | n/a |
| rebuild in progress (flight) | **null** (unpublished at `PartTree.cs:758`) | n/a |
| build failed (`HasAerodynamicsBuildFailed`) | null | n/a |
| editor rebuild in progress | old object stays published | old mesh |
| vehicle has no colliders | non-null | non-null, **0 vertices, 0 panels**; `GetSurfaceFlow()` → null |
| tree disposed | null (object cleared) | n/a |

[I] Expect at least one frame with `null` after every structural change in flight. Hide that gap by keeping your last GPU copy, but drop it if `tree.IsDisposed` is true, or if `vehicle.Parts`/`tree.Root` changed (docking or a root change moves the VehicleAsmb origin).

### 2.6 Change detection

- **[V] Use `Aerodynamics.Mesh` reference identity.** `AeroAssembly.Build` always returns a new `AeroMesh` (`AeroAssembly.cs:47,194`). The `Aerodynamics` wrapper itself is recycled (`AerodynamicsBuilder.cs:57-64`; `PartTree.cs:758-759`), **so its reference identity is not a change signal.**
- **[V] `Aerodynamics.Source.Hash` (ulong)** identifies the input shape set. There is no version counter and no event (`AerodynamicsBuilder`/`PartTree` expose none).
- [I] A per-frame poll costs one `Volatile.Read` and one reference compare per vehicle. Harmony postfixes on publish points are possible, but they fire on worker threads, so polling is preferable.

### 2.7 Threading and memory safety

**[V] Managed data is effectively immutable after construction.** This covers `Vertices.Bundles` (`Vector3Wide[]`), `SolidPanels`, `SheetPanels`, `PanelWidth`, the counts and `Erased`.

- The arrays are allocated fresh in `Combine` (`AeroAssembly.cs:166-194`).
- They are `readonly` fields with no later writers in `KSA.Aero`.
- They are safe to read from any thread, and safe to keep after retirement because the GC keeps them alive.

**[V] Pool-backed data has a lifetime problem.** This covers `AeroMesh.Surface.*` and everything in `AeroSurfaceFlow`/`FreestreamShielding`.

- The memory comes from `Aerodynamics._pool`.
- `BufferPool.Clear()` → `PowerPool.Clear()` → `NativeMemory.AlignedFree(...)` (`BepuUtilities.Memory/BufferPool.cs:116-123, 244-250`).
- After retirement, a cached `Buffer<T>` is a dangling native pointer.
- `BufferPool` has no locking (no lock or interlocked operations in `BufferPool.cs`), and `Aerodynamics.GetSurfaceFlow()` lazily allocates from that pool.

**Do not call `GetSurfaceFlow()` or read the game's `AeroSurfaceFlow` from render code:**

- It is created and `Update()`d by physics workers (`PhysicsStates.cs:1049,1181`).
- Calling it concurrently can corrupt the pool.
- Reads can tear: values are recomputed in place when the flow turns more than 1°.

**Reading `AeroMesh.Surface` (geometry) is safe only** within the main-thread window described in §2.4, and only for the currently published mesh.

### 2.8 Which vehicles have a mesh

- **[V] Every `PartTree` that gets dirtied is built.** Flushing is global and independent of the physics bubble (`PartTree.cs:666-686`). That includes:
  - debris from splits (`PartTree.cs:1933-1944`);
  - landed, on-rails and far-away vehicles.
- **[V] EVA kittens have a tree.** `KittenEva : Vehicle` has a root part with a capsule collider (`Content/Core/PartGameData.xml:826-830`, "KittenBackPackCollider"), so their mesh is a capsule. They are skipped in the per-viewport `vehicle.UpdateRenderData` loop (`Program.cs:4815`).
- **[V] When a finished build becomes visible depends on who publishes it** (§2.3). For vehicles whose bubble results are applied each frame, that is the next `ApplyVehicleSolvers`. [I] For any vehicle not stepped by a bubble, publication waits until something calls `TryTakeFinished`/`AwaitAerodynamics`.
- **[V] Physics only uses the mesh** when `environment.InPhysicsRadius && AtmosphericDensity > 0 && CdA > 0` (`PhysicsStates.cs:1029-1058`). On-rails analytic motion does not call `ComputeDerivatives`, so the physics `AeroSurfaceFlow` of such craft goes stale.

---

## 3. Coordinate frame and the render transform

### 3.1 Mesh frame

- **[V] Frame: VehicleAsmb (vehicle assembly frame).** Shapes are placed with `ComputeMatrixAsmb2VehicleAsmb()` (`AeroMeshSource.cs:46-49`), and `PanelMesh.PlaceInto` applies the shape's orientation and position (`PanelMesh.cs:63-73`). Units are metres (collider sizes are authored in metres), stored as `float`/`System.Numerics.Vector3`.
- **[V] Not centre-of-mass-relative.** Physics passes `props.CenterOfMassAsmb` as the moment point, and each panel's arm is `centroid − CoMAsmb` (`PhysicsStates.cs:1187`; `LocalInclinationLaw.cs:249`).
- **[I] Axes.** VehicleAsmb's long axis is **+X, with the nose at +X**. Evidence:
  - The bounding-box CdA assigns Cd 0.3 to +X motion and 1.0 to −X, with the X cross-section π/4·Y·Z (`VehicleProperties.cs:124-140`; `BoundingBoxCdA.cs:12-18`).
  - Heat-shield masses sit at negative X (`Content/Core/CoreThermalAGameData.xml:12-17`).

  Drive effects from the flow direction, not from this axis.

### 3.2 Asmb, Body and Ego

**[V] `Vehicle` frame helpers (`KSA/Vehicle.cs`):**

- `Body2Cce` (`:569-575`).
- `Body2Ego => Body2Cce` (`:577-584`), `Asmb2Cce => Body2Cce` (`:586-593`), `Asmb2Ego => Body2Cce` (`:595-602`). **Body and Asmb share axes.**
- `PosAsmbToBody(p) = p − CenterOfMassAsmb`, `PosBodyToAsmb(p) = p + CenterOfMassAsmb` (`:1553-1575`). The Body frame is centred on the CoM.

**[V] The matrix to use:**

```csharp
public double4x4 GetMatrixAsmb2Ego(Camera camera) => GetMatrixAsmb2Ego(camera.GetPositionEgo(this));   // :1539-1543
public double4x4 GetMatrixAsmb2Ego(double3 bodyPositionEgo) {                                           // :1545-1551
    doubleQuat asmb2Ego = Asmb2Ego;
    double3 position = bodyPositionEgo - CenterOfMassAsmb.Transform(asmb2Ego);
    return double4x4.CreateFromQuaternion(asmb2Ego) * double4x4.CreateTranslation(position);
}
```

**[V] What "Ego" means.** Ego = camera-relative position with ECL-aligned axes:

- `Camera.EclToEgo(p) = p − PositionEcl` (`KSA/Camera.cs:246-250`).
- `GetPositionEgo(IPosition)` (`:253-265`) special-cases the followed vehicle and same-bubble vehicles for precision.

**[V] Vector convention.** Brutal `double4x4` uses row vectors with translation in `M41..M43` (see `DecomposeRigid` in `AeroMeshSource.cs:77`), so a point transforms as `p.Transform(matrix)` (`AeroMeshDebugDraw.cs:56`).

### 3.3 The per-viewport render call chain (part models)

**[V] The chain, all on the main thread:**

```text
Program.UpdateRenderingResources(frameIndex)                                  Program.cs:4769
 └ for each IViewport v in ViewportRegistry.Views where v.Visible              :4799-4807
    └ for each Vehicle in Program.VehiclesInFrame (not KittenEva)              :4809-4818
       └ Vehicle.UpdateRenderData(IViewport viewport, int inFrameIndex)        Vehicle.cs:4929 (public virtual)
          ├ if IsLargeEnoughToRender(camera)                                    :4923-4927 (≥1 px)
          ├ double4x4 m = GetMatrixAsmb2Ego(viewport.GetCamera())               :4934
          └ Parts.UpdateRenderData(in m, IsEditedVehicle, viewport, frameIndex) PartTree.cs:1548
             ├ RenderData.Compose(in m, …)        PartTreeRenderData.cs:2296  float4x4 asmb2Ego = float4x4.Pack(in m) (:2302)
             │    instance.ModelMatrix = partAsmb2VehicleAsmb * asmb2Ego        :2362-2371
             ├ RenderData.ComposeDynamic(in m, …) :2199-2232  same pattern + Temperature/TfiThickness
             └ ComposeGlass, lights, chute lines, fuel links …                   PartTree.cs:1561-1581
 Editor: Program.cs:4820-4830 uses Editor.EditingSpace.GetMatrixAsmb2Ego(MainViewport.GetCamera())
         and calls PartTree.UpdateRenderData directly for the edited tree(s).
```

**[V] Shader side** (`Content/Core/Shaders/Mesh/MeshIndirect.vert`):

- `InstanceData.WorldMatrix` (`:13-29`).
- `worldPos = WorldMatrix * vec4(localPos,1)`, with normals via `transpose(inverse(mat3(WorldMatrix)))` (`:77-86`).
- `gl_Position = global.camera.viewProjection * worldPosVec4` (`:110-111`).

**[V] Pipeline state.** Part and generic pipelines use `VkFrontFace.CounterClockwise` with back-face culling (`KSA/GenericMeshRenderer.cs:295-296`; `KSA/PartModelRenderer.cs:199,292`).

**Recipe for aero vertices:** the "model matrix" is just `float4x4.Pack(vehicle.GetMatrixAsmb2Ego(viewport.GetCamera()))`, uploaded the same way the game uploads part `ModelMatrix`. That gives Ego-space positions, which then go through the game's global camera `viewProjection` for that viewport's shader slot (`GlobalShaderBindings.DescriptorSet(viewport.ShaderSlot)`, e.g. `GenericMeshRenderer.cs:418,441`).

- [I] Outward panels are counter-clockwise in right-handed maths (§1.4), so they should be front faces under the game's CCW convention, provided Asmb→Ego involves no reflection. Verify this at runtime; for a translucent shell, render both faces deliberately.

**Converting directions:**

- Body or Asmb vector → Ego: rotate by `vehicle.Asmb2Ego` (a `doubleQuat`), e.g. `dirAsmb.Transform(vehicle.Body2Ego)` (the pattern at `Vehicle.cs:5494`).
- Point in Asmb → Ego: `p.Transform(GetMatrixAsmb2Ego(camera))`.

### 3.4 Where a mod can hook per viewport

**[I] Option 1: postfix `PartTree.UpdateRenderData(ref readonly double4x4 matrixAsmb2Ego, bool isEditedVehicle, IViewport viewport, int frameIndex)`** (public, `PartTree.cs:1548`).

- It receives the exact matrix the game used.
- It covers flight vehicles and the editor.
- It already respects the ≥1 px size cull.
- `PartTree.OwningVehicle` (public field, `PartTree.cs:60`) gives the vehicle.

**[I] Option 2: postfix `Vehicle.UpdateRenderData(IViewport, int)`** and recompute the matrix.

Neither hook records GPU commands. The game's own custom-mesh submission happens in command-recording passes such as `GenericMeshRenderer.WriteCommands` (`Program.cs:5022,5336`; `PrePassRenderer.cs:296`). Integrating a custom pipeline is a separate research item.

---

## 4. Aerodynamics computed on the mesh

### 4.1 The force path in this build (new compared with 5801)

**[V]** `PhysicsStates.ComputeDerivatives(in BubbleOrigin origin, in KinematicStates kinematic, in VehicleProperties props, in PhysicsEnvironment environment, double baseIntraStepTime, double dt, double3 positionOriginBub, double3 velocityOriginBub, ReadOnlySpan<ActiveNozzle> thrusters, ReadOnlySpan<ActiveChute> chutes, PartTree? parts)` (public static, `PhysicsStates.cs:995`) now takes a `PartTree`. Callers pass `vehicleUpdateState.ReadOnlyVehicle.Parts` (`PhysicsBubble.cs:2451,2646,2652`).

**[V] The atmospheric branch** (`PhysicsStates.cs:1029-1058`):

1. Computes `double10`, the vehicle's air-relative velocity in the Bub/Phys frame. In inertial bubbles it subtracts the atmosphere's co-rotation `ω×r`.
2. If `AtmosphericDensity > 0` and `CdA > 0`: `aeroSurfaceFlow = parts?.AwaitAerodynamics()?.GetSurfaceFlow()`.
   - Non-null → `ComputeAerodynamicLoads` (mesh path).
   - Otherwise → legacy `ComputeDrag` with `props.AerodynamicCdABody` (bounding-box CdA, `VehicleProperties.cs:124-140`).
3. Buoyancy runs in either case.
4. Ocean drag still uses CdA.

**[V] `ComputeAerodynamicLoads`** (private static, `PhysicsStates.cs:1167-1205`):

1. `q = 0.5·ρ·|v|²`. It returns early if q≈0 or the speed of sound is ≤ 0.
2. **Flow direction:** `flowDirectionAsmb = (−airVelocityBub/|v|).Transform(kinematic.Body2Phys.Inverse())`, i.e. the Body frame, which has the same axes as Asmb, as a `System.Numerics.Vector3`.
3. `surfaceFlow.Update(flowDir)`.
4. `new LocalInclinationLaw(mach = |v|/SpeedOfSound, gamma = mixture.ComputeGamma(T))`.
5. `new SkinFrictionLaw(mixture, T, ρ, |v|, wallTemperature: null)`.
6. `law.ComputeLoads(surfaceFlow, friction, flowDir, rotationPerAirspeed = bodyRates/|v|, momentPoint = props.CenterOfMassAsmb)`.
7. The force is `q·ForcePerDynamicPressure`, with drag saturation, applied to the body with `AddForceBody(double3.Zero, …)`. The torque is `q·MomentPerDynamicPressure`, with implicit damping bounds.

[V] `SurfaceLoads(Vector3 ForcePerDynamicPressure, Vector3 MomentPerDynamicPressure, float MomentStiffnessBound, float MomentDampingBound)` (`SurfaceLoads.cs:5`).

**[V] How often:** it is called for every derivative evaluation (each RK8 stage or Verlet half-step, `PhysicsStates.cs:52,1217,1262`), on vehicle-solver worker threads.

### 4.2 `AeroSurfaceFlow`: per-face running length and exposure

**[V]** `public sealed class AeroSurfaceFlow` (`AeroSurfaceFlow.cs:9-233`). Constructor: `public AeroSurfaceFlow(AeroSurface surface, BufferPool pool)` (`:45-70`).

**[V] Public per-panel results** (all `Buffer<Vector<float>>`, bundled like the panel geometry):

- `SolidRunningLengths`, `SheetFrontRunningLengths`, `SheetBackRunningLengths` (`:15-19`): distance in metres along the flow from the leading edge. Each face takes `min(upstream neighbour's length + centroid distance)`, or `0.5·sqrt(area)` when the face is fresh (`:182-208`).
- `SolidExposedFractions`, `SheetFrontExposedFractions`, `SheetBackExposedFractions` (`:21-25`): fraction 0..1 of a windward face that is visible from upstream.
- `public readonly FreestreamShielding Shielding` (`:27`).

**[V] Updates.** `public bool Update(Vector3 flowDirection)` (`:72-87`) recomputes everything **only if the direction turned more than 1°** since the last update (`TurnThresholdCosine = cos(1°)`, `:11`). It returns true when it recomputed.

### 4.3 `FreestreamShielding`

**[V]** `public sealed class FreestreamShielding` (`FreestreamShielding.cs:9-414`). Constructor: `public FreestreamShielding(AeroSurface surface, BufferPool pool, float cellsAcrossPanel = 3f)` (`:63-102`).

**[V] How it works:**

- It projects every panel onto a plane perpendicular to the flow and depth-rasterises two triangles per panel into a grid.
- Grid cell size is `sqrt(meanArea)/3`, capped at 262,144 cells (`:13, 89-99`).
- Exposed fraction = surviving cells ÷ covered cells. If fewer than 5 cells are covered, it uses point samples (`:104-159`).
- `exposedFractions.Fill(1f)` comes first, and only **windward** faces get overwritten (`FindWindwardFace`, `:210-231`):
  - solids with `normal·flow < 0`;
  - for sheets, the front or back face, chosen by sign.
- **Leeward faces report 1.0, so combine the fraction with facing.**

### 4.4 `LocalInclinationLaw` (pressure)

**[V]** `public struct LocalInclinationLaw` (`LocalInclinationLaw.cs:8-346`). Constructor: `public LocalInclinationLaw(float mach, float gamma)` (`:104-128`).

**[V] Constants and table lookups:**

- **Mach is clamped to ≥ 1.3**, and gamma is clamped to 1.1–1.667 (`:106-107`).
- The law interpolates tangent-cone (solids) and tangent-wedge (sheets) attached-shock tables, detachment, and a leeward expansion table (`LocalInclinationTable.cs`; `MIN_MACH = 1.3f`, `:13`).
- `public readonly float StagnationPressureCoefficient`: Rayleigh-pitot Cp_max (`:78,119,298-303`).
- `public readonly float BasePressureCoefficient = −1/M²` (`:80,120`).

**[V] Public evaluation methods:**

- `public readonly void ComputeFacePressures(AeroSurfaceFlow surfaceFlow, Vector3 flowDirectionAsmb, Span<float> facePressures)` (`:141-160`). It writes a Cp per face (`FaceCount` long: solids, then sheet fronts, then sheet backs), shielded towards the leeward value by the exposed fraction (`Shield`, `:224-228`).
- `ComputePressureCoefficient(float sinInclination, TangentBody body)` (`:162-165`).
- `ComputeLoads(...)` (`:130-139`).

**[I] Cp is a natural heating proxy.** On the windward side `Cp/Cp_max` follows the Newtonian sin²θ trend. The debug draw normalises Cp the same way (§5).

### 4.5 `SkinFrictionLaw`

**[V]** `public readonly struct SkinFrictionLaw` (`SkinFrictionLaw.cs:6-55`). Constructor: `public SkinFrictionLaw(AtmosphericMixture mixture, double temperature, double density, double airspeed, double? wallTemperature)`.

**[V] What it models:**

- Eckert reference-temperature laminar (0.664/√Re) and turbulent (0.37/(log Re)^2.584) friction.
- A transition Reynolds number per metre that depends on Mach.
- Recovery factors √Pr (laminar) and ∛Pr (turbulent).
- `public Vector<float> ComputeCoefficients(Vector<float> runningLength)`.

**[I] The wall-temperature input is a possible future hook for heating, but it is unused today** (physics passes `null`).

**[V] Useful public atmosphere helpers:** `AtmosphericMixture.ComputeDynamicViscosity` (`KSA/AtmosphericMixture.cs:48`), `ComputePrandtlNumber` (`:63`), `ComputeEnthalpy` (`:73`), `ComputeGamma`, `ComputeSpeedOfSound`.

### 4.6 Can a mod read per-panel results cheaply?

**[V] The game's own per-panel results:**

- They are only exposed through the physics `AeroSurfaceFlow` (`Aerodynamics._surfaceFlow`, reached through `GetSurfaceFlow()`).
- They are mutated on physics workers while the main thread renders (§2.4).
- They are allocated lazily from a pool with no locking.
- There are no per-vertex results anywhere.

**[I] What to do instead: compute your own.**

- `AeroSurface.Compute(in mesh.Vertices, mesh.SolidPanels, mesh.SheetPanels, myPool)`, then `new AeroSurfaceFlow(mySurface, myPool)`, then `flow.Update(flowDirAsmb)`. Then optionally `new LocalInclinationLaw(mach, gamma).ComputeFacePressures(flow, flowDirAsmb, span)`.
- All of these are public. They depend only on the managed mesh arrays and **your** pool, so the result outlives game rebuilds safely, and you can run it on a worker thread you own.
- This is exactly what `AeroMeshDebugDraw` does: own pool, own flow, reset when the mesh identity changes (`AeroMeshDebugDraw.cs:24-28, 47-50, 114-130`). It does use the game mesh's `Surface` rather than its own copy.
- Cost: `Update` is a no-op until the flow turns by 1°. A full recompute is O(panels) plus a raster of ≤ 262 k cells, i.e. sub-millisecond for ≤ 1,500 panels [I, estimate].

**A snapshot alternative [I]:** copy the game's `SolidExposedFractions` in a Harmony postfix on `Universe.ApplyVehicleSolvers()`, while the physics workers are idle (`Program.cs:2528-2537`). It is still fragile, because `FlushDirtyDerived` follows right after.

### 4.7 Freestream representation summary

**[V] Physics:**

- `airVelocityBub`: `double3`, Bub/Phys frame, vehicle velocity relative to local air.
- The flow direction used on the mesh is **−normalize(airVelocity) rotated into the Body frame** (Asmb axes), as a `Vector3` (`PhysicsStates.cs:1179-1181`).
- Rotation enters as `bodyRates/|v|` (Body frame).

**[V] Main-thread equivalent** (used by the debug draw):

- `AeroMeshDebugDraw.ComputeFreestream(ReadOnlyPhysicsStates states)` (public static, `AeroMeshDebugDraw.cs:198-213`) returns `AeroFreestream(Vector3 Direction, LocalInclinationLaw Law)` (`AeroFreestream.cs:5`).
- `Direction = −airVelocityBody/|…|`.
- It returns null when there is no atmosphere, the speed is zero, or the speed of sound is zero.
- Inputs: `vehicle.GetPhysicsStates()` (`Vehicle.cs:1190-1194`, built from the main-thread copies of the kinematic and environment state) and `ReadOnlyPhysicsStates.ComputeAirVelocityBody()`, which returns `float3` = `ComputeSurfaceVelocityBub()` rotated into Body (`ReadOnlyPhysicsStates.cs:44-47`; `PhysicsStates.cs:225-228`).

---

## 5. Existing rendering of the aero mesh

**[V]** `public sealed class AeroMeshDebugDraw : IDisposable` (`KSA.Aero/AeroMeshDebugDraw.cs`).

**[V] How it draws** (`Draw(ImDrawListPtr drawList, Aerodynamics? aerodynamics, in double4x4 matrixAsmb2Ego, Camera camera, float2 viewportPos, bool drawNormals, AeroFreestream? freestream)`, `:40-105`):

- **CPU only, through ImGui.** Every frame it transforms every vertex with `matrixAsmb2Ego` (double precision) and projects it with `camera.EgoToScreen`.
- It draws panel edges with `ImGuiHelper.DrawLine` on the main overlay draw list:
  - structural panels light grey;
  - contoured panels orange;
  - sheets green.
- Optional normals are drawn at `0.5·PanelWidth` (`:215-240`).
- In flight it also fills pressure triangles (`DrawPressures`, `:127-171`):
  - own `AeroSurfaceFlow`, then `ComputeFacePressures`;
  - colour = red channel of `(Cp − Cp_base)/(Cp_stag − Cp_base)`, alpha 128;
  - painter-sorted by distance.

**[V] There are no GPU buffers for the aero mesh anywhere.** No code outside `KSA.Aero`/`KSA` debug paths references `AeroMesh`.

**[V] Toggles:**

- `public static bool Program.DrawAerodynamics` (`Program.cs:262`):
  - in flight: the "Draw Aerodynamics" checkbox in the vehicle physics-debug panel (`Vehicle.cs:5315`), which needs "Show Physics Debug" (`Program.cs:4420`, `Program.ShowPhysicsDebug`, `:244`); the overlay draws for vehicles in the controlled vehicle's bubble (`Vehicle.cs:5114-5117, 5538-5542`);
  - in the editor: menu item "Draw Aerodynamics" (`Program.cs:3992`; `VehicleEditor.cs:6585-6591`, no freestream).
- `public static bool Program.DrawAeroMeshNormals` (`Program.cs:264`) has no UI; set it in code.
- The readout `AeroMeshDebugDraw.DrawReadout(PartTree)` (`:242-296`) shows panel, structural, contoured and sheet counts, lone bodies, clusters, erased count, closed/OPEN, pinched edges, panel width and build time.

**[V] Dump command.** The terminal command **`dumpaero`** (`:298-318`, registered at `Program.cs:977`) writes the edited or controlled vehicle's mesh as `.obj` (groups `structural`/`contoured`/`sheets`) and `.shapes.json` to `<Documents>/exports/aero/` (`AeroDump.cs:36-50,141-170`).

- **Use this to inspect real vehicle meshes offline** (counts, topology) before writing any GPU code.

**[I] What can be reused:**

- The identity-reset pattern and own-pool `AeroSurfaceFlow`.
- `ComputeFreestream`.
- The Cp normalisation.
- Not the drawing itself, which is ImGui lines and triangles.

---

## 6. Thermal and re-entry features in this build

**[V] No re-entry heating simulation exists.**

- A search of decomp and `Content/` for reentry, re-entry, plasma, ablat, heat flux, heatshield, incandescen, shock layer and aerothermal finds nothing relevant:
  - "Plasma" only appears in an ImPlot colormap and the Sun renderer.
  - "Shock" only appears in exhaust shock-diamond parameters and an explosion `ShockWave` particle emitter (`Content/Core/ParticleEmitterAssets.xml:507`).
- There is no skin temperature, heat flux or ablation module.

**[V] Heat shields** (`Content/Core/CoreThermalAGameData.xml:3-155`) are editor-tagged "Thermal". They have diameters and a hollow semi-ellipsoid aluminium inert mass, and nothing else: no module, no dynamic model, no thin-film or heat texture.

**[V] `FxTemperature`** (`KSA/FxTemperature.cs`, `KSA/FxTemperatureState.cs`) is a visual-only module:

- **Who gets it:** it is created only for full parts that have a sub-part with `PartModelDynamicModule` (`:25-51`).
- **State:** `FxTemperatureState { required float EmissivityFraction; required float ThinFilmFraction; }`.
- **`UpdateModules`** (`:53-152`):
  - EMA (τ = 15 s) of nozzle exhaust ρ·T over its maximum.
  - Thin-film build-up.
  - Otherwise, **frost**: negative `EmissivityFraction` built from tank fill and air density, and thawed by dynamic pressure between 2.5 and 30 Pa (`:21-23,63,149-151`).
- **It is not driven by aerodynamic heating.**

**[V] Render path for temperature:**

- `PartTreeRenderData.ReadFxTemperature` (`:2185-2197`) → dynamic batch `Temperatures`/`TfiThicknesses`.
- Refreshed per compose for "sim-driven" slots (`:2026-2036, 2104-2122`).
- **Only `PartModelDynamic` instances carry `Temperature`.** Static `PartModel.PerInstanceData` has `ModelMatrix`, `StateBitFlag`, `EmissiveColor` and `Wetness` only (`:2362-2371`).
- In the shader, glow = `TEMPERATURE_LUT(sampledHeatTFI.g * Temperature * 1.75)` and is only applied when the material has a TFI/Heat texture (`Content/Core/Shaders/Mesh/MeshIndirect.frag:128-138, 299-305`). Only propulsion assets ship one (e.g. `CorePropulsionA_TextureAtlas_TFI_Heat`, `Content/Core/CorePropulsionAAssets.xml:9,14`).

**[V] `EmissiveColor`** on static parts is the battery or power status-light colour (`PartTreeRenderData.cs:1118-1158`), not heat.

**[I] Could a mod feed "heat" into existing visuals?**

- Only by patching `FxTemperature.UpdateModules` (a postfix that writes `EmissivityFraction`).
- That would only light nozzle-like dynamic parts with heat-masked textures, and frost logic uses negative values.
- **Not viable for hull glow; render your own effect.**

**[V] Telemetry already computed:**

- `Vehicle.ComputeDynamicPressure()`: `0.5·ρ(alt)·surfaceSpeed²`, computed on demand (`Vehicle.cs:3213-3216`; `PhysicalAtmosphere.cs:168-171`).
- `Vehicle.GetSurfaceSpeed()` / `GetSurfaceVelocityCci()` (`:3202-3211`).
- `ref readonly PhysicsEnvironment Vehicle.PhysicsEnvironment` (`Vehicle.cs:636`): `AtmosphericDensity`, `AtmosphericPressure`, `AtmosphericTemperature`, `SpeedOfSound`, `InPhysicsRadius`, `ClosestParent` (`PhysicsEnvironment.cs:12-28`; sound speed from the mixture at `:100`).
- **There is no Mach property.** Compute `airspeed / SpeedOfSound`.
- `VehicleUpdateState` (worker-side, `VehicleUpdateState.cs:84-88`):
  - `public double PeakGLoad, PeakDynamicPressure, FilteredGLoad`;
  - peaks reset every frame in `PrepareFromWorker` (`:345-346`);
  - updated per substep in `PhysicsBubble.IngestStepKinematicMeasurements` (`PhysicsBubble.cs:2682-2698`). Note that q there uses `max(ρ_air, ρ_ocean)·|v_surface|²/2`.
- Published to the main thread as `ref readonly StructuralLoad Vehicle.StructuralLoad` (`Vehicle.cs:640`):
  - `PeakGLoad`, `MaxGLoad`, `PeakDynamicPressure`, `MaxDynamicPressure` (= 200,000 Pa, `VehicleStructuralLimits.cs:15`), `IsPressureHydrodynamic`, `GLoadFraction`, `DynamicPressureFraction` (`StructuralLoad.cs:3-37`; filled at `PhysicsBubble.cs:1241-1245`).
- `ref readonly KinematicMeasurements Vehicle.KinematicMeasurements`: `AccelerationBody`, `AngularAccelerationBody`, `DeltaVelocityCci` (`KinematicMeasurements.cs`).

---

## 7. Vehicle size metrics

**[V] Available on the vehicle and its properties:**

- `VehicleProperties` (`ref readonly Vehicle.Props`, `Vehicle.cs:634`; `VehicleProperties.cs:20-61`):
  - `Box BoundingBoxAsmb`: Bepu `Box` with `HalfWidth`/`HalfHeight`/`HalfLength` on Asmb X/Y/Z.
  - `float3 GeometricCenterAsmb`: box centre.
  - `float BoundingSphereRadiusBody`: about the CoM.
  - `ComputeBoundingSphereRadiusAsmb()`: half-diagonal.
  - `MassToGeometryAsmb`, `CenterOfMassAsmb`.
  - `TotalSurfaceArea`, `TotalVolume` (bounding-box based).
  - `BoundingBoxCdA AerodynamicCdABody`.
- How the bounds are computed: from the Bepu collider compound, or a part-bounds fallback (`Vehicle.cs:2218-2247`).
- Convenience accessors: `Vehicle.BoundingBoxHalfExtentsAsmb` (`float3`), `Vehicle.BoundingSphereRadiusBody`, `Vehicle.MeanRadius` (`Vehicle.cs:620-626`).

**[V] Available from the aero mesh:**

- `AeroMeshSource.Bounds`: `(Vector3 Min, Vector3 Max)` in VehicleAsmb, the union of collider-shape AABBs (`AeroMeshSource.cs:21,57-68`).
- `Aerodynamics.WidthBounds`.
- `AeroMesh.PanelWidth`: characteristic length ≈ typical cross-section ÷ 8.

**[V] Per part:** `Part.BoundingBoxVehicleAsmb` (`(double3 Min, double3 Max)`, `Part.cs:895`).

**[I] Options for effective nose radius and reference length:**

1. **Frontal-area equivalent:** `R_n ≈ sqrt(A_front/π)`, where `A_front = Σ_windward area·(−n·flow)·exposedFraction` from your own `AeroSurfaceFlow`.
2. **Local curvature** at the stagnation panel: the panel with maximum `−n·flow` and its neighbours via `AeroSurface.OppositeEdges` (or your own adjacency from `ClosedSurfaceChecks.AllocateEdgeAdjacency`, public).
3. **Cheap fallback:** half the smaller cross-axis bounding-box dimension (perpendicular to the flow).

For reference length, use the bounding-box extent along the flow, or `ComputeBoundingSphereRadiusAsmb()`.

---

## 8. Recommended approach for falling-star

### 8.1 Obtaining the mesh (main thread, once per frame per vehicle)

1. Hook per viewport with a postfix on `PartTree.UpdateRenderData(ref readonly double4x4 matrixAsmb2Ego, bool isEditedVehicle, IViewport viewport, int frameIndex)` (`PartTree.cs:1548`). You get the exact Asmb→Ego matrix the part models used, for flight and editor. Alternatively, postfix `Vehicle.UpdateRenderData` and call `GetMatrixAsmb2Ego(viewport.GetCamera())`.
   - Do the mesh polling **once per tree per frame**, not per viewport. For example, key it on `frameIndex`, or poll in a postfix on `PartTree.FlushDirtyDerived()` (`Program.cs:2590`, main thread, right after any unpublish).
2. Poll: `var aero = tree.Aerodynamics; var mesh = aero?.Mesh;`. That is a non-blocking `Volatile.Read`.
   - **Never call `AwaitAerodynamics()`/`RefreshAndAwaitAerodynamics()` from the render path**; they block and they publish.
   - **Never call `aero.GetSurfaceFlow()`.**
3. Change detection: `!ReferenceEquals(mesh, cache.Mesh)`. Do not compare `aero` objects, because they are recycled. Store `aero.Source.Hash` for logs and diagnostics.
4. If `mesh == null`:
   - while `tree.IsRebuildingAerodynamics`, keep drawing the cached copy;
   - if `HasAerodynamicsBuildFailed` or there is no cache, use the fallback (§8.6);
   - drop the cache if `tree.IsDisposed`, or if `vehicle.Parts`/`tree.Root` changed.
5. If `mesh.SolidPanels.Length + mesh.SheetPanels.Length == 0`, the vehicle has no colliders; use the fallback.

### 8.2 Extracting flat arrays for GPU upload (once per mesh change)

Use only the managed, immutable data. It is safe on any thread and outlives retirement, so the work can be done off-thread.

- **Positions:** `float3[Vertices.Count]`. For `b` in `Bundles`, `lane` in `0..Vector<float>.Count-1`, `i = b*W + lane < Count`: `(Bundles[b].X[lane], .Y[lane], .Z[lane])`. Or simply `mesh.Vertices[i]`.
- **Indices:** `AeroMeshTriangulation.AllocateTriangles(in mesh.Vertices, mesh.SolidPanels)` and, separately, the same for `mesh.SheetPanels`. Keep sheets as a separate range so they can be drawn double-sided.
  - The result is `int[]`. Vertex counts sit far below 65,536 [I], so `uint16` indices are possible. Check `Vertices.Count` before narrowing.
- **Normals:** none are stored.
  - Flat: per panel, `normalize(ClosedSurfaceChecks.PanelVectorArea(in mesh.Vertices, in panel))`.
  - Smooth: area-weighted accumulation of panel vector areas per vertex, **solids only**. Sheets share fin-root vertices with the hull (§1.4) and should be flat-shaded or given their own duplicated vertices.
  - [I] For a shock-layer shell pushed out along normals, smooth normals avoid cracks, but box and hull creases will round off. That is acceptable for plasma.
- **Per-panel attributes** worth keeping in a storage buffer indexed by panel:
  - area `|PanelVectorArea|`;
  - centroid;
  - normal;
  - an `isSheet` flag;
  - a triangle→panel map: one entry per triangle, or 2 per quad as emitted by `AllocateTriangles`.
- **Bounds:** min/max over the positions (VehicleAsmb), plus `mesh.PanelWidth`.

### 8.3 Transform

- Model matrix per viewport: `float4x4.Pack(matrixAsmb2Ego)`, or `vehicle.GetMatrixAsmb2Ego(viewport.GetCamera())`.
- Upload it like the game's part `ModelMatrix`.
- In the shader: `worldPos = M * vec4(posAsmb,1)` and `gl_Position = global.camera.viewProjection * worldPos`, using that viewport's global descriptor set. Normals use `mat3(M)` (rotation only, no scale).
- Flow direction:
  - Main thread: `flowAsmb = −normalize(vehicle.GetPhysicsStates().ComputeAirVelocityBody())`, or `AeroMeshDebugDraw.ComputeFreestream(vehicle.GetPhysicsStates())?.Direction`.
  - Either pass it as a uniform in Asmb space and do facing tests before transforming, or rotate it into Ego with `vehicle.Asmb2Ego`.

### 8.4 Per-panel data worth using

- **Cheapest (GPU only):** windward factor `max(0, dot(n, −flow))`, optionally squared (Newtonian ∝ sin²θ). Per vertex or per panel, in the vertex shader.
- **Better (CPU, own objects; recompute only when the flow turns more than about 1°):**
  1. Create your own `BufferPool`.
  2. `mySurface = AeroSurface.Compute(in mesh.Vertices, mesh.SolidPanels, mesh.SheetPanels, myPool)`.
  3. `myFlow = new AeroSurfaceFlow(mySurface, myPool)`.
  4. Each frame, `if (myFlow.Update(flowAsmb))`, re-upload these per-face values:
     - `SolidExposedFractions`, gating windward faces only: shielded downstream parts glow less;
     - `SolidRunningLengths`: distance from the leading edge, which fades wake streaks or boundary-layer glow;
     - optionally Cp from `new LocalInclinationLaw(max(M,1.3), gamma).ComputeFacePressures(myFlow, flowAsmb, span)`, normalised `(Cp − Cp_base)/(Cp_stag − Cp_base)` as the debug view does.
  5. When the mesh changes, `myPool.Clear()` and rebuild.
  - **Face order:** solids, then sheet fronts, then sheet backs (`AeroSurface.LocateFace`).
- **Vehicle-level drivers** (main-thread published values):
  - ρ, T and a from `vehicle.PhysicsEnvironment`;
  - airspeed `|ComputeAirVelocityBody()|`;
  - Mach = airspeed/a;
  - q from `vehicle.ComputeDynamicPressure()` or `StructuralLoad.PeakDynamicPressure`;
  - gamma from `ClosestParent.GetPhysicalAtmosphere()?.Mixture.ComputeGamma(T)`.
  - [I] For intensity use a Sutton–Graves-style `q̇ ∝ sqrt(ρ/R_n)·V³` with R_n from §7, then fade below roughly Mach 3–5 and in thin air.

### 8.5 Pitfalls

- **Use-after-free.** Never cache or use the game's `AeroMesh.Surface`/`AeroSurfaceFlow` `Buffer<T>`s across frames, and never touch them off the main thread. They are freed with `NativeMemory.AlignedFree` when the `Aerodynamics` object is recycled. Building your own `AeroSurface` from the managed arrays avoids the problem entirely.
- **Races.** The physics `AeroSurfaceFlow` is written by vehicle-solver workers concurrently with rendering, and its lazy creation uses a pool with no locking.
- **Null gaps.** In flight the mesh is unpublished for the whole rebuild, at least about one frame, after every structural or transform change, staging, docking or decoupling.
  - `Aerodynamics.Mesh` is declared non-nullable but can be null.
  - Freshly created trees have no mesh until the first flush and build.
- **Recycled wrapper.** Detect change on `Mesh` identity, not on `Aerodynamics`.
- **Stale geometry.** Keyframe animations (deployables) do not trigger rebuilds (§2.2). Erased thin shapes, such as antennae and thin rods, are missing. The mesh follows colliders, not visual meshes, so silhouettes are approximate.
- **SIMD lane width.** `Vector<float>.Count` varies by CPU. Do not hardcode 4 or 8.
- **Sheets.** Fins are zero-thickness two-sided surfaces. Draw them with culling off, or with two faces.
- **KittenEva** is skipped in the vehicle render loop. Its mesh is a capsule.
- **Editor.** The editor publishes by swapping, so there is no null gap there, and it uses the main-viewport camera matrix for all viewports (`Program.cs:4823`).
- **Pressure law limit.** `LocalInclinationLaw` is a supersonic law: Mach below 1.3 is clamped. Physics also falls back to CdA drag whenever no flow is available.

### 8.6 Fallback when there is no aero mesh

**[I] Options, in order of preference:**

1. Keep the last good copy for that `PartTree` while `IsRebuildingAerodynamics`.
2. Build a proxy from `Props.BoundingBoxAsmb` and `GeometricCenterAsmb`: an ellipsoid or capsule along the box's longest axis, or one box per part from `Part.BoundingBoxVehicleAsmb`. Use the same Asmb→Ego matrix.
3. If you need a real mesh (for example after a deployment), build one yourself: `AeroMeshSource.Gather(tree)` on the main thread (it reads the part tree), then `AeroAssembly.Build(source.Shapes, new AeroBodySettings(), null, myPool, out _)` on your own worker thread.
   - Both are public.
   - It costs one full build (`BuildMillis`-sized). Throttle it, and cancel on rebuild.

---

## 9. Open questions to check at runtime

- Typical panel, vertex and triangle counts and `BuildMillis` for stock craft: use `dumpaero` and the physics-debug readout.
- Whether outward aero triangles are front-facing under the game's CCW pipeline state and projection.
- How long the null gap actually lasts in flight after staging, and whether vehicles outside the controlled bubble publish promptly.
- What a per-frame own-`AeroSurfaceFlow` update costs on a 1,500-panel craft, and how often the flow turns more than 1° in practice (tumbling debris).
- How a mod can record draw commands into the game's passes with its own pipeline. This is not covered here; start from `GenericMeshRenderer` (`KSA/GenericMeshRenderer.cs:196-468`) and its call sites (`Program.cs:5022,5336`).
