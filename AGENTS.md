# Rules for agents working in this repository

The specification is `docs/DESIGN.md`; background research is in `docs/research/`; what real entries look like,
measured from recordings, is in `docs/reference/`.

## Code

- `src/Core/` is plain .NET: BCL and `System.Numerics` only. It never references `KSA`, `Brutal.*`, `StarMap` or
  `HarmonyLib` (no `using`, no qualified names), because `tests/core` compiles it without the game.
- `src/Runtime/AeroMeshExtractor.cs` is the only code that reads the game's aero mesh. It may use `KSA.Aero` and
  `src/Core` and nothing else from the mod, because `tools/aero_host.py` compiles it alone against the game DLLs
  to run it on the game mesher's output.
- Hooks are Harmony prefixes and postfixes only, never transpilers. Every hook body is wrapped in `try`/`catch`, so
  no exception reaches the game loop. When a hook target changes, update the target table in
  `tools/inspect_host.cs` in the same change.
- The three hooks that run in every frame (frame, lights, draw) allocate nothing once warm, wait for nothing (no
  worker, no GPU fence), and cost about 2 microseconds together while nothing glows. Every vehicle of the star
  system passes through the frame hook, so what a vehicle that will not glow costs is one or two reads.
  `tests/game/scenarios/hook-cost.json` holds this; run it after a change to anything those hooks call.
- Each of those hooks is one zone in the game's profiler, and the plasma's commands one GPU zone, through
  `src/Rendering/GameProfiler.cs` only: open it after the hook's first tests, close it in a `finally` (the game
  throws when a zone is left open), and read the profiler's flag before any tag of the mod's.
  `tests/game/scenarios/game-profiler.json` checks the rows.
- `tests/core/OriginalGeometry.cs` keeps the routines that a faster one replaced, and the checks want the same
  bytes from both. A change to what such a routine does (not only how fast) is made to its copy as well, or its
  check is retired with it.

## Shaders

- Entry stages are `Assets/Shaders/*.vert|frag`, declared in `Assets/sky-fawkes.xml`; shared GLSL lives in
  `Assets/Shaders/Content/SkyFawkes/`.
- KSA resolves an include relative to the including file and has no include path, so entry stages write
  `#include "Content/SkyFawkes/<file>.glsl"`, and a shared file includes a sibling by its bare name.
- Every file containing an `#include` declares `#extension GL_GOOGLE_include_directive : require` before it.
- The push-constant block and `PlasmaPush`, the vertex inputs and `PlasmaVertex`, and the constants shared with C#
  change together; `tools/check_shaders.py` compares them. The wake's lattice is among them: the game draws it
  with the index buffer `PlasmaPushBuilder.WakeLatticeIndices` (`sfWakeLatticeVertex`), the look-dev harness
  `tools/preview` without one (`sfWakeVertex`), and both must name the same points.
- A value passed from a vertex stage to a fragment stage is declared `centroid` and clamped where it is read, or
  it is `flat` (`docs/DESIGN.md` 6, interpolation overshoot).

## Testing in the game

`harness/` starts the real game with the mod and drives it with nobody at the keyboard. How to use it is in
`harness/docs/HARNESS.md`; the commands that run inside the game are in `harness/docs/BRIDGE.md`.

- The loop: `harness/ksa-agent restart --build`, then `harness/ksa-agent run tests/game/scenarios/<name>.json` or
  single `call` and `shot` commands, then `harness/ksa-agent stop`. A change to a shader alone needs no restart:
  `harness/ksa-agent deploy --build --force`, then `harness/ksa-agent call shader.reload mod=sky-fawkes`.
- Use the default `low` profile for routine checks and `--profile high` only for validation pictures. Stop the
  game before a long stretch of editing; never leave it running idle.
