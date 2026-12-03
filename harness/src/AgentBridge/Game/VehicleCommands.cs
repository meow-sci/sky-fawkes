using System.Text.Json.Nodes;
using AgentBridge.Core;
using Brutal.Numerics;
using HarmonyLib;
using KSA;
using KsaAgent.Protocol;
using static AgentBridge.Game.GameAccess;

namespace AgentBridge.Game;

/// <summary>Vehicles: what exists, what it is doing, and putting one where a test needs it.</summary>
internal static class VehicleCommands
{
    private const string IdParam = "id:string - vehicle id; the controlled vehicle when absent";

    [BridgeCommand("vehicle.list", "Every vehicle in the loaded system, one short row each.")]
    public static object List(CommandContext context)
    {
        var rows = new JsonArray();
        foreach (Vehicle vehicle in Vehicles())
        {
            JsonObject row = Telemetry.Summary(vehicle);
            row["held"] = Placement.HoldKind(vehicle);
            rows.Add(row);
        }

        return new JsonObject { ["controlled"] = Program.ControlledVehicle?.Id, ["vehicles"] = rows };
    }

    [BridgeCommand(
        "vehicle.info",
        "Full telemetry of one vehicle: position over its body, speeds, heading and flight path angle, the air (pressure, density, temperature, Mach, dynamic pressure), attitude, orbit, mass and loads. Angles in degrees, everything else SI.",
        Params = [IdParam])]
    public static object Info(CommandContext context)
    {
        Vehicle vehicle = VehicleFor(context);
        JsonObject info = Telemetry.Describe(vehicle);
        info["held"] = Placement.HoldKind(vehicle);
        return info;
    }

    [BridgeCommand(
        "vehicle.control",
        "Makes a vehicle the controlled one and points the main camera at it.",
        Params = ["id:string! - vehicle id", "follow:bool - also make the cameras follow it (default true)"])]
    public static object Control(CommandContext context)
    {
        Flight();
        Vehicle vehicle = FindVehicle(context.RequireStr("id"))
            ?? throw new BridgeException(BridgeProtocol.Errors.InvalidParams, $"There is no vehicle '{context.Str("id")}'.");
        Program.ControlledVehicle = vehicle;
        if (context.Flag("follow", true))
        {
            Program.MainViewport.MapCamera.SetFollow(vehicle, tidalLocking: false, changeControl: false, alert: false);
            Program.MainViewport.BaseCamera.SetFollow(vehicle, tidalLocking: false, changeControl: false, alert: false);
        }

        return Telemetry.Summary(vehicle);
    }

    [BridgeCommand(
        "vehicle.destroy",
        "Removes a vehicle from the game (no explosion, no recovery).",
        Params = ["id:string! - vehicle id"])]
    public static IEnumerator<object?> Destroy(CommandContext context)
    {
        Flight();
        string id = context.RequireStr("id");
        Vehicle vehicle = FindVehicle(id)
            ?? throw new BridgeException(BridgeProtocol.Errors.InvalidParams, $"There is no vehicle '{id}'.");
        Placement.Release(vehicle);
        InputEvents.VehicleDestroyBuffer.Add(new InputEvents.VehicleDestroyData { Vehicle = vehicle, Recovered = false });

        // The game applies its queue at the start of the next frame, just before commands run again.
        yield return null;
        context.Result = new JsonObject { ["destroyed"] = FindVehicle(id) is null, ["controlled"] = Program.ControlledVehicle?.Id };
    }

