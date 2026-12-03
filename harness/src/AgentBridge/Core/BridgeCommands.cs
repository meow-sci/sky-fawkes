using System.Reflection;
using System.Text.Json.Nodes;
using KsaAgent.Protocol;

namespace AgentBridge.Core;

/// <summary>Commands about the bridge itself, plus the generic reflection commands. None of them knows the game.</summary>
internal static class BridgeCommands
{
    /// <summary>Set by the mod's entry point; the commands here need them.</summary>
    internal static CommandRegistry? Registry;
    internal static Dispatcher? Dispatcher;

    /// <summary>
    /// Supplies the game half of <c>bridge.status</c>. It is called from connection threads, so it must only read
    /// state that is safe to read from any thread (the game layer publishes an immutable snapshot each frame).
    /// </summary>
    internal static Func<JsonObject?>? GameStatus;

    /// <summary>Scans newly loaded assemblies for commands contributed by other mods.</summary>
    internal static Func<int>? Rescan;

    /// <summary>The frame-rate caps; absent in hosts that have no frame loop to pace.</summary>
    internal static FramePacer? Pacer;

    internal static string BridgeVersion =>
        typeof(BridgeCommands).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ??
        typeof(BridgeCommands).Assembly.GetName().Version?.ToString() ?? "0";

    [BridgeCommand("bridge.ping", "Answers at once from the connection thread; proves the bridge is reachable.", MainThread = false)]
    private static object Ping(CommandContext context) => new JsonObject { ["pong"] = true, ["utc"] = BridgeEndpoint.Timestamp(DateTime.UtcNow) };

    [BridgeCommand("bridge.status", "Bridge and game state, answered without the game's main thread (works while loading or hung).", MainThread = false)]
    private static object Status(CommandContext context)
    {
        Dispatcher dispatcher = Dispatcher!;
        double idle = dispatcher.IdleMilliseconds;
        return new JsonObject
        {
            ["bridgeVersion"] = BridgeVersion,
            ["protocol"] = BridgeProtocol.Version,
            ["pid"] = Environment.ProcessId,
            ["commands"] = Registry!.Count,
            ["frame"] = dispatcher.Frame,
            // The main thread runs commands once per frame; a large value means it is loading, blocked or hung.
            ["mainThreadIdleMs"] = idle < 0 ? null : Math.Round(idle, 1),
            ["mainThreadRunning"] = idle is >= 0 and < 2000,
            ["queued"] = dispatcher.Queued,
            ["pacing"] = Pacer?.Status(),
            ["game"] = GameStatus?.Invoke(),
        };
    }

    [BridgeCommand(
        "bridge.pacing",
        "Reads or changes the bridge's frame-rate caps, which keep GPU load down: 'fps' applies while commands run, 'idleFps' once no command has run for 'idleAfterSeconds'. 0 removes a cap. Below the game's minimum frame rate (30) the simulation runs slower than real time.",
        MainThread = false,
        Params =
        [
            "fps:number - cap while commands run; 0 = uncapped",
            "idleFps:number - cap while idle; 0 = same as fps",
            "idleAfterSeconds:number - seconds without a command before the idle cap applies",
        ])]
    private static object Pacing(CommandContext context)
    {
        FramePacer pacer = Pacer ?? throw new BridgeException(BridgeProtocol.Errors.Failed, "This host has no frame pacing.");
        if (context.NumOrNull("fps") is { } fps)
        {
            pacer.ActiveFps = fps;
        }

        if (context.NumOrNull("idleFps") is { } idleFps)
        {
            pacer.IdleFps = idleFps;
        }

        if (context.NumOrNull("idleAfterSeconds") is { } idleAfter)
        {
            pacer.IdleAfterSeconds = idleAfter;
        }

        return pacer.Status();
    }

