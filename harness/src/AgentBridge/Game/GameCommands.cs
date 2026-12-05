using System.Collections;
using System.Reflection;
using System.Text.Json.Nodes;
using AgentBridge.Core;
using Brutal.GlfwApi;
using Brutal.ImGuiApi;
using Brutal.ImGuiApi.Abstractions;
using Brutal.Numerics;
using HarmonyLib;
using KSA;
using KsaAgent.Protocol;
using static AgentBridge.Game.GameAccess;

namespace AgentBridge.Game;

/// <summary>The game as a whole: its state, saves, clock, terminal and interface.</summary>
internal static class GameCommands
{
    [BridgeCommand("game.state", "What the game is doing right now: scene, clock, controlled vehicle, open popups, window size and which bridge patches are in place.")]
    public static object State(CommandContext context)
    {
        bool loaded = Program.IsLoaded;
        CelestialSystem? system = loaded ? Universe.CurrentSystem : null;
        var state = new JsonObject
        {
            ["loaded"] = loaded,
            ["scene"] = !loaded ? "loading" : Program.EditorFlag ? "editor" : "flight",
            ["system"] = system?.Id,
            ["gameVersion"] = GameProbe.GameVersion(),
            ["hooks"] = GameHooks.Status(),
            ["atSimPoint"] = Bridge.AtSimPointNow,
        };
        if (system is null)
        {
            return state;
        }

        var extent = Program.GetRenderer().SwapchainExtent;
        state["simTime"] = N(Universe.GetElapsedSeconds());
        state["simulationSpeed"] = JsonUtil.Number(Universe.GetSimulationSpeed());
        state["paused"] = Universe.IsPaused();
        state["autoWarp"] = Universe.IsAutoWarpActive;
        state["playerTime"] = N(Program.GetPlayerTime());
        state["framesPerSecond"] = App.FramesPerSecond;
        state["framebuffer"] = new JsonArray((int)extent.Width, (int)extent.Height);
        state["uiVisible"] = Program.DrawUI;
        state["screenshotActive"] = Program.Instance.IsScreenshotCaptureActive;
        state["controlledVehicle"] = Program.ControlledVehicle?.Id;
        state["vehicles"] = Vehicles().Count;
        state["heldVehicles"] = Placement.HeldCount;
        state["protect"] = Protection.Enabled;
        state["popups"] = PopupNames();
        return state;
    }

    [BridgeCommand(
        "game.quit",
        "Asks the game to exit cleanly (nothing is saved). The reply may not arrive before the connection closes.",
        Params = ["code:int - process exit code (default 0)"])]
    public static object Quit(CommandContext context)
    {
        int code = context.Int("code", 0);
        BridgeLog.Info($"game.quit requested, exit code {code}");
        Program.Instance.RequestExit(code);
        return new JsonObject { ["exiting"] = true };
    }

    [BridgeCommand("game.saves", "The save games in the instance's saves folder.")]
    public static object Saves(CommandContext context)
    {
        GameSaves.Refresh();
        var saves = new JsonArray();
        if (AccessTools.Property(typeof(GameSaves), "Saves")?.GetValue(null) is LookupCollection<GameSave> known)
        {
            foreach (GameSave save in known.AsSpan())
            {
                saves.Add(new JsonObject
                {
                    ["id"] = save.Id,
                    ["updated"] = save.LastUpdate.ToString("yyyy-MM-ddTHH:mm:ss"),
                });
            }
        }

        return new JsonObject { ["folder"] = GameSaves.SaveFolderPath, ["saves"] = saves };
    }

    [BridgeCommand(
        "game.save",
        "Saves the game under a name, overwriting a save of that name without asking.",
        Params = ["name:string! - save name"])]
    public static object Save(CommandContext context)
    {
        Flight();
        string name = context.RequireStr("name");
        long mark = ConsoleCapture.Mark();
        GameSaves.MakeUncompressedSave(name);
        GameSaves.Refresh();
        if (GameSaves.Find(name) is null)
        {
            string reason = string.Join(" | ", ConsoleCapture.Since(mark).TakeLast(3));
            throw new BridgeException(BridgeProtocol.Errors.Failed, $"The game did not write save '{name}'. {reason}");
        }