    [BridgeCommand(
        "vehicle.place",
        "Teleports a vehicle to a point over a body with a given velocity and attitude, e.g. an atmospheric entry state. Returns the telemetry read back right after. With hold \"state\" the vehicle is put back in that state every frame until vehicle.release, so one flight condition can be watched for as long as needed (nothing about the flight evolves: it does not slow down or heat up further). With hold \"attitude\" it flies on from the state for real and only its pointing is kept, relative to its changing velocity.",
        Params =
        [
            IdParam,
            "body:string - celestial id; the vehicle's current parent when absent",
            "latitude:number - degrees; current latitude when absent",
            "longitude:number - degrees; current longitude when absent",
            "localSolarTime:number - instead of longitude: hours 0-24 of local solar time at the point right now (12 noon, 0 midnight, 6 sunrise side, 18 sunset side), which fixes the lighting of a picture",
            "altitude:number! - metres above the body's mean radius",
            "aboveTerrain:bool - altitude is above the terrain under the point instead (default false)",
            "speed:number - m/s (default 0)",
            "heading:number - direction of travel, degrees clockwise from north (default 90, east)",
            "flightPathAngle:number - degrees above the horizon; negative descends (default 0)",
            "velocityEnu:number[3] - velocity as [east, north, up] m/s, instead of speed/heading/flightPathAngle",
            "velocityFrame:string - \"surface\" (default; relative to the rotating surface, i.e. the air) or \"inertial\"",
            "attitude:string - nose direction: prograde (default), retrograde, up, down (relative to the air velocity and local vertical), explicit (use forwardEnu/upEnu) or keep",
            "yaw:number - degrees added to the attitude, nose right",
            "pitch:number - degrees added to the attitude, nose up; with prograde this is the angle of attack",
            "roll:number - degrees added to the attitude, right side down",
            "forwardEnu:number[3] - nose direction as [east, north, up]",
            "upEnu:number[3] - direction of the vehicle's top as [east, north, up] (default straight up)",
            "bodyRates:number[3] - angular velocity in body axes, rad/s (default 0)",
            "hold:string - \"state\" (or true): re-apply the whole state every frame; \"attitude\": fly on, keeping only the attitude; \"none\" (or false, the default)",
        ])]
    public static object Place(CommandContext context)
    {
        Vehicle vehicle = VehicleFor(context);
        RequireSimPoint();
        PlacementSpec spec = PlacementSpec.Parse(context, vehicle);
        UniverseTime time = Universe.GetElapsedTime();
        PlacedState state = spec.Resolve(time);
        Placement.Apply(vehicle, spec.Body, in state, time);

        string? hold = HoldMode(context);
        if (hold == Placement.StateHold)
        {
            Placement.Hold(vehicle, spec);
        }
        else if (hold == Placement.AttitudeHold)
        {
            if (spec.Attitude.Mode == "keep")
            {
                throw new BridgeException(BridgeProtocol.Errors.InvalidParams, "hold \"attitude\" needs an attitude other than \"keep\".");
            }

            Placement.HoldAttitude(vehicle, spec.Attitude);
        }
        else
        {
            Placement.Release(vehicle);
        }

        return new JsonObject
        {
            ["requested"] = spec.ToJson(),
            ["held"] = hold,
            ["vehicle"] = Telemetry.Describe(vehicle),
        };
    }

    [BridgeCommand(
        "vehicle.release",
        "Ends a hold started by vehicle.place or vehicle.setAttitude; the vehicle flies on from where it is.",
        Params = [IdParam, "all:bool - release every held vehicle"])]
    public static object Release(CommandContext context)
    {
        if (context.Flag("all", false))
        {
            int count = Placement.HeldCount;
            Placement.ReleaseAll();
            return new JsonObject { ["released"] = count };
        }

        Vehicle vehicle = VehicleFor(context);
        return new JsonObject { ["released"] = Placement.Release(vehicle) ? 1 : 0, ["id"] = vehicle.Id };
    }

    [BridgeCommand(
        "vehicle.setOrbit",
        "Puts a vehicle on an orbit given by its elements. Altitudes are above the body's mean radius; a periapsis inside the atmosphere gives an entry trajectory.",
        Params =
        [
            IdParam,
            "body:string - celestial id; the vehicle's current parent when absent",
            "periapsisAltitude:number! - metres",
            "apoapsisAltitude:number - metres; a circular orbit when neither this nor eccentricity is given",
            "eccentricity:number - instead of apoapsisAltitude",
            "inclination:number - degrees (default 0)",
            "longitudeOfAscendingNode:number - degrees (default 0)",
            "argumentOfPeriapsis:number - degrees (default 0)",
            "timeSincePeriapsis:number - seconds since the vehicle passed periapsis; negative is before it (default 0)",
        ])]
    public static object SetOrbit(CommandContext context)
    {
        Vehicle vehicle = VehicleFor(context);
        RequireSimPoint();
        Celestial body = BodyFor(context, "body", vehicle.Parent as Celestial);
        double periapsis = body.MeanRadius + context.RequireNum("periapsisAltitude");
        double eccentricity = context.Num("eccentricity", 0.0);
        if (context.NumOrNull("apoapsisAltitude") is { } apoapsisAltitude)
        {
            double apoapsis = body.MeanRadius + apoapsisAltitude;
            if (apoapsis < periapsis)
            {
                throw CommandContext.Invalid("apoapsisAltitude", "at least periapsisAltitude");
            }

            eccentricity = (apoapsis - periapsis) / (apoapsis + periapsis);
        }