    [BridgeCommand("bridge.commands", "Lists the commands, optionally those whose name starts with a prefix.", MainThread = false,
        Params = ["prefix:string - only commands whose name starts with this, e.g. 'vehicle.'"])]
    private static object Commands(CommandContext context)
    {
        string? prefix = context.Str("prefix");
        var list = new JsonArray();
        foreach (CommandInfo info in Registry!.All())
        {
            if (prefix is not null && !info.Name.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            list.Add(new JsonObject
            {
                ["name"] = info.Name,
                ["summary"] = info.Summary,
                ["params"] = new JsonArray([.. info.Params.Select(p => (JsonNode?)JsonValue.Create(p))]),
                ["mainThread"] = info.MainThread,
                ["source"] = info.Source,
            });
        }

        return new JsonObject { ["commands"] = list };
    }

    [BridgeCommand("bridge.log", "The bridge's most recent log lines.", MainThread = false,
        Params = ["lines:integer - how many, newest last (default 100)"])]
    private static object Log(CommandContext context) =>
        new JsonObject { ["lines"] = new JsonArray([.. BridgeLog.Recent(context.Int("lines", 100)).Select(l => (JsonNode?)JsonValue.Create(l))]) };

    [BridgeCommand("bridge.rescan", "Looks again for commands contributed by other mods (they are scanned once when all mods have loaded).")]
    private static object RescanExtensions(CommandContext context) =>
        new JsonObject { ["added"] = Rescan?.Invoke() ?? 0, ["commands"] = Registry!.Count };

    [BridgeCommand("bridge.wait", "Waits for a number of frames and/or seconds of real time, then answers. With neither, waits one frame.",
        Params = ["frames:integer - frames to let pass", "seconds:number - real seconds to let pass"])]
    private static IEnumerator<object?> Wait(CommandContext context)
    {
        int frames = context.Int("frames", 0);
        double seconds = context.Num("seconds", 0.0);
        if (frames <= 0 && seconds <= 0.0)
        {
            frames = 1;
        }

        long first = Dispatcher!.Frame;
        while (Dispatcher.Frame - first < frames || context.Elapsed < seconds)
        {
            yield return null;
        }

        context.Result = new JsonObject { ["frames"] = Dispatcher.Frame - first, ["seconds"] = Math.Round(context.Elapsed, 3) };
    }

    [BridgeCommand(
        "bridge.frameTimes",
        "Measures frame times over a number of frames: mean, median, 95th percentile, minimum and maximum in milliseconds, and frames per second. With 'uncapped' the bridge's frame cap is lifted while it measures, so the numbers are the game's own (still limited by vertical sync when that is on). Compare two runs, with something switched on and off, to see what it costs.",
        Params =
        [
            "frames:integer - frames to measure (default 120, at most 20000)",
            "uncapped:bool - lift the bridge's frame cap for the duration (default false)",
        ])]
    private static IEnumerator<object?> FrameTimes(CommandContext context)
    {
        int frames = context.Int("frames", 120);
        if (frames is < 2 or > 20_000)
        {
            throw CommandContext.Invalid("frames", "between 2 and 20000");
        }

        bool uncapped = context.Flag("uncapped", false);
        FramePacer? pacer = Pacer;
        double cap = pacer?.ActiveFps ?? 0.0;
        if (uncapped && pacer is not null)
        {
            pacer.ActiveFps = 0.0;
        }

        try
        {
            // The first frame after a change of cap still carries the old spacing.
            yield return null;
            yield return null;
            double[] times = new double[frames];
            long previous = System.Diagnostics.Stopwatch.GetTimestamp();
            for (int i = 0; i < frames; i++)
            {
                yield return null;
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                times[i] = System.Diagnostics.Stopwatch.GetElapsedTime(previous, now).TotalMilliseconds;
                previous = now;
            }

            double total = times.Sum();
            Array.Sort(times);
            context.Result = new JsonObject
            {
                ["frames"] = frames,
                ["seconds"] = Math.Round(total / 1000.0, 3),
                ["fps"] = Math.Round(frames * 1000.0 / Math.Max(total, 1e-6), 1),
                ["ms"] = new JsonObject
                {
                    ["mean"] = Math.Round(total / frames, 3),
                    ["median"] = Math.Round(times[frames / 2], 3),
                    ["p95"] = Math.Round(times[Math.Min(frames - 1, (int)Math.Ceiling(frames * 0.95) - 1)], 3),
                    ["min"] = Math.Round(times[0], 3),
                    ["max"] = Math.Round(times[frames - 1], 3),
                },
                ["uncapped"] = uncapped || cap <= 0.0,
                ["capFps"] = uncapped ? 0.0 : cap,
            };
        }
        finally
        {
            if (uncapped && pacer is not null)
            {
                pacer.ActiveFps = cap;
            }
        }
    }

