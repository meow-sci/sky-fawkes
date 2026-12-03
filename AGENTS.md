# Rules for agents working in this repository

The specification is `docs/DESIGN.md`; background research is in `docs/research/`.

## Code

- `src/Core/` is plain .NET: BCL and `System.Numerics` only. It never references `KSA`, `Brutal.*`, `StarMap` or
  `HarmonyLib` (no `using`, no qualified names), because `tests/core` compiles it without the game.
- `src/Runtime/AeroMeshExtractor.cs` is the only code that reads the game's aero mesh. It may use `KSA.Aero` and
  `src/Core` and nothing else from the mod, because `tools/aero_host.py` compiles it alone against the game DLLs
  to run it on the game mesher's output.
- Hooks are Harmony prefixes and postfixes only, never transpilers. Every hook body is wrapped in `try`/`catch`, so
  no exception reaches the game loop. When a hook target changes, update the target table in
  `tools/inspect_host.cs` in the same change.

## Shaders

- Entry stages are `Assets/Shaders/*.vert|frag`, declared in `Assets/falling-star.xml`; shared GLSL lives in
  `Assets/Shaders/Content/FallingStar/`.
- KSA resolves an include relative to the including file and has no include path, so entry stages write
  `#include "Content/FallingStar/<file>.glsl"`, and a shared file includes a sibling by its bare name.
- Every file containing an `#include` declares `#extension GL_GOOGLE_include_directive : require` before it.
- The push-constant block and `PlasmaPush`, the vertex inputs and `PlasmaVertex`, and the constants shared with C#
  change together; `tools/check_shaders.py` compares them.

## Finishing work

- Run `tools/check_all.sh` before calling work done. It needs the .NET 10 SDK, Python 3, the Vulkan SDK and the KSA
  DLLs (`$KSA_DLL_DIR`, else `../ksa-game-assemblies/current/dll`).
- Do not update `README.md` during feature or bugfix work; it is user-facing and maintained by hand.
- Nothing in this repository proves in-game behaviour. The checks cover the build, shaders, package layout, hook
  signatures and the mesh path on the output of the game's aero mesher for stand-in vehicles (not stock parts, not
  a running game). Never report something as working in the game unless it was run there; keep such items in
  `docs/DESIGN.md` section 9.