        return new JsonObject { ["saved"] = name, ["folder"] = Path.Combine(GameSaves.SaveFolderPath, name) };
    }

    [BridgeCommand(
        "game.load",
        "Loads a save game and waits until the simulation runs again. A save of another star system makes the game restart itself as a new process, which ends this connection: keep test saves in the system the game starts in.",
        Params = ["name:string! - save name (game.saves lists them)"])]
    public static IEnumerator<object?> Load(CommandContext context)
    {
        LoadedSystem();
        string name = context.RequireStr("name");
        GameSaves.Refresh();
        if (GameSaves.Find(name) is null)
        {
            throw new BridgeException(BridgeProtocol.Errors.InvalidParams, $"There is no save '{name}'. game.saves lists them.");
        }

        Placement.ReleaseAll();
        GameSaves.LoadSaveGame(name);
        for (int frame = 0; frame < 5; frame++)
        {
            yield return null;
        }

        while (!Program.IsLoaded || Universe.CurrentSystem is null)
        {
            yield return null;
        }

        context.Result = new JsonObject
        {
            ["loaded"] = name,
            ["system"] = Universe.CurrentSystem?.Id,
            ["controlledVehicle"] = Program.ControlledVehicle?.Id,
            ["vehicles"] = Vehicles().Count,
            ["simTime"] = N(Universe.GetElapsedSeconds()),
        };
    }

    [BridgeCommand("game.bodies", "The celestial bodies of the loaded system, with the sizes a placement needs and the point on each where the star is overhead right now ('subsolar'): place a vehicle near that longitude for daylight, 180 degrees from it for night.")]
    public static object Bodies(CommandContext context)
    {
        var bodies = new JsonArray();
        foreach (Astronomical item in LoadedSystem().All.AsSpan())
        {
            if (item is not Celestial body)
            {
                continue;
            }

            PhysicalAtmosphere? atmosphere = body.GetPhysicalAtmosphere();
            JsonObject? subsolar = null;
            if (SunDirection(body) is { } sun)
            {
                double3 lla = ((IParentBody)body).GetLlaFromCcf((sun.DirectionCci * body.MeanRadius).Transform(body.GetCci2Ccf()));
                subsolar = new JsonObject { ["latitude"] = N(lla.X, 2), ["longitude"] = N(lla.Y, 2), ["star"] = sun.Star.Id };
            }

            bodies.Add(new JsonObject
            {
                ["id"] = body.Id,
                ["type"] = body.GetType().Name,
                ["parent"] = body.Parent?.Id,
                ["meanRadius"] = N(body.MeanRadius, 0),
                ["mass"] = JsonUtil.Number(body.Mass),
                ["sphereOfInfluence"] = N(body.SphereOfInfluence, 0),
                ["atmosphereHeight"] = atmosphere is null ? null : N(atmosphere.Height, 0),
                ["seaLevelPressure"] = atmosphere is null ? null : N(atmosphere.SeaLevelPressure, 1),
                ["locations"] = body.BodyTemplate?.Locations?.Count ?? 0,
                ["subsolar"] = subsolar,
            });
        }

        return new JsonObject { ["system"] = LoadedSystem().Id, ["home"] = LoadedSystem().HomeBody?.Id, ["bodies"] = bodies };
    }