    [BridgeCommand("reflect.get", "Reads any value in the game process by path (type name, then members, indices and calls).",
        Params =
        [
            "path:string! - e.g. KSA.Program.ControlledVehicle.Id, Some.Type.List[0].Method(1, \"text\")",
            "depth:integer - levels of fields and properties to expand for objects (default 1)",
            "limit:integer - most items of a list or dictionary to return (default 40)",
        ])]
    private static object? Get(CommandContext context)
    {
        object? value = Reflector.Evaluate(context.RequireStr("path"));
        return new JsonObject
        {
            ["type"] = value is null ? null : Reflector.TypeName(value.GetType()),
            ["value"] = Reflector.Describe(value, context.Int("depth", 1), context.Int("limit", 40)),
        };
    }

    [BridgeCommand("reflect.set", "Assigns a JSON value to the field, property or list item at a path.",
        Params =
        [
            "path:string! - must end in a field, property or [index]",
            "value:any! - JSON for the new value; enums by name; a string starting with @ is a path to pass by reference",
        ])]
    private static object? Set(CommandContext context)
    {
        if (!context.Params.ContainsKey("value"))
        {
            throw new BridgeException(BridgeProtocol.Errors.InvalidParams, "'value' is required (it may be null).");
        }

        object? now = Reflector.Assign(context.RequireStr("path"), context.Node("value")?.DeepClone());
        return new JsonObject { ["value"] = Reflector.Describe(now, 1, 40) };
    }

    [BridgeCommand("reflect.call", "Calls a method on the type or value at a path.",
        Params =
        [
            "path:string! - a type (for a static method) or a value",
            "method:string! - method name; the overload is chosen by the arguments",
            "args:array - JSON arguments; a string starting with @ is a path to pass by reference",
            "depth:integer - levels to expand in the returned value (default 1)",
        ])]
    private static object? Call(CommandContext context)
    {
        JsonArray arguments = context.Node("args") switch
        {
            null => [],
            JsonArray array => array,
            _ => throw CommandContext.Invalid("args", "an array"),
        };
        object? value = Reflector.Call(context.RequireStr("path"), context.RequireStr("method"), arguments);
        return new JsonObject
        {
            ["type"] = value is null ? null : Reflector.TypeName(value.GetType()),
            ["value"] = Reflector.Describe(value, context.Int("depth", 1), context.Int("limit", 40)),
        };
    }

    [BridgeCommand("reflect.members", "Lists the fields, properties and methods of the type (or of the value's type) at a path.",
        Params =
        [
            "path:string! - a type name or a path to a value",
            "filter:string - only members whose name contains this",
            "declaredOnly:boolean - leave out inherited members (default false)",
        ])]
    private static object Members(CommandContext context) =>
        Reflector.Members(context.RequireStr("path"), context.Str("filter"), context.Flag("declaredOnly", false));

    [BridgeCommand("reflect.types", "Finds loaded types whose full name contains some text.",
        Params = ["text:string! - part of a type name, any case", "limit:integer - most results (default 40)"])]
    private static object Types(CommandContext context) =>
        new JsonObject { ["types"] = new JsonArray([.. Reflector.FindTypes(context.RequireStr("text"), context.Int("limit", 40)).Select(t => (JsonNode?)JsonValue.Create(t))]) };
}