        if (!(periapsis > 0.0) || !(eccentricity >= 0.0) || !double.IsFinite(eccentricity))
        {
            throw CommandContext.Invalid("periapsisAltitude", "above the body's centre, with an eccentricity of zero or more");
        }

        PlacementSpec.RequireInside(body, periapsis, "periapsisAltitude");
        if (eccentricity < 1.0)
        {
            PlacementSpec.RequireInside(body, periapsis * (1.0 + eccentricity) / (1.0 - eccentricity), "apoapsisAltitude");
        }

        UniverseTime now = Universe.GetElapsedTime();
        var elements = new OrbitData(
            now - context.Num("timeSincePeriapsis", 0.0),
            body.Mass,
            periapsis,
            eccentricity,
            Radians(context.Num("inclination", 0.0)),
            Radians(context.Num("longitudeOfAscendingNode", 0.0)),
            Radians(context.Num("argumentOfPeriapsis", 0.0)));
        Orbit orbit = Orbit.Create(body, elements, vehicle.Orbit.OrbitLineColor);
        Placement.Release(vehicle);
        Placement.Apply(vehicle, orbit, null, null);
        return Telemetry.Describe(vehicle);
    }

    [BridgeCommand(
        "vehicle.setAttitude",
        "Turns a vehicle without moving it. Same attitude parameters as vehicle.place. With 'hold' the attitude is re-applied every frame relative to where the vehicle then is and how it is then moving (\"retrograde\" follows the changing velocity), while the vehicle flies its real trajectory: use it to watch a whole entry without the vehicle tumbling. vehicle.release ends it.",
        Params =
        [
            IdParam,
            "hold:bool - keep the vehicle pointing this way every frame until vehicle.release (default false)",
            "attitude:string - prograde (default), retrograde, up, down, explicit",
            "yaw:number - degrees, nose right",
            "pitch:number - degrees, nose up",
            "roll:number - degrees, right side down",
            "forwardEnu:number[3] - nose direction as [east, north, up]",
            "upEnu:number[3] - direction of the vehicle's top as [east, north, up]",
            "bodyRates:number[3] - angular velocity in body axes, rad/s (default 0)",
        ])]
    public static object SetAttitude(CommandContext context)
    {
        Vehicle vehicle = VehicleFor(context);
        RequireSimPoint();
        AttitudeSpec attitude = AttitudeSpec.Parse(context);
        double3 rates = context.Vec3("bodyRates") is { } given ? ToDouble3(given) : double3.Zero;
        if (!Placement.ApplyAttitude(vehicle, attitude, rates))
        {
            throw CommandContext.Invalid("attitude", "something other than \"keep\"");
        }

        if (context.Flag("hold", false))
        {
            Placement.HoldAttitude(vehicle, attitude);
        }
        else if (Placement.HoldKind(vehicle) == Placement.AttitudeHold)
        {
            Placement.Release(vehicle);
        }

        return Telemetry.Describe(vehicle);
    }

    [BridgeCommand(
        "vehicle.land",
        "Stands a vehicle upright on the surface at a named site or a latitude and longitude, the way the game's own teleport does.",
        Params =
        [
            IdParam,
            "body:string - celestial id; the vehicle's current parent when absent",
            "site:string - a location of that body, e.g. a launch pad (game.locations lists them; default: the game's default launch site, when the body has it)",
            "latitude:number - degrees, with longitude, instead of site",
            "longitude:number - degrees",
        ])]
    public static IEnumerator<object?> Land(CommandContext context)
    {
        Vehicle vehicle = VehicleFor(context);
        Celestial body = BodyFor(context, "body", vehicle.Parent as Celestial);
        (double latitude, double longitude) = SurfacePoint(context, body, DefaultLaunchSite);
        Placement.Release(vehicle);
        vehicle.TeleportToLocation(body, latitude, longitude);

        // The game queues this one itself; it is applied at the start of the next frame.
        yield return null;
        yield return null;
        context.Result = Telemetry.Describe(vehicle);
    }