    [BridgeCommand(
        "game.locations",
        "The named surface locations of a body: launch pads, cities, landmarks. Usable as 'site' in vehicle.spawn and vehicle.land.",
        Params = ["body:string - celestial id (default: the home body)", "launchPads:bool - only launch pads (default false)"])]
    public static object Locations(CommandContext context)
    {
        Celestial body = BodyFor(context, "body", LoadedSystem().HomeBody as Celestial);
        bool padsOnly = context.Flag("launchPads", false);
        var locations = new JsonArray();
        foreach (LocationReference location in body.BodyTemplate?.Locations ?? [])
        {
            bool pad = location is LandmarkReference { IsLaunchPad: true };
            if (padsOnly && !pad)
            {
                continue;
            }

            locations.Add(new JsonObject
            {
                ["site"] = location.Key,
                ["kind"] = location.Class,
                ["launchPad"] = pad,
                ["latitude"] = N(location.Latitude.ToDegrees(), 5),
                ["longitude"] = N(location.Longitude.ToDegrees(), 5),
            });
        }

        return new JsonObject { ["body"] = body.Id, ["locations"] = locations };
    }

    [BridgeCommand(
        "console.run",
        "Runs a line in the game's own terminal (the in-game console) and returns what it printed. Several commands can be separated with ';'. Most commands that change the simulation only queue the change, so their effect and some of their output arrive a frame later: 'frames' waits for that.",
        Params =
        [
            "command:string! - the terminal line, e.g. \"simspeed 0\" (console.commands lists what exists)",
            "frames:int - frames to wait for late output before replying (default 2)",
        ])]
    public static IEnumerator<object?> ConsoleRun(CommandContext context)
    {
        string command = context.RequireStr("command");
        int frames = Math.Clamp(context.Int("frames", 2), 0, 600);
        long mark = ConsoleCapture.Mark();
        bool accepted = Program.TerminalInterface.Execute(command);
        for (int frame = 0; frame < frames; frame++)
        {
            yield return null;
        }

        List<string> output = ConsoleCapture.Since(mark);
        bool unknown = output.Exists(line => line.Contains("unknown command", StringComparison.OrdinalIgnoreCase));
        context.Result = new JsonObject
        {
            ["ok"] = accepted && !unknown,
            ["captured"] = GameHooks.Console,
            ["output"] = new JsonArray(output.Select(line => (JsonNode?)line).ToArray()),
        };
    }

    [BridgeCommand(
        "console.tail",
        "The most recent lines of the in-game console: the game's log messages and terminal output.",
        Params = ["lines:int - how many (default 40)", "contains:string - only lines containing this text"])]
    public static object ConsoleTail(CommandContext context)
    {
        int count = Math.Clamp(context.Int("lines", 40), 1, 4000);
        string? filter = context.Str("contains");
        IEnumerable<string> lines = string.IsNullOrEmpty(filter)
            ? ConsoleCapture.Tail(count)
            : ConsoleCapture.Tail(4000).Where(line => line.Contains(filter, StringComparison.OrdinalIgnoreCase)).TakeLast(count);
        return new JsonObject
        {
            ["captured"] = GameHooks.Console,
            ["lines"] = new JsonArray(lines.Select(line => (JsonNode?)line).ToArray()),
        };
    }

    [BridgeCommand(
        "console.commands",
        "The commands the game's terminal knows, with their arguments and descriptions.",
        Params = ["contains:string - only commands whose name or description contains this text"],
        MainThread = true)]
    public static object ConsoleCommands(CommandContext context)
    {
        string? filter = context.Str("contains");
        TerminalInterface terminal = Program.TerminalInterface;
        var found = new SortedDictionary<string, Command>(StringComparer.Ordinal);

        if (AccessTools.Field(typeof(TerminalInterface), "StaticCommandLibrary")?.GetValue(terminal) is Dictionary<string, Command> fixedCommands)
        {
            foreach ((string name, Command command) in fixedCommands)
            {
                found[name] = command;
            }
        }

        if (AccessTools.Field(typeof(TerminalInterface), "CommandLibrary")?.GetValue(terminal) is IDictionary perObject)
        {
            foreach (object? library in perObject.Values)
            {
                if (library is Dictionary<string, Command> commands)
                {
                    foreach ((string name, Command command) in commands)
                    {
                        found[name] = command;
                    }
                }
            }
        }

