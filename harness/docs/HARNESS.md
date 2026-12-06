# The in-game test harness

This folder lets a coding agent (or a person at a terminal) do everything a mod needs to be tested in the real
game without anyone touching it: build the mod, prepare a private game data folder, start the game through
StarMap, wait until it is ready, put a vehicle in any flight condition, look at the result as numbers and as
pictures, and stop the game again.

It has two halves and one file that describes the project:

| Part | Where | What it is |
| --- | --- | --- |
| Controller, `ksa-agent` | `src/KsaAgent` | A .NET console program: a command line and the same commands as an MCP server. Runs outside the game. |
| Bridge, `agent-bridge` | `src/AgentBridge` | A StarMap mod that runs commands inside the game. Reference: [BRIDGE.md](BRIDGE.md). |
| Project file, `ksa-agent.json` | repository root | Which mods to build and load, which vehicle designs to install, how to launch. |

```
 agent / terminal                         the game process
┌──────────────────┐   JSON lines over   ┌─────────────────────────────────┐
│ ksa-agent        │   loopback TCP      │ StarMap ─ KSA                   │
│  CLI  or  MCP    │ ──────────────────► │  mods/agent-bridge  (commands)  │
│                  │ ◄────────────────── │  mods/<mod under test>          │
└───────┬──────────┘                     └───────────────┬─────────────────┘
        │ builds, deploys, starts, stops                 │ reads and writes
        ▼                                                ▼
   .harness/starmap/<version>              .harness/instances/<name>
                                            (settings, manifest, mods, Vehicles,
                                             saves, logs, screenshots)
```

Nothing in `harness/` names the mod it is used for. What is specific to this repository is `ksa-agent.json`,
`tests/game/` and the commands the mod itself contributes (`src/Runtime/AgentCommands.cs`).

## Quick start

`harness/ksa-agent` (`harness\ksa-agent.cmd` on Windows) builds the controller on first use and runs it. From
anywhere inside the repository:

```
harness/ksa-agent doctor            # what is in place and what is missing; changes nothing
harness/ksa-agent setup             # once: download StarMap, create the instance, build, deploy
harness/ksa-agent launch --build    # build, deploy, start the game, wait until it is ready
harness/ksa-agent run tests/game/scenarios/smoke.json
harness/ksa-agent call vehicle.place altitude=60000 speed=7000 attitude=retrograde hold=state
harness/ksa-agent shot              # a picture under .harness/out, and a smaller copy for reading
harness/ksa-agent stop
```

Every command prints one JSON document on standard output, `{"ok": true, ...}` or
`{"ok": false, "error": {"code", "message"}}`, and progress on standard error. Exit code 0 is success, 1 failure,
2 wrong usage. `ksa-agent --help` and `ksa-agent <command> --help` are the reference for options.

The usual loop while working on a mod:

1. Change the code.
2. `ksa-agent restart --build` (a mod is loaded once, at game start, so a new build needs a restart; the game
   is ready about 10 s after it starts on the machine this was written on).
3. `ksa-agent run <scenario>` or individual `call`/`shot` commands; read the numbers and look at the pictures.
4. `ksa-agent stop` before going back to a long stretch of editing.

The shell wrapper rebuilds the controller when its sources are newer than its build. The Windows wrapper builds it
only when it is missing, and so does nothing for a controller that is merely out of date; `doctor` has a
`controller` check that says so on every system, with the build command.

## Commands

| Command | Purpose |
| --- | --- |
| `paths` | Every folder and file the harness uses, resolved. |
| `doctor` | Checks dotnet, the game folder and version, StarMap, the instance, settings, manifest, each mod's build output and installed copy, vehicle folders, profiles, what recording video needs (as warnings only) and the running state. Each failed check comes with a fix. |
| `setup` | Downloads StarMap (checking its SHA-256), creates the instance, builds what has never been built, deploys. Safe to repeat. |
| `build` | Runs the build command of the bridge and of each enabled mod. |
| `deploy` | Brings the instance up to date: mods, `manifest.toml`, content folders, vehicle designs, `settings.toml`. `--build` builds first. It is refused while the game runs unless `--force` is given; the game keeps the assemblies it loaded, and picks up shaders and vehicle designs when asked to (below). |
| `launch`, `restart`, `stop`, `status` | The game's lifecycle. `--build` on `launch` and `restart` builds and deploys first. `status` tells `stopped`, `starting`, `loading`, `ready`, `unresponsive` and `crashed` apart. `stop` asks the game to quit and kills it only if it does not; `stop --kill` does not ask. |
| `call <method> [key=value ...]` | One bridge command. `commands [prefix]` lists what the running game offers. |
| `shot` | A screenshot, plus a smaller copy for reading when it is wider than `--max-width` (default 1280). |
| `image stats`, `image diff`, `image crop`, `image scale` | Measuring and comparing PNGs without leaving the tool. |
| `image sheet` | Several PNGs as one labelled grid, so a set of pictures is read in one look instead of one file at a time. |
| `logs` | The game log, the console log, the run's standard output and the bridge log, filtered. |
| `run <scenario.json>` | A scripted sequence of calls, pictures and expectations. `--check` only validates the file and needs no game. |
| `video setup`, `video start`, `video stop`, `video record`, `video frames` | A video of the game's window, recorded by OBS Studio, and strips of consecutive frames cut out of it. See [Video](#video). |
| `mcp` | The same commands as MCP tools. |