    [BridgeCommand(
        "vehicle.saves",
        "The vehicle designs the game can build, each a folder holding meta.toml and vehicle.xml. 'saved' ones live under <instance>/Vehicles and are what the game's \"Launch Existing Vehicle\" menu offers; 'default' ones ship with the game. vehicle.spawn launches either kind.",
        Params = ["refresh:bool - rescan <instance>/Vehicles first, to pick up folders copied in while the game runs (default false)"])]
    public static object Saves(CommandContext context)
    {
        LoadedSystem();
        if (context.Flag("refresh", false))
        {
            VehicleSaves.Refresh();
        }

        var saves = new JsonArray();
        foreach ((VehicleSave save, string source) in KnownSaves())
        {
            saves.Add(new JsonObject
            {
                ["id"] = save.Id,
                ["source"] = source,
                ["version"] = save.Version?.ToString(),
                ["updated"] = save.LastUpdate.ToString("yyyy-MM-ddTHH:mm:ss"),
                ["folder"] = (save as UncompressedVehicleSave)?.Directory?.FullName,
                ["folderName"] = (save as UncompressedVehicleSave)?.Directory?.Name,
            });
        }

        return new JsonObject
        {
            ["folder"] = Path.GetFullPath(VehicleSaves.SaveFolderPath),
            ["defaultFolder"] = Path.GetFullPath(DefaultVehicleSaves.SaveFolderPath),
            ["saves"] = saves,
        };
    }

    /// <summary>The player's saved vehicles first, then the ones that ship with the game.</summary>
    private static List<(VehicleSave Save, string Source)> KnownSaves()
    {
        var known = new List<(VehicleSave, string)>();
        foreach (VehicleSave save in VehicleSaves.AsSpan())
        {
            known.Add((save, "saved"));
        }

        // The shipped list is not public; without it only the player's saves are offered.
        if (AccessTools.Property(typeof(DefaultVehicleSaves), "Saves")?.GetValue(null) is LookupCollection<VehicleSave> shipped)
        {
            foreach (VehicleSave save in shipped.AsSpan())
            {
                known.Add((save, "default"));
            }
        }

        return known;
    }