- Wait inside the game (`bridge.wait`, `time.advance`, `vehicle.waitUntil`, a scenario's `sleep`), never with a
  sleep in the shell: the game drops to a few frames a second while no command is running.
- How fast something moves is judged from pictures a known time apart: pause (`time.set speed=0`), then
  `skyfawkes.animate seconds=0.0333` before each `shot`. `tests/game/scenarios/entry-motion.json` does this;
  `docs/reference/reentry-footage.md` holds the same kind of strip from recordings of real entries, the measure to
  compare them with (its section G), and what a look change should be checked against. The motion runs at the
  game's speed, up to ten times real time (`docs/DESIGN.md` 2, Motion), so a look is judged at 1x;
  `tests/game/scenarios/animation-speed.json` checks the clock at each speed.
- Motion at the full frame rate: `harness/ksa-agent video start`, run the scenario, `harness/ksa-agent video stop`,
  then `harness/ksa-agent video frames <file> --at <s> --out <strip.png>` to read consecutive frames as one
  picture. OBS records only the game's window, in a profile and scene collection of the harness's own, and is put
  back afterwards; `harness/ksa-agent video setup` says what is missing. The game's frame caps decide how many new
  pictures a video holds: `call bridge.pacing fps=60 idleFps=60` for the recording ("Video" in HARNESS.md).
- `skyfawkes.state` and `skyfawkes.settings` (`src/Runtime/AgentCommands.cs`) are the mod's own commands on the
  bridge. A picture shows that something is wrong and the state shows what, so when a change adds something a
  picture cannot show, add it to `skyfawkes.state`.
- `harness/` knows nothing about this mod and stays that way. What is specific to sky-fawkes lives in
  `ksa-agent.json`, `tests/game/` and `src/Runtime/AgentCommands.cs`.
- Test vehicles are designs under `tests/game/vehicles` (a folder with `vehicle.xml`, or a bare `.xml` file); a
  deploy installs them and `vehicle.spawn` launches one. `tests/game/scenarios/launched-design.json` is the
  pattern for a test against a particular vehicle: copy it and change the design's name.
- Two large craft of stock parts are kept there for the shapes the launcher does not have: `flexo-1i` (63 m long
  and 57 m across) and `purrpose-two-1a` (a station of 4310 parts; give its `vehicle.spawn` `--timeout-ms 300000`).
  `tests/game/scenarios/large-craft.json` runs both. A design must use stock parts only: the test instance loads
  no mod but this one and the harness's bridge.
- `simple-capsule-1` (five stock parts) is the capsule: a heat shield with a side wall leaning 20 degrees behind
  it. `tests/game/scenarios/capsule.json` holds it heat shield first and takes the pictures from the side that
  show whether streamers start afresh along that wall; run it after a change to where streamers shed
  (`StreamerRoots`, `sfStreamerLeaving`).
- A menu or a window is worked with `ui.pointer` (pointer events to the game's ImGui, "Menus and windows without a
  mouse" in `harness/docs/BRIDGE.md`; `ui.keys` types into a field) and checked by the mod's state and a picture
  taken with `ui`. `tests/game/scenarios/mods-menu.json` does this for the mod's own menu and
  `tests/game/scenarios/settings-fields.json` for its settings window; run the one for what was changed.
- A new scenario is checked without the game by `harness/ksa-agent run <file> --check`, then run once with
  `--continue-on-error` to see every expectation's actual value; set the ranges from those.
- What the effect costs is judged by the game's frame time. Make the GPU the limit (`call window.set width=2560
  height=1052` on a display of twice that in pixels), hold the vehicle and pause, then alternate the two states
  being compared eight times or so, `call bridge.frameTimes frames=240 uncapped=true` after each, and take the
  median of the differences: one reading drifts by more than the difference sought whenever anything else uses
  the machine. Two shader versions are alternated by copying files into the instance and `shader.reload`; the
  effect against no effect by `skyfawkes.settings enabled=`. The main thread's share is in `skyfawkes.state`
  with `debugTimings` on: `frameHookMilliseconds`, `renderHooksMilliseconds`, `hooksAllocatedBytes`. The game's own
  Profiler window shows the mod's rows (`docs/DESIGN.md` 3.1; `skyfawkes.state` reports them as `gameProfiler`);
  its GPU row is the effect's GPU time on this driver, but the profiler and its window cost the game time of
  their own, so compare with it closed. A change
  made for speed is kept only when a measurement of this kind shows it, and must leave the picture as it was:
  compare full-size pictures of the same paused frame pixel for pixel, against the difference two pictures of
  the same shaders show (`docs/DESIGN.md` 9.1, the performance pass, has the method and the figures).

## What lives in this repository

- Everything a check or a test in the game needs is in this repository: vehicle designs and scenarios under
  `tests/game/`, reference stills under `docs/reference/`. A file a test needs is copied in, never read from a
  folder above or beside the repository, and no tracked file names such a folder.
- The one exception is the game's assemblies for the build, found the way purr2d2 finds them: `KSAFolder` in a
  git-ignored `Local.Build.props`, else `KSA_DLL_DIR`, else a `ksa-game-assemblies` checkout beside this
  repository (`../ksa-game-assemblies/current/dll`).
- Where the game itself is installed is a fact about the machine: `game.path` in the git-ignored
  `ksa-agent.local.json`, or `KSA_GAME_DIR` (`harness/docs/HARNESS.md`).
- Nothing of the game's is ever copied in: no game or loader DLL, no decompiled source file, no game content. The
  game is proprietary and not ours to distribute. `tools/validate.py --source` fails when a compiled binary is
  tracked or about to be; builds leave their copies under the ignored `artifacts/`, `bin/` and `obj/` only.

## Releases

- `.github/workflows/release.yml` builds and publishes the mod: a push to `main` makes the release
  `MAJOR.RUN.0`, a push to any other branch makes the prerelease `MAJOR.RUN.0-beta`, and a pull request only
  builds. `MAJOR` is the number in `release-major.txt`, `RUN` is the workflow's run number, and the version is
  stamped into `SkyFawkes.csproj` and `mod.toml` in the CI checkout only; the two committed versions are what a
  local build gets.
- The workflow runs only when a file that goes into the shipped mod changes. When what goes into the mod changes
  (a new source folder, a new kind of asset, a build file), update both `paths` lists in the workflow to match.
- The rules for versions, publishing and which old releases are deleted are the scripts
  `tools/release-metadata.sh`, `tools/stamp-release-version.py`, `tools/publish-release.sh` and
  `tools/release-retention.py`; `tools/check-release-policy.py` tests them without contacting GitHub. Change a
  rule and its test together.

## Finishing work

- Run `tools/check_all.sh` before calling work done. It needs the .NET 10 SDK, Python 3, the Vulkan SDK and the KSA
  DLLs (`$KSA_DLL_DIR`, else `../ksa-game-assemblies/current/dll`).
- Do not update `README.md` during feature or bugfix work; it is user-facing and maintained by hand.
- `tools/check_all.sh` proves nothing about behaviour in the game. It covers the build, shaders, package layout,
  hook signatures, the mesh path on the output of the game's aero mesher for stand-in vehicles (not stock parts,
  not a running game) and the harness's own logic. Behaviour in the game is shown by running it there through the
  harness. Never report something as working in the game unless it was run there, and say what was run: the
  scenario or commands, the vehicle, the profile. `docs/DESIGN.md` section 9 lists what has been run (9.1) and what
  has not (9.2); keep both current.