`call` takes parameters as `key=value` words. A value that parses as JSON is JSON (`3`, `true`, `[0,0,1]`),
anything else is a string, and `a.b=1` makes `{"a": {"b": 1}}`. `--params '<json>'` gives the whole object.

## What a launch does

The controller reproduces what a mod manager does for a player, with nothing shared with the player's own game:

1. **StarMap** is unpacked once into `.harness/starmap/<version>`. `StarMapConfig.json` there is rewritten on every
   launch to point at the game folder.
2. **The instance** is a folder of its own, `.harness/instances/<name>`, that the game uses as its user-data folder
   in place of `Documents/My Games/Kitten Space Agency`: settings, the mod manifest, mods, saved vehicles, save
   games, logs and screenshots all live there. The game is told through both `-InstancePath <folder>` and
   `STARMAP_INSTANCE_PATH`.
3. **Deploying** mirrors each mod's staged build into `<instance>/mods/<id>`, removes mod folders the project file
   does not name, and writes `manifest.toml` with the game's own `Core` first, then the bridge, then the mods in
   the order given. Content folders and vehicle designs are copied in, adding and replacing only.
4. **`settings.toml`** gets the values that let the game start with nobody there (windowed, no system picker, no
   welcome or changelog window, muted) and the selected profile's values. Only those keys are touched; the rest of
   the file stays as the game wrote it.
5. **The process** is started detached with the StarMap folder as its working directory, by the program that fits
   the system: `StarMap.exe` on Windows, the port's own launcher with `StarMap.dll` on macOS, `dotnet StarMap.dll`
   elsewhere. Its output goes to `.harness/runs/<instance>.stdout.log`, and a run record remembers the process and
   its start time so `stop` can never end a process it did not start.
6. **Waiting.** The bridge starts listening before the game's `Main`, so the controller follows the whole boot:
   it watches the process, the logs (a line that always means failure ends the wait at once, with the log tail)
   and the bridge, and returns when the game is loaded and its main thread is running. Then the startup calls of
   the project file and of the profile run.

The game needs a window and a GPU; there is no headless mode. The window does not have to be visible, focused or
on screen for anything here to work, pictures included, because they are read back from the GPU.

One game per instance. A second `launch` is refused while the first runs; another instance (`--instance <name>`)
can run beside it.

## The project file

`ksa-agent.json` is found by walking up from the current folder. It allows comments and trailing commas, relative
paths are relative to the file, and unknown keys are errors. A file `ksa-agent.local.json` beside it is merged
over it (objects key by key, everything else replaced) and is ignored by git: machine-specific values go there.