    [BridgeCommand(
        "vehicle.spawn",
        "Launches a saved vehicle, as the game's \"Launch Existing Vehicle\" menu does: builds it from its vehicle.xml, stands it on the surface at a site, takes control of it and points the cameras at it. Uncrewed. Use vehicle.place or vehicle.setOrbit afterwards to put it somewhere else.",
        Params =
        [
            "save:string! - id of a vehicle design (vehicle.saves lists them); the name of its folder also works",
            "source:string - \"saved\" or \"default\" when both have a design with that id (default: saved wins)",
            "id:string - id for the new vehicle; the save's id when absent. A number is appended if it is taken.",
            "replace:bool - remove the vehicle that has this id first, so running the same steps again starts fresh instead of adding a second one (default false)",
            "clearSite:bool - remove vehicles standing on the site first; without it a site that is occupied is refused, because a vehicle built inside another breaks both apart (default false)",
            "body:string - celestial id (default: the system's home body)",
            "site:string - a location of that body (default: the game's default launch site)",
            "latitude:number - degrees, with longitude, instead of site",
            "longitude:number - degrees",
        ])]
    public static IEnumerator<object?> Spawn(CommandContext context)
    {
        CelestialSystem system = Flight();
        RequireSimPoint();
        string saveId = context.RequireStr("save");
        string? wantedSource = context.Str("source");
        if (wantedSource is not (null or "saved" or "default"))
        {
            throw CommandContext.Invalid("source", "\"saved\" or \"default\"");
        }

        VehicleSave? save = null;
        foreach ((VehicleSave candidate, string source) in KnownSaves())
        {
            if (string.Equals(candidate.Id, saveId, StringComparison.OrdinalIgnoreCase) && (wantedSource is null || wantedSource == source))
            {
                save = candidate;
                break;
            }
        }

        // The game names a design by 'name' in its meta.toml, which a renamed or copied folder no longer matches.
        if (save is null)
        {
            foreach ((VehicleSave candidate, string source) in KnownSaves())
            {
                if (candidate is UncompressedVehicleSave { Directory: { } folder } && string.Equals(folder.Name, saveId, StringComparison.OrdinalIgnoreCase)
                    && (wantedSource is null || wantedSource == source))
                {
                    save = candidate;
                    break;
                }
            }
        }

        if (save is null)
        {
            throw new BridgeException(BridgeProtocol.Errors.InvalidParams, $"There is no vehicle design '{saveId}'. vehicle.saves lists them (refresh:true rescans <instance>/Vehicles).");
        }

        Celestial body = BodyFor(context, "body", system.HomeBody as Celestial);
        (double latitude, double longitude) = SurfacePoint(context, body, DefaultLaunchSite);

        // Out of the way first: the one this replaces, then whatever stands where the new one goes.
        string wantedId = context.Str("id", save.Id)!;
        var removed = new JsonArray();
        var leaving = new List<Vehicle>();
        if (context.Flag("replace", false) && FindVehicle(wantedId) is { } previous)
        {
            leaving.Add(previous);
        }

        List<Vehicle> standing = [.. StandingAt(body, latitude, longitude).Where(v => !leaving.Contains(v))];
        if (standing.Count > 0)
        {
            if (!context.Flag("clearSite", false))
            {
                throw new BridgeException(BridgeProtocol.Errors.Failed,
                    $"{string.Join(", ", standing.Select(v => $"'{v.Id}'"))} {(standing.Count == 1 ? "stands" : "stand")} on that site, and a vehicle built inside another breaks both apart. "
                    + "Pass clearSite:true to remove what is there, move it away with vehicle.place, or give another latitude and longitude.");
            }

            leaving.AddRange(standing);
        }

        if (leaving.Count > 0)
        {
            foreach (Vehicle gone in leaving)
            {
                Placement.Release(gone);
                InputEvents.VehicleDestroyBuffer.Add(new InputEvents.VehicleDestroyData { Vehicle = gone, Recovered = false });
                removed.Add(gone.Id);
            }

            // The game applies its queue at the start of the next frame, just before commands run again.
            yield return null;
        }

        long mark = ConsoleCapture.Mark();
        PartTree? tree = save.Load(Program.MainViewport);
        if (tree?.Root is null)
        {
            string reason = string.Join(" | ", ConsoleCapture.Since(mark, Environment.CurrentManagedThreadId).TakeLast(4));
            throw new BridgeException(BridgeProtocol.Errors.Failed, $"The game could not build saved vehicle '{save.Id}': {(reason.Length > 0 ? reason : "no reason given")}");
        }

        tree.ApplyTankAssignments();
        OffsetMassProperties mass = tree.ComputeInertMassPropertiesAsmb() + tree.ComputePropellantMassPropertiesAsmb();
        (double3 boundsMin, double3 boundsMax) = tree.ComputeSpawnBoundingBoxAsmb();
        var color = new byte4(
            (byte)Random.Shared.Next(96, 256),
            (byte)Random.Shared.Next(96, 256),
            (byte)Random.Shared.Next(96, 256),
            255);
        Vehicle.InitialKinematicState start = KSA.Vehicle.GetInitialKinematicStateForLocation(
            body, Universe.GetElapsedTime(), latitude, longitude, boundsMin, boundsMax, double3.Unpack(in mass.Offset), color);

        string unique = wantedId;
        for (int suffix = 1; system.All.TryGet(unique, out Astronomical? _); suffix++)
        {
            unique = wantedId + "_" + suffix;
        }

        // The game's own launch queues exactly this event; applying it here saves a frame and keeps the start
        // state's time equal to the time it is applied at.
        new InputEvents.CreateVehicleData
        {
            System = system,
            Parent = body,
            Id = unique,
            Body2Cce = start.Body2Cce,
            BodyRates = start.BodyRates,
            Orbit = start.Orbit,
            Root = tree.Root,
        }.Apply();

        yield return null;
        Vehicle vehicle = FindVehicle(unique)
            ?? throw new BridgeException(BridgeProtocol.Errors.Failed, $"The game did not create vehicle '{unique}'. console.tail shows its messages.");
        JsonObject described = Telemetry.Describe(vehicle);
        described["design"] = save.Id;
        described["removed"] = removed;
        context.Result = described;
    }