        var list = new JsonArray();
        foreach ((string name, Command command) in found)
        {
            if (!string.IsNullOrEmpty(filter) &&
                !name.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                !(command.Description ?? string.Empty).Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var arguments = new JsonArray();
            foreach (ArgDefinition argument in command.GetDefinitions)
            {
                arguments.Add($"{argument.Name}:{argument.Type.Name.ToLowerInvariant()}{(argument.HasDefault ? "?" : string.Empty)}");
            }

            list.Add(new JsonObject { ["name"] = name, ["args"] = arguments, ["description"] = command.Description });
        }

        return new JsonObject { ["count"] = list.Count, ["commands"] = list };
    }

    [BridgeCommand("time.get", "The simulation clock: time, speed and whether it is paused.")]
    public static object TimeGet(CommandContext context)
    {
        LoadedSystem();
        return Clock();
    }

    [BridgeCommand(
        "time.set",
        "Sets the simulation speed. 0 pauses, 1 is real time; larger values warp. Stops an automatic warp that is under way.",
        Params = ["speed:number! - multiple of real time"])]
    public static object TimeSet(CommandContext context)
    {
        Flight();
        double speed = context.RequireNum("speed");
        if (!double.IsFinite(speed) || speed < 0.0)
        {
            throw CommandContext.Invalid("speed", "zero or more");
        }

        SetSpeed(speed);
        return Clock();
    }

    [BridgeCommand(
        "time.advance",
        "Lets the simulation run until its clock has advanced by a number of seconds, then puts the speed back to what it was (so: paused before, paused after). The way to step a paused scene forward by a known amount.",
        Params =
        [
            "seconds:number! - simulation seconds to advance",
            "speed:number - speed to run at meanwhile (default 1)",
        ])]
    public static IEnumerator<object?> TimeAdvance(CommandContext context)
    {
        Flight();
        double seconds = context.RequireNum("seconds");
        double speed = context.Num("speed", 1.0);
        if (!(seconds > 0.0) || !(speed > 0.0) || !double.IsFinite(seconds) || !double.IsFinite(speed))
        {
            throw new BridgeException(BridgeProtocol.Errors.InvalidParams, "'seconds' and 'speed' must be more than zero.");
        }

        double before = Universe.GetSimulationSpeed();
        double start = Universe.GetElapsedSeconds();
        int frames = 0;
        SetSpeed(speed);
        try
        {
            while (Universe.GetElapsedSeconds() - start < seconds)
            {
                frames++;
                yield return null;
            }
        }
        finally
        {
            SetSpeed(before);
        }

        JsonObject clock = Clock();
        clock["advanced"] = N(Universe.GetElapsedSeconds() - start, 4);
        clock["frames"] = frames;
        context.Result = clock;
    }

    [BridgeCommand(
        "ui.set",
        "Shows or hides the game's whole interface (menus, gauges, orbit lines), as the F2 key does.",
        Params = ["visible:bool! - true shows it"])]
    public static object UiSet(CommandContext context)
    {
        Program.DrawUI = context.Flag("visible", true);
        return new JsonObject { ["uiVisible"] = Program.DrawUI };
    }

    [BridgeCommand(
        "ui.popups",
        "The popups that are open. An open popup stops the simulation until it is answered.",
        Params = ["close:bool - close them all (default false)"])]
    public static object UiPopups(CommandContext context)
    {
        JsonArray names = PopupNames();
        int closed = 0;
        if (context.Flag("close", false))
        {
            foreach (Popup popup in OpenPopups())
            {
                popup.Active = false;
                closed++;
            }
        }

        return new JsonObject { ["open"] = names, ["closed"] = closed };
    }