| Key | Meaning |
| --- | --- |
| `home` | Folder for everything the harness downloads or generates. Default `.harness`. |
| `game.path` | The folder that holds `KSA.dll` (or a macOS app bundle, or a folder containing one). Empty: `KSA_GAME_DIR`, then a `ksa` folder in the project or any folder above it, then the system's usual install folders. |
| `game.version` | Written to `settings.toml` so the changelog window stays closed, and into generated `meta.toml` files. Empty: read from `KSA.dll`. |
| `starmap.version`, `starmap.sha256` | A pinned release and its checksum, or `"latest"`. |
| `instance` | Name of the instance folder. `KSA_AGENT_INSTANCE` and `--instance` override it. |
| `bridge` | `id`, `stage` (the folder its build leaves the finished mod in) and `build` (a command, as a list of words). |
| `mods[]` | The mods under test, same three keys plus `enabled`. Loaded in this order after `Core` and the bridge. |
| `content[]` | `{from, to}`: folders copied into `<instance>/<to>` on every deploy. |
| `vehicles[]` | Folders of vehicle designs to install, see [Vehicle designs](#vehicle-designs). |
| `settings` | `"section.key": value` pairs for `settings.toml`, over the built-in unattended defaults. |
| `profile`, `profiles` | Launch profiles, see below. `KSA_AGENT_PROFILE` and `--profile` choose one. |
| `launch.args`, `launch.env` | Extra arguments and environment for the game. |
| `launch.readyTimeoutSeconds` | How long `launch` waits. |
| `launch.startup[]` | Bridge calls made once after every launch that waited for ready: `{call, params, timeoutMs, optional}`. |
| `video.obs`, `video.window`, `video.ffmpeg` | Where OBS is (empty: the usual places), the start of the game window's title (default `Kitten Space Agency`), the folder holding ffmpeg and ffprobe (empty: `PATH`, then the usual places). See [Video](#video). |

A build command is run without a shell, in the project root. Its only contract is that it leaves the complete mod
folder (`mod.toml`, the DLL and whatever else the mod ships) in `stage`.

## Profiles and GPU load

The game renders as fast as it can and loads the GPU fully whether or not anything is happening. A profile bundles
what decides that load: `settings.toml` values, environment variables for the bridge's frame pacing, and startup
calls.

| Profile | For | What it sets |
| --- | --- | --- |
| `low` (default) | Routine work: does it load, does it draw, are the numbers right. | 960x540 window, anti-aliasing and the expensive effects off or low, HUD at half size and no crew portraits, 30 fps while working and 4 fps when idle, interface hidden at start. |
| `high` | Validation pictures. | The game's default graphics at 1280x720, 60 fps while working, 4 fps when idle. |
| `high-rt` | A cabin seen from its seat (IVA) as the game ray traces it. | As `high`, with `graphics.IVARayTracing` on (the game's default is off); it takes effect where the device can ray trace (`Program.IsRaytracingActive`). |

`ksa-agent launch --profile high` selects one for a run. A key that some profile sets and the selected one does not
is removed from `settings.toml`, so switching back restores the game's default rather than leaving the other
profile's value behind.

Rules that follow from the frame caps (details and measurements in [BRIDGE.md](BRIDGE.md#frame-pacing)):

- **Wait through the bridge, never with a sleep in the controller.** `bridge.wait`, `time.advance` and
  `vehicle.waitUntil` keep the game at its working rate; while nothing is asked of it, it drops to the idle rate and
  the scene barely moves. A scenario's `sleep` step is a `bridge.wait` for this reason.
- A detailed picture does not need the `high` profile: `shot --scale 2` renders one frame at twice the window's
  size. Use `high` when the settings themselves matter (shadows, clouds, anti-aliasing).
- On a high-density display the framebuffer is larger than the window (twice, on a Retina display): the `low`
  window of 960x540 renders 1920x1080. `window.set` sizes the window by framebuffer pixels when exact picture
  dimensions are wanted.
- Exact before-and-after comparisons belong in the `low` profile. There, with the simulation paused and the
  vehicle held, two pictures of one scene are the same to within a handful of pixels. With the `high` profile's
  graphics the port draws a band of dark speckles on the cloud deck near the horizon that changes from frame to
  frame even when paused (it is there with the mod under test switched off, so it is the game's); crop it away
  (`image crop`) before a difference is read as the mod's.
- Stop the game when it is not being used.

## Changing a shader without a restart

C# changes need `restart --build`, because an assembly is loaded once. Shader changes do not:

```
harness/ksa-agent deploy --build --force       # copies only the files that changed into the running instance
harness/ksa-agent call shader.reload mod=sky-fawkes
harness/ksa-agent shot
```

The scene stays as it was, so with the simulation paused (`call time.set speed=0`) and the vehicle held, the
picture before and the picture after differ by the shader change and nothing else; `image diff` then measures
exactly that. A shader that does not compile comes back with the compiler's message and line, and the game keeps
drawing the last version that did. What a mod has to do for this to work is in
[BRIDGE.md](BRIDGE.md#shaders-without-a-restart).

## Vehicle designs

The game's "Launch Existing Vehicle" menu lists the designs under `<instance>/Vehicles`: one folder each, with
`vehicle.xml` and `meta.toml`. The harness installs designs from the folders named in `vehicles` on every deploy:

- a subfolder holding a `vehicle.xml` is copied as it is, with its `meta.toml` if it has one;
- a bare `<name>.xml` file is wrapped into a folder `<name>` as `vehicle.xml`;
- a `meta.toml` is written when a design has none (the design's name, the file's date, the game version and the
  system), because the game skips a folder without one.

Nothing already in the instance is deleted, so designs saved from inside the game survive. In this repository the
folder is `tests/game/vehicles`. Drop a design in, then:

```
harness/ksa-agent deploy --force                       # --force: the game may be running
harness/ksa-agent call vehicle.saves refresh=true      # the game rescans the folder; no restart needed
harness/ksa-agent call vehicle.spawn save=<name>       # on the pad, controlled, camera on it
harness/ksa-agent call vehicle.place altitude=80000 speed=7600 flightPathAngle=-1.5 attitude=retrograde hold=attitude
```

**Names.** The game lists a design under the `name` in its `meta.toml` and ignores what its folder is called, so
a folder that was renamed or copied after the game saved it keeps its old name in the game. `deploy` reports that
name for every design, `doctor` points out a design whose two names differ, and two designs that would be listed
under one name stop the deploy. `vehicle.spawn` takes either name.

**Launching more than once.** A vehicle built on a site where another one stands is built inside it, and both
break apart. `vehicle.spawn` therefore refuses an occupied site and says who is on it. `clearSite=true` removes
what stands there, `replace=true` removes the vehicle that already has the requested id, and `latitude` with
`longitude` puts the new one somewhere else. A scenario that launches its own vehicle passes
`id`, `replace` and `clearSite`, so it can be run any number of times in one game session and always starts from
one fresh vehicle; `tests/game/scenarios/launched-design.json` is that pattern, written to be copied.

`vehicle.saves` also lists the designs that ship with the game (`source: "default"`), which are launched the same
way and need nothing installed.

## Scenarios

A scenario is a JSON file of steps run in order against the running game. `ksa-agent run <file>` writes every
picture, a `report.json` and `sheet.png` (all of the run's pictures in one labelled grid) into an output folder
(default `.harness/out/<name>-<time>`) and fails when a step fails. The run stops at the first failed step unless
`--continue-on-error` is given, which is the way to see every expectation of a new scenario at once.

```json
{
  "name": "example",
  "description": "What this checks.",
  "steps": [
    { "call": "vehicle.place", "params": { "altitude": 60000, "speed": 7000, "attitude": "retrograde", "hold": "state" }, "save": "placed" },
    { "sleep": 4 },
    { "call": "mymod.state", "save": "mod" },
    { "expect": { "path": "mod.controlled.mach", "min": 21, "max": 24 } },
    { "expect": { "path": "placed.vehicle.attitude.noseToVelocityAngle", "min": 179.9 } },
    { "expect": { "path": "mod.controlled.vehicle", "equals": "${placed.vehicle.id}" } },
    { "shot": "peak", "scale": 2 },
    { "log": "Mach ${mod.controlled.mach} at ${placed.vehicle.altitude} m" }
  ]
}
```

| Step | Keys | Meaning |
| --- | --- | --- |
| `call` | `params`, `timeoutMs`, `save`, `optional` | A bridge command. `save` keeps its result under a name. |
| `shot` | `ui`, `hud`, `scale`, `maxWidth`, `warmFrames`, `save`, `optional` | A screenshot in the output folder, named by its step number and name (`07-peak.png`), with a small copy when it is wider than `maxWidth`. |
| `sleep` | | Seconds of real time, waited inside the game. |
| `expect` | `path`, and any of `equals`, `min`, `max`, `exists`; `optional` | A check on a saved result. Every condition given must hold. |
| `log` | | A line in the report and in the progress output. |

`${name.member.path}` is replaced by a saved value in `params`, in `log`, and in an expectation's `equals`, `min`
and `max`, so one result can be compared with another ("the vehicle still has the parts it was launched with").
A string that is exactly one reference becomes the value with its own type; inside longer text it becomes text;
`$${` writes a literal `${`. A file is checked completely before anything runs: unknown keys, a reference to a
name no earlier step saves, a wrong type. `ksa-agent run <file> --check` does only that, and `tools/check_all.sh`
does it for every scenario in the repository. An `optional` step that fails is recorded and does not fail the run.

A scenario does not start or stop the game and does not choose a vehicle unless a step does: it works on whatever
is there, so the same file can be run against any design. The ones in `tests/game/scenarios`, with how long each
took in the `low` profile:

| File | What it does | Steps, time |
| --- | --- | --- |
| `smoke.json` | The game is in flight with a vehicle, the mod is loaded and healthy with its menu hook installed, a picture can be taken. | 13, under 1 s |
| `entry-conditions.json` | Holds the controlled vehicle at four fixed entry conditions and checks what the mod computes and draws at each. | 42, 34 s |
| `entry-flight.json` | Flies a whole entry at 8x with the attitude held, with a picture and a reading at five points. | 33, 62 s |
| `launched-design.json` | Launches a design, checks it stands on the pad in one piece, moves it to an entry condition, checks the mod and takes pictures in two attitudes, removes it. The pattern for testing against a particular vehicle. | 38, 12 s |
| `large-craft.json` | Launches the two large designs kept under `tests/game/vehicles`, one after the other, holds each at an entry condition in three attitudes, checks the mod's mesh and wake numbers and takes a picture of each, removes it. | 123, 36 s |
| `capsule.json` | Launches the capsule kept under `tests/game/vehicles`, holds it heat shield first at an entry condition, checks the mod's streamer numbers and takes four pictures from the side; then 30 degrees off the flow and heat shield last, a picture each. | 57, 16 s |
| `trail-length.json` | Holds the controlled vehicle at one entry condition and reads the wake at trail-length settings of 1, 0.5, 0.25 and 2: the length drawn, and how much of the trail a setting below 1 cuts off. A picture at each. | 49, 13 s |
| `hook-cost.json` | Holds the controlled vehicle above the atmosphere and then at an entry condition and reads what the mod's hooks cost the main thread in each (time, and bytes allocated, which must be 0); then switches the plasma off under a hot hull and checks that one draw is left. | 50, 65 s |
| `game-profiler.json` | Holds the controlled vehicle glowing, opens the game's Profiler window (`reflect.call KSA.ProfilerUi ToggleWindow`) and checks that the mod's main-thread and GPU rows record time, that `skyfawkes.state` reads them back, and that nothing is recorded with the window closed. | 44, 20 s |
| `animation-speed.json` | Holds the controlled vehicle glowing and sets the game to 1x, 0.25x, 4x, 10x, 50x, 1000x and paused in turn; checks that the effect's motion runs at the game's speed, held at 10x above that, and that the effect stays drawn. A picture at 10x. | 78, 27 s |
| `settings-fields.json` | Opens the mod's settings window over the glowing launcher and works its fields with the pointer and `ui.keys`: a value double-clicked and typed, one typed above the field's range, one dragged, one typed and left with Escape; then scrolls to Diagnostics, opens it and picks a body from Gas from; then opens Advanced look, types two of its values and resets them. Checks every value in the mod's settings and state. Needs a game started for the run, and nobody at the mouse. | 175, 33 s |
| `advanced-look.json` | Holds the launcher glowing and paused, and sets each of the nine advanced look settings low and high in turn (`skyfawkes.settings`), checking that the state shows what each changes and nothing else, with a picture of each; then resets them and checks the state is the calibrated one exactly, and runs the flow speed at 0 and 4. | 161, 21 s |
| `gas-body.json` | Holds the launcher glowing over Earth and has every effect take its gas from each body with an atmosphere in turn (`skyfawkes.settings gasBody`), with a picture of each, then from its own body again. | 145, 47 s |
| `iva.json` | Launches the capsule kept under `tests/game/vehicles`, holds it heat shield first at an entry condition and checks that from outside no plasma is drawn before the window glass and that from its seat (IVA) all of the main view's draws are, as many as from outside; a picture of each, and one from the seat with the effect off. | 46, 7 s |
| `mods-menu.json` | Opens Mods > Sky Fawkes in the menu bar with `ui.pointer`, clicks Enabled and Settings twice each and checks the mod's state after every click; then again with the game's menu bar set to hide itself. The pattern for testing a menu. Its pointer positions are those of this game build's menu bar in flight, and nobody may move a real mouse over the window while it runs. | 104, 18 s |

The expected ranges in these files were set from what the game gave when they were first run, with margin; they
are there to catch a change, not to say what is physically right.

Everything `run` and `shot` write goes under `.harness/out`, about a megabyte a picture. Nothing reads it later,
so it can be deleted at any time.

## Video

Pictures a known time apart, taken with the simulation paused, are the main way to judge motion. A video is for
what they miss: how something moves at the full frame rate, flicker, a frame that jumps. The harness records the
game's window with OBS Studio, which it drives through OBS's WebSocket server, and cuts strips of consecutive frames
out of the recording with ffmpeg. An agent cannot watch a video, but it can read a strip.

### Once per machine

1. Install OBS Studio 28 or later (the WebSocket server is part of it). Start it once by hand, so it writes its
   configuration and asks for its permissions, then quit it. On macOS it needs Screen Recording (System Settings >
   Privacy & Security > Screen & System Audio Recording).
2. `harness/ksa-agent video setup --enable-websocket` switches OBS's WebSocket server on. It is refused while OBS
   runs, because OBS writes the file back when it quits.
3. For `video frames`, install ffmpeg (macOS: `brew install ffmpeg`).

`harness/ksa-agent video setup` (without the option) and `doctor` say what is there and what is missing.

### Commands

```
harness/ksa-agent video start --out .harness/out/video/entry.mkv
harness/ksa-agent run tests/game/scenarios/entry-flight.json
harness/ksa-agent video stop
harness/ksa-agent video frames .harness/out/video/entry.mkv --at 12.5 --count 8 --out .harness/out/video/entry-12.png
```

| Command | What it does |
| --- | --- |
| `video setup [--enable-websocket]` | Reports whether OBS is installed (where, which version) and running, its WebSocket settings (on or off, port, whether a password is required; never the password), and whether ffmpeg and ffprobe were found. With the option, switches the server on. |
| `video start [--fps 60] [--out <file>] [--empty] [--size WxH]` | Starts recording the game's window; see below. `--empty` records an empty scene instead (default 1280x720), which checks the OBS setup without a game. `--out` names the finished file; its extension chooses the container. |
| `video stop [--keep-obs]` | Stops the recording, waits until OBS has finished the file, moves it to `--out`, switches OBS back to the profile and scene collection it had before, and quits OBS if the harness started it. Reports path, size, duration and, with ffprobe, codec, width, height, average frame rate and frame count. `--keep-obs` leaves an OBS the harness started running for the next recording; a later `video stop` quits it. |
| `video record --seconds <n> [start's options] [--keep-obs]` | `video start`, a wait in the controller, `video stop`. |
| `video frames <file> --at <s> --out <png> [--count 8] [--every n] [--rect x,y,w,h] [--columns n] [--max-width px]` | Cuts `--count` consecutive frames (or every n-th) from `--at` seconds on, optionally only a rectangle of each, and lays them out as one labelled grid like `image sheet`. The single frames stay in `<out>-frames/`. |

What `video start` does, in order:

1. When OBS is not running, starts it hidden (on macOS through Launch Services, so that OBS uses its own
   screen-recording permission), opening on the profile and scene collection `ksa-agent`, and writes into
   `.harness/video/session.json` that the harness started it. The profile and scene collection OBS used last (from
   its `user.ini`) are written there too.
2. Connects to OBS on `127.0.0.1` with the password from OBS's WebSocket configuration file. An OBS that is
   recording, streaming, or running its replay buffer or virtual camera is left alone (`obs_busy`).
3. Switches to the scene collection `ksa-agent`, then to the profile `ksa-agent`, creating them through the API
   when they are missing, and remembers the ones before. In this order the user's scene collection is never
   loaded with the harness's canvas size.
4. Writes the recording settings into the harness's profile: simple output, high quality, hardware H.264 on macOS
   (`apple_h264`) and x264 elsewhere, the container, file names `ksa-agent-<date>-<time>`.
5. Reduces the scene to one window capture source and checks, with OBS's `GetInputList` and `GetSpecialInputs`,
   that the scene collection has no other input: no microphone, no desktop audio, no camera, no display capture.
   Any that OBS added to the new scene collection by itself is removed first.
6. Finds the game's window among the windows the source offers. Its title must start with `video.window` and it
   must belong to the game's process; exactly one window may qualify, else `window_not_found` with what was seen.
   The game must be running, and the bridge's `window.get`, which changes nothing, gives its picture size.
7. Sets the frame rate, then the canvas to the game's picture: the captured window without its title bar (cropped
   off the top), in even sizes. The mouse pointer is not captured.
8. Records into `.harness/out/video/`.

A step that fails after OBS was switched switches it back, and quits OBS if the harness started it. The error has
a `cleanup` part saying what was done. A command that dies half-way leaves the session file; the next `video stop`
puts OBS back, and if OBS is not running it starts it hidden on the user's own profile and scene collection only to
do that, and quits it again. Failures have their own codes: `obs_not_found`, `obs_websocket_disabled`,
`obs_unreachable`, `obs_auth_failed`, `obs_busy`, `obs_request_failed` (OBS refused a request; its status code and
comment are in the error), `window_not_found`, `video_unsupported`, `ffmpeg_missing`, `ffmpeg_failed`.

The file is `.mkv` unless `--out` ends in `.mp4` or `.mov`, which are written as fragmented MP4 and MOV. All three
can still be read when OBS or the computer stops in the middle of a recording.

### What changes in OBS, and what does not

- **Changed once**, by `video setup --enable-websocket`: `server_enabled` in OBS's
  `plugin_config/obs-websocket/config.json`. Every other key keeps its value, the password included. The harness
  reads the password from that file to log in; it never prints, logs or copies it.
- **Created on first use** through the API, then reused: the profile `ksa-agent` and the scene collection
  `ksa-agent` (`basic/profiles/ksaagent` and `basic/scenes/ksaagent.json` in OBS's configuration folder). Settings
  are changed only in those. Remove them in OBS's menus if they are not wanted.
- **Left as they were**: the user's profiles, scene collections and their sources, and OBS's general settings.
  After a recording OBS is back on the profile and scene collection it had before. OBS itself saves the user's
  scene collection file when it switches away from it and back; on the machine this was written on the sources'
  positions, which OBS stores relative to the canvas, were the same afterwards. Switching back loads the user's
  scene collection, so its sources run for the moment before an OBS the harness started quits.
- **Quitting.** An OBS the harness started is asked to close (SIGTERM on macOS and Linux, a close message on
  Windows), so it saves its state and shows no "safe mode" question at its next start. It is killed only if it is
  still there after 30 s. An OBS that was running before is never quit. When OBS's crash marker is left from an
  earlier crash, the harness does not start OBS, because it would wait at that question for an answer.

### Reading a recording

Each label in a `video frames` strip is the frame's time in the file. `=` after it marks a frame that differs from
the one before only by the encoder's noise (no pixel by more than 64 levels; on recordings of the game, repeated
frames differed by up to about 40 and new pictures by 120 or more): the game drew no new picture in between, or
changed it too little to tell.

The game's frame caps decide how many new pictures a recording holds, not OBS. In the `low` profile the game draws
at most 30 frames a second while commands run and 4 when idle, so a 60 fps video repeats each picture at least
once, and while nothing drives the game it shows a new picture about every 15 frames. Record while a scenario or a
`bridge.wait` runs (`video record` waits in the controller, which does not keep the game working). For a new
picture in every frame of a 60 fps video, raise the caps for the recording: `call bridge.pacing fps=60 idleFps=60`,
and put back the values `call bridge.pacing` shows before.

### Known limits

- macOS captures the window with ScreenCaptureKit (`screen_capture` in window mode); the older `window_capture`
  source is the fallback. The video has the captured window's pixel size, which on the machine this was written on
  was the game's framebuffer size. The window must not be minimised; whether it may be covered by other windows
  has not been tried.
- OBS's simple output always writes an audio track. The harness's scene collection has no audio source, so it is
  silent.
- One recording at a time on a machine. Starting OBS takes about 2 s; the whole of `video start` 2 to 5 s.
- Windows (Window Capture of the client area, or Game Capture) and Linux (X11 window capture) are written from OBS's
  documented settings and checked only against a stand-in. On Wayland, OBS's PipeWire sources make a person pick
  the window in a dialog, so they are refused; run the game and OBS in an X11 session.

## MCP

`ksa-agent mcp` serves the same commands as tools over standard input and output: `ksa_status`, `ksa_doctor`,
`ksa_paths`, `ksa_setup`, `ksa_build`, `ksa_deploy`, `ksa_launch`, `ksa_restart`, `ksa_stop`, `ksa_commands`,
`ksa_call`, `ksa_screenshot`, `ksa_image_stats`, `ksa_image_diff`, `ksa_image_sheet`, `ksa_logs`,
`ksa_run_scenario`, `ksa_video_setup`, `ksa_video_start`, `ksa_video_stop`, `ksa_video_record` and
`ksa_video_frames`. `.mcp.json` at the repository root registers the server for agents that read that file; it
runs the built controller, so build it once first (any `harness/ksa-agent` command does).

A tool's result is the JSON the command line prints. The tools that produce a picture also return it as an image
the agent sees directly: `ksa_screenshot` the screenshot, `ksa_image_sheet` the grid, `ksa_video_frames` the
strip of frames, and `ksa_run_scenario` the grid of every picture the run took, also when the run failed. Pictures
wider than 1280 pixels are returned as a smaller copy; the full-size file stays on disk under the path in the
result. The project file is read again for every call, so editing it needs no restart of the server; a rebuilt
controller does.

The command line and the MCP server are interchangeable. An agent with a shell loses nothing by using the command
line alone, and reads pictures by opening the files named in the results.

## Commands from the mod under test

A mod can add its own bridge commands with an attribute it declares itself, so it needs no reference to the
harness and ships unchanged to players; see [BRIDGE.md](BRIDGE.md#commands-from-other-mods). This is the most
useful thing a mod can do for its own testing: a picture shows that something is wrong, and a command that reports
what the mod computed this frame, and why it drew or did not draw, shows what. This repository's are
`skyfawkes.state` and `skyfawkes.settings`.

## Platforms

The controller and the bridge are plain .NET 10 with no native code, and the three differences between systems
(which program starts StarMap, where the game is usually installed, how a detached process is started and found
again) are decided in small pure functions (`HostResolver`, `GameLocator`, `ProcessLauncher`) whose every branch
is exercised by the checks on any machine.

What has actually been run in a game is narrower, and is stated in [What has been run](#what-has-been-run): one
machine, macOS on Apple silicon, with the community port of the game. On Windows and Linux nothing has been run.
The first thing to do there is `ksa-agent doctor`, then `setup` and `launch`; the launch result and
`ksa-agent logs` say where it stopped if it does.

Video differs by system in three places, again small and checked on any machine: where OBS and its configuration
are (`ObsLocator`), which OBS source captures one window and how it names the windows it offers
(`CaptureSources`), and where ffmpeg is (`FfmpegTools.Find`). Only the macOS branches have been run.

## What has been run

All of it on one machine: macOS on Apple silicon, the community port of game build 2026.11.25.5949, StarMap
0.5.4, .NET SDK 10.0.404, in December 2026. Through the controller's command line unless it says otherwise:

- **From nothing to a running game.** `doctor` on a fresh checkout named what was missing and the command that
  fixes each; `setup` downloaded StarMap from its release page, checked the SHA-256, created the instance and
  deployed; `launch --build` had the game ready 10.6 s after starting it (the bridge answered after 2.1 s), with
  the two mods loaded, the profile's frame caps active and the startup call made.
- **Scenarios.** All four in `tests/game/scenarios` pass, `launched-design.json` twice in a row in one session.
- **The shader loop.** With the simulation paused and the vehicle held: an edited fragment shader was copied in by
  `deploy --build --force` in 1 s and recompiled by `shader.reload` in 0.13 s; `image diff` showed the change
  confined to the plasma; restoring the file and reloading gave the first picture back, 16 of two million pixels
  differing by one step.
- **Vehicle designs.** Three designs from a scratch folder (a folder with its own `meta.toml` whose name differed
  from the folder's, and two bare `.xml` files, one with a space in its name) were installed into the running
  game, found by `vehicle.saves refresh=true` and launched. A launch onto an occupied site was refused;
  `replace`, `clearSite` and other coordinates each did what they say.
- **Profiles.** `restart --profile high` gave a 1280x720 window at the game's default graphics and a measured 58
  fps under the 60 fps cap; the next launch without a profile was back in `low` (960x540, anti-aliasing off).
- **Lifecycle.** `launch --wait none` followed through `starting`, `loading` and `ready` with `status`; a second
  `launch` refused; `stop` (the game quit by itself in 0.4 s); `stop --kill`; a game killed from outside reported
  as `crashed`, after which `stop` and a new `launch` worked.
- **Reading back.** `shot`, `image stats`, `image diff`, `image sheet`, `logs` for each source, `commands`,
  `paths`.
- **MCP.** `ksa-agent mcp` driven over standard input and output by a script, against the running game:
  `initialize`, `tools/list`, and the status, call, commands, screenshot, image, scenario and log tools, with the
  pictures coming back as images. It has not been driven by an agent's own MCP client.
- **The bridge.** Every bridge command has been run in the game at least once; what each showed is in
  [BRIDGE.md](BRIDGE.md).
- **Video**, with OBS 33.0.3 (obs-websocket 5.7.6) on macOS 27.2.1 and ffmpeg 9.1: `video setup --enable-websocket`;
  an empty scene for 4 s (ffprobe: 1280x720, 60/1 fps, 241 frames, 4.05 s) and one at `--size 640x360 --fps 30`
  into `.mp4` (640x360, 30/1, 91 frames, 3.03 s); the game's window twice while the game was in use, for 4 s into
  `.mkv` (1920x1080, 60/1, 241 frames, 4.05 s) and for 3 s into `.mp4` (1920x1080, 60/1, 181 frames, 3.03 s). Both
  times the 64-pixel title bar was cropped off a 1920x1144 capture, leaving only the game's picture, with no
  pointer. The recordings held 104 different pictures in 241 frames and 90 in 181: the game drew 26 and 30 a
  second under its 30 fps cap, and OBS reported no skipped or late frames. Each time OBS started hidden, was put
  back on the user's profile and scene collection, quit, and left no crash marker. `video frames` was run on all
  of them, with `--every` and `--rect`, and on a time past the end.

Not run:

- Anything on Windows or Linux. Beyond the launch itself, the parts that differ there and are covered only by
  checks against stand-ins: starting through `StarMap.exe` and through `dotnet StarMap.dll`, starting a detached
  process and finding it again, ending a process tree, `deploy --force` of a changed assembly while the game holds
  the old one open, and `ksa-agent.cmd`.
- `launch --load <save>`, a `content` folder with files in it, `setup --force`, `starmap.version: "latest"`, two
  instances side by side, and the detection of a failure line in the log of a real failing game.
- Designs made in the current game build's editor: the ones used were the game's own shipped designs, copied.
- Video on Windows and Linux; a recording of the game with its caps raised to 60 fps (so a video without repeated
  pictures has not been made yet) or in the `high` profile; `video start` with OBS already running, and
  `video stop --keep-obs`, other than against the checks' stand-in; recordings longer than a few seconds.

## Using the harness for another mod

1. Copy the `harness/` folder into the mod's repository. It builds on its own (`harness/Directory.Build.props`
   finds the game's DLLs through `KSA_DLL_DIR`, a `Local.Build.props`, or a `ksa-game-assemblies` checkout nearby).
2. Copy `ksa-agent.json` to the repository root and replace the entry under `mods` with the mod's id, the folder
   its build stages the finished mod folder in, and its build command. Several mods can be listed.
3. Add to `.gitignore`: `/.harness/`, `/harness/artifacts/`, `/ksa-agent.local.json`.
4. Optionally: `.mcp.json`; a folder of vehicle designs under `vehicles`; scenarios; commands of the mod's own.

The bridge is a development tool. It opens a loopback port that can run anything in the game process for whoever
holds the token in the instance folder, so it is installed only into harness instances and never packaged with a
mod.

## Where the design comes from

Two existing projects were read before this was written, and both are worth reading again when it is extended.

**Borea**, the mod manager, is where the launch contract comes from: StarMap unpacked into a folder of its own
with a `StarMapConfig.json` pointing at the game, an instance folder handed over as `-InstancePath` and
`STARMAP_INSTANCE_PATH`, a `manifest.toml` listing the mods, and the same `StarMap.dll` started by whatever fits
the system. The controller does what Borea does for a player, without its interface.

**KSArmory** has a harness of this kind for its own mod, and these ideas are taken from it: one server that is
both an MCP server and a command line; screenshots returned to the agent as images and made smaller first;
shaders recompiled in the running game; scenes that hold still so that two pictures can be compared; picture
tools (grids, crops, differences) next to the capture; and never ending a game the harness did not start. Three
things are done differently here, on purpose:

- The commands live in a mod of their own, not in the mod under test, so a mod ships to players with no test
  code in it and the harness serves any mod. A mod adds commands of its own through an attribute it declares
  itself.
- The controller talks to the game over a loopback socket, not through files. A reply arrives as soon as the
  game has it, a command can span frames and report when a condition is met, and nothing has to poll. A port is
  acceptable because the bridge is never in a shipped mod, listens on the loopback address only and requires a
  token that lives in the instance folder.
- Both halves are .NET, the one runtime every machine that can build a KSA mod already has.

## Checks

`harness/tests/Checks` runs without the game: the bridge's core against a stand-in frame loop, and the controller's
configuration, deployment, TOML editing, scenario parsing, image code, process handling and MCP server, and the
video commands against an obs-websocket server that runs inside the checks.
`tools/check_all.sh` builds the harness and runs them. Everything under `src/AgentBridge/Game` can only be checked
in the game; `tests/game/scenarios/smoke.json` is the first thing to run after a game update, and `game.state`
reports which of the bridge's patches still found their targets.