    /// <summary>How close to a launch point a vehicle on the ground counts as standing on it, in metres.</summary>
    private const double SiteRadius = 150.0;

    /// <summary>How far above the ground a vehicle still counts as standing there, in metres: tall rockets report their centre.</summary>
    private const double SiteHeight = 400.0;

    /// <summary>The vehicles on or just above the ground within <see cref="SiteRadius"/> of a point of a body.</summary>
    private static List<Vehicle> StandingAt(Celestial body, double latitude, double longitude)
    {
        var found = new List<Vehicle>();
        double3 site = body.GetDirCcfFromLatLon(latitude, longitude);
        foreach (Vehicle vehicle in Vehicles())
        {
            if (!ReferenceEquals(vehicle.Parent, body))
            {
                continue;
            }

            double3 position = vehicle.GetPositionCci().Transform(body.GetCci2Ccf());
            double radius = position.Length();
            if (!(radius > 0.0) || vehicle.GetRadarAltitude() > SiteHeight)
            {
                continue;
            }

            double cosine = Math.Clamp(double3.Dot(position, site) / radius, -1.0, 1.0);
            if (Math.Acos(cosine) * body.MeanRadius < SiteRadius)
            {
                found.Add(vehicle);
            }
        }

        return found;
    }

    [BridgeCommand(
        "vehicle.waitUntil",
        "Lets the simulation run until one flight quantity of a vehicle goes below or above a value (e.g. altitude below 60000), then puts the simulation speed back. The way to reach a point in a flight without guessing how long it takes. 'reached' is false when the time ran out first.",
        Params =
        [
            IdParam,
            "quantity:string! - altitude, radarAltitude (m), surfaceSpeed, inertialSpeed, verticalSpeed (m/s), flightPathAngle (degrees), mach, dynamicPressure (Pa) or g",
            "below:number - stop once the quantity is below this",
            "above:number - stop once the quantity is above this",
            "speed:number - simulation speed to run at meanwhile (default: the current speed)",
            "maxSeconds:number - give up after this many simulation seconds (default 3600)",
        ])]
    public static IEnumerator<object?> WaitUntil(CommandContext context)
    {
        Vehicle vehicle = VehicleFor(context);
        string quantity = context.RequireStr("quantity");
        double? below = context.NumOrNull("below");
        double? above = context.NumOrNull("above");
        if (below is null == above is null)
        {
            throw new BridgeException(BridgeProtocol.Errors.InvalidParams, "Give exactly one of 'below' and 'above'.");
        }

        double value = Telemetry.Quantity(vehicle, quantity);
        double maxSeconds = context.Num("maxSeconds", 3600.0);
        double? speed = context.NumOrNull("speed");
        if (!(maxSeconds > 0.0) || speed is <= 0.0 || speed is { } given && !double.IsFinite(given))
        {
            throw new BridgeException(BridgeProtocol.Errors.InvalidParams, "'maxSeconds' and 'speed' must be more than zero.");
        }

        bool Reached(double current) => below is { } limit ? current < limit : current > above!.Value;

        double before = Universe.GetSimulationSpeed();
        double start = Universe.GetElapsedSeconds();
        int frames = 0;
        if (speed is { } wanted)
        {
            GameCommands.SetSpeed(wanted);
        }

        try
        {
            while (!Reached(value) && Universe.GetElapsedSeconds() - start < maxSeconds)
            {
                frames++;
                yield return null;
                if (vehicle.IsDisposed)
                {
                    throw new BridgeException(BridgeProtocol.Errors.Failed, $"'{vehicle.Id}' was destroyed while waiting (vehicle.protect prevents that).");
                }

                value = Telemetry.Quantity(vehicle, quantity);
            }
        }
        finally
        {
            if (speed is not null)
            {
                GameCommands.SetSpeed(before);
            }
        }

        context.Result = new JsonObject
        {
            ["reached"] = Reached(value),
            ["quantity"] = quantity,
            ["value"] = N(value, 4),
            ["waited"] = N(Universe.GetElapsedSeconds() - start, 3),
            ["frames"] = frames,
            ["vehicle"] = Telemetry.Describe(vehicle),
        };
    }