    [BridgeCommand(
        "ui.pointer",
        "Moves the interface's pointer and presses or releases a mouse button, as events to the game's ImGui only, so "
        + "a menu or a window can be worked with nobody at the mouse. The 3D scene does not see them. A real mouse "
        + "moving over the window takes the pointer back; one resting anywhere does not. The reply's 'held' says "
        + "whether the game takes the pointer to be over its window, sending no position of its own.",
        Params =
        [
            "x:number - pixels from the left edge of the window (with y)",
            "y:number - pixels from the top edge of the window (with x)",
            "button:int - 0 left (default), 1 right, 2 middle",
            "down:bool - press (true) or release (false) the button",
            "click:bool - press the button and release it on the next frame",
            "doubleClick:bool - press and release it twice, one change a frame, which ImGui takes as a double-click",
            "wheel:number - turn the mouse wheel by this many notches: positive scrolls up, negative down",
        ])]
    public static object UiPointer(CommandContext context)
    {
        bool move = context.Has("x") || context.Has("y");
        bool click = context.Flag("click", false);
        bool doubleClick = context.Flag("doubleClick", false);
        if ((click ? 1 : 0) + (doubleClick ? 1 : 0) + (context.Has("down") ? 1 : 0) > 1)
        {
            throw new BridgeException(BridgeProtocol.Errors.InvalidParams, "Give one of 'down', 'click' and 'doubleClick'.");
        }

        bool wheel = context.Has("wheel");
        if (!move && !click && !doubleClick && !wheel && !context.Has("down"))
        {
            throw new BridgeException(BridgeProtocol.Errors.InvalidParams, "Give a position ('x' and 'y'), 'down', 'click', 'doubleClick' or 'wheel'.");
        }

        int button = context.Int("button", 0);
        if (button is < 0 or > 4)
        {
            throw CommandContext.Invalid("button", "0 to 4");
        }

        // The window's place on the desktop, which is what ImGui counts from when it draws into more than one OS
        // window; the game's own input backend adds it the same way.
        ImGuiIOPtr io = ImGui.GetIO();
        GlfwWindow window = Program.GetWindow();
        bool desktop = (io.ConfigFlags & ImGuiConfigFlags.ViewportsEnable) != 0;
        float originX = desktop ? window.X : 0f;
        float originY = desktop ? window.Y : 0f;
        if (move)
        {
            float x = (float)context.RequireNum("x");
            float y = (float)context.RequireNum("y");
            if (!float.IsFinite(x) || !float.IsFinite(y))
            {
                throw CommandContext.Invalid("x", "a finite number, like 'y'");
            }

            io.AddMousePosEvent(originX + x, originY + y);
            HoldPointer(window);
        }

        // ImGui takes one change of a button per frame from its queue, so the release of a click lands a frame
        // after the press, as a hand's would.
        if (click || doubleClick)
        {
            io.AddMouseButtonEvent(button, down: true);
            io.AddMouseButtonEvent(button, down: false);
        }

        if (wheel)
        {
            float notches = (float)context.RequireNum("wheel");
            if (!float.IsFinite(notches) || Math.Abs(notches) > 100f)
            {
                throw CommandContext.Invalid("wheel", "a number of notches from -100 to 100");
            }

            io.AddMouseWheelEvent(0f, notches);
        }

        // Four frames apart at most, well inside ImGui's double-click time (0.3 s) at any usable frame rate.
        if (doubleClick)
        {
            io.AddMouseButtonEvent(button, down: true);
            io.AddMouseButtonEvent(button, down: false);
        }
        else if (context.Has("down"))
        {
            io.AddMouseButtonEvent(button, context.Flag("down", false));
        }

        // What ImGui had at the start of this frame: the events above are applied when the next one begins.
        return new JsonObject
        {
            ["pointer"] = new JsonArray(N(io.MousePos.X - originX, 1), N(io.MousePos.Y - originY, 1)),
            ["overInterface"] = io.WantCaptureMouse,
            ["held"] = PointerHeld(window),
        };
    }

    // The game's ImGui backend keeps the window the real cursor is in (a weak reference set by a cursor-enter event
    // and cleared by a cursor-leave). While its window has the focus and that is empty, it sends the real cursor's
    // position every frame, which would undo every move of ui.pointer a frame later. A cursor that rests where the
    // window opened, or anywhere outside it, never sends the enter. So a move of ui.pointer sets it to the game's
    // window, as a hand moving in would: then only the real mouse's own events (a move over the window, an enter, a
    // leave) take the pointer back. Null where this game build has no such field.
    private static readonly FieldInfo? MouseWindowField =
        typeof(ImGuiBackendGlfwImpl).GetField("_mouseWindow", BindingFlags.Instance | BindingFlags.NonPublic);