    [BridgeCommand(
        "vehicle.refill",
        "Refills a vehicle's propellant and other consumables.",
        Params = [IdParam])]
    public static object Refill(CommandContext context)
    {
        Vehicle vehicle = VehicleFor(context);
        RequireSimPoint();
        vehicle.RefillConsumables();
        return new JsonObject { ["id"] = vehicle.Id, ["propellant"] = N(vehicle.PropellantMass, 1) };
    }

    [BridgeCommand(
        "vehicle.protect",
        "Turns indestructibility on or off for every vehicle: with it on, loads and impacts that would destroy a vehicle or break parts off are ignored, and listed here instead.",
        Params = ["enabled:bool - new setting; unchanged when absent", "clear:bool - forget the listed events (default false)"])]
    public static object Protect(CommandContext context)
    {
        if (context.Has("enabled"))
        {
            if (!GameHooks.Protect)
            {
                throw new BridgeException(BridgeProtocol.Errors.Failed, "The patch this needs could not be installed on this game version (see game.state, hooks).");
            }

            Protection.Enabled = context.Flag("enabled", false);
        }

        return new JsonObject
        {
            ["enabled"] = Protection.Enabled,
            ["prevented"] = Protection.PreventedEvents(context.Flag("clear", false)),
        };
    }

    private const string DefaultLaunchSite = "CCSFS LC-39A";

    /// <summary>The 'hold' parameter: "state", "attitude" or null. True means "state", for the common case.</summary>
    private static string? HoldMode(CommandContext context)
    {
        if (context.Node("hold") is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue(out bool flag))
        {
            return flag ? Placement.StateHold : null;
        }

        return value.TryGetValue(out string? text) ? text switch
        {
            Placement.StateHold => Placement.StateHold,
            Placement.AttitudeHold => Placement.AttitudeHold,
            "none" or "" => null,
            _ => throw CommandContext.Invalid("hold", "\"state\", \"attitude\", \"none\", true or false"),
        } : throw CommandContext.Invalid("hold", "\"state\", \"attitude\", \"none\", true or false");
    }

    /// <summary>
    /// Changing simulation state from anywhere else in the frame would race the solver jobs. The game's queued
    /// events are the safe substitute, and the commands that can use them do; the others refuse.
    /// </summary>
    private static void RequireSimPoint()
    {
        if (!Bridge.AtSimPointNow)
        {
            throw new BridgeException(
                BridgeProtocol.Errors.Failed,
                "This command changes simulation state directly and needs the bridge's simulation-point patch, which is not installed on this game version (see game.state, hooks).");
        }
    }

    private static (double Latitude, double Longitude) SurfacePoint(CommandContext context, Celestial body, string? defaultSite = null)
    {
        if (context.NumOrNull("latitude") is { } latitude)
        {
            return (latitude, context.RequireNum("longitude"));
        }

        string? site = context.Str("site");
        if (string.IsNullOrEmpty(site))
        {
            // The default only exists on the home body; anywhere else the caller has to say where.
            if (defaultSite is not null && body.GetLocation(defaultSite) is { } usual)
            {
                return (usual.Latitude.ToDegrees(), usual.Longitude.ToDegrees());
            }

            throw new BridgeException(BridgeProtocol.Errors.InvalidParams, $"Give either 'site' or 'latitude' and 'longitude' for '{body.Id}'. game.locations lists its sites.");
        }

        LocationReference location = body.GetLocation(site)
            ?? throw new BridgeException(BridgeProtocol.Errors.InvalidParams, $"'{body.Id}' has no location '{site}'. game.locations lists them.");
        return (location.Latitude.ToDegrees(), location.Longitude.ToDegrees());
    }
}