    private static void HoldPointer(GlfwWindow window)
    {
        if (MouseWindowField?.GetValue(ImGuiBackend.Glfw) is WeakReference<GlfwWindow?> mouseWindow)
        {
            mouseWindow.SetTarget(window);
        }
    }

    // Whether the backend takes the cursor to be over the game's window, so that it sends no position of its own.
    private static bool PointerHeld(GlfwWindow window) =>
        MouseWindowField?.GetValue(ImGuiBackend.Glfw) is WeakReference<GlfwWindow?> mouseWindow
        && mouseWindow.TryGetTarget(out GlfwWindow? target) && ReferenceEquals(target, window);

    [BridgeCommand(
        "ui.keys",
        "Types characters and presses a key, as events to the game's ImGui only, for a text field that is open: a "
        + "value double-clicked in a window (ui.pointer doubleClick), a text box clicked into. The characters are "
        + "typed first, then the key is pressed and released; ImGui takes one change of a key a frame, so give the "
        + "events a few frames (bridge.wait) before reading the result. A real keyboard is not involved.",
        Params =
        [
            "text:string - characters to type",
            "key:string - a key to press and release after the text, by its ImGuiKey name: Enter, Escape, Tab, Backspace, Delete, ...",
        ])]
    public static object UiKeys(CommandContext context)
    {
        string? text = context.Str("text");
        string? keyName = context.Str("key");
        if (string.IsNullOrEmpty(text) && string.IsNullOrEmpty(keyName))
        {
            throw new BridgeException(BridgeProtocol.Errors.InvalidParams, "Give 'text', 'key' or both.");
        }

        ImGuiKey key = ImGuiKey.None;
        if (!string.IsNullOrEmpty(keyName)
            && (!Enum.TryParse(keyName, ignoreCase: true, out key) || key == ImGuiKey.None || !Enum.IsDefined(key)))
        {
            throw CommandContext.Invalid("key", "an ImGuiKey name, such as Enter, Escape, Tab or Backspace");
        }

        ImGuiIOPtr io = ImGui.GetIO();
        bool editing = io.WantTextInput;
        int typed = 0;
        if (!string.IsNullOrEmpty(text))
        {
            foreach (char c in text)
            {
                io.AddInputCharacter(c);
                typed++;
            }
        }

        if (key != ImGuiKey.None)
        {
            io.AddKeyEvent(key, down: true);
            io.AddKeyEvent(key, down: false);
        }

        // What ImGui had at the start of this frame: whether a text field was taking keys.
        return new JsonObject
        {
            ["typed"] = typed,
            ["key"] = key == ImGuiKey.None ? null : key.ToString(),
            ["textFieldOpen"] = editing,
        };
    }

    internal static void SetSpeed(double speed)
    {
        if (Universe.IsAutoWarpActive)
        {
            Universe.AutoWarpStop(resetSimulationSpeed: false);
        }

        Universe.SetSimulationSpeed(speed, alert: false);
    }

    private static JsonObject Clock() => new()
    {
        ["simTime"] = N(Universe.GetElapsedSeconds(), 4),
        ["speed"] = JsonUtil.Number(Universe.GetSimulationSpeed()),
        ["paused"] = Universe.IsPaused(),
        ["autoWarp"] = Universe.IsAutoWarpActive,
        ["playerTime"] = N(Program.GetPlayerTime()),
    };

    private static List<Popup> OpenPopups()
    {
        FieldInfo? field = AccessTools.Field(typeof(Popup), "Popups");
        return field?.GetValue(null) is List<Popup> popups ? [.. popups.Where(popup => popup.Active)] : [];
    }

    private static JsonArray PopupNames() => new(OpenPopups().Select(popup => (JsonNode?)popup.GetType().Name).ToArray());
}
