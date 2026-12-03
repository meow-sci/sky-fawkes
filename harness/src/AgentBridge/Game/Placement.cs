using System.Text.Json.Nodes;
using AgentBridge.Core;
using Brutal.Numerics;
using KSA;
using KsaAgent.Protocol;
using static AgentBridge.Game.GameAccess;

namespace AgentBridge.Game;

/// <summary>
/// Where a test wants a vehicle: a point over a body, a velocity through the air there and a nose direction. The
/// same description is turned into the game's inertial state for whatever the simulation time is when it is
/// applied, which is what lets a vehicle be held at one flight condition frame after frame.
/// </summary>
internal sealed class PlacementSpec
{
    public required Celestial Body { get; init; }

    public required double Latitude { get; init; }

    public required double Longitude { get; init; }

    /// <summary>Metres above the body's mean radius, or above the terrain when <see cref="AboveTerrain"/>.</summary>
    public required double Altitude { get; init; }

    public bool AboveTerrain { get; init; }

    /// <summary>Velocity as east, north and up components, m/s.</summary>
    public required double3 VelocityEnu { get; init; }

    /// <summary>False: the velocity is relative to the rotating surface (and so to the air). True: inertial.</summary>
    public bool InertialVelocity { get; init; }

    public required AttitudeSpec Attitude { get; init; }

    /// <summary>Angular velocity in body axes, rad/s.</summary>
    public double3 BodyRates { get; init; }

    /// <summary>
    /// The longitude on a body where the local solar time is <paramref name="hours"/> right now: 12 is the meridian
    /// under the star, 0 and 24 the one opposite, 6 the sunrise side and 18 the sunset side.
    /// </summary>
    internal static double SolarLongitude(Celestial body, double hours)
    {
        if (!double.IsFinite(hours) || hours is < 0.0 or > 24.0)
        {
            throw CommandContext.Invalid("localSolarTime", "hours from 0 to 24 (12 is noon)");
        }

        if (SunDirection(body) is not { } sun)
        {
            throw new BridgeException(BridgeProtocol.Errors.Failed, $"'{body.Id}' has no star to tell the time by.");
        }

        double noon = ((IParentBody)body).GetLlaFromCcf((sun.DirectionCci * body.MeanRadius).Transform(body.GetCci2Ccf())).Y;
        double longitude = (noon + ((hours - 12.0) * 15.0)) % 360.0;
        return longitude > 180.0 ? longitude - 360.0 : longitude <= -180.0 ? longitude + 360.0 : longitude;
    }

    internal static PlacementSpec Parse(CommandContext context, Vehicle vehicle)
    {
        Celestial body = BodyFor(context, "body", vehicle.Parent as Celestial);
        bool sameBody = ReferenceEquals(body, vehicle.Parent);
        double3 current = sameBody
            ? ((IParentBody)body).GetLlaFromCcf(vehicle.GetPositionCci().Transform(body.GetCci2Ccf()))
            : double3.Zero;

        double latitude = context.Num("latitude", current.X);
        double longitude = context.Num("longitude", current.Y);
        if (context.NumOrNull("localSolarTime") is { } hours)
        {
            if (context.NumOrNull("longitude") is not null)
            {
                throw CommandContext.Invalid("localSolarTime", "given instead of 'longitude', not with it");
            }

            longitude = SolarLongitude(body, hours);
        }

        double altitude = context.RequireNum("altitude");
        if (latitude is < -90.0 or > 90.0)
        {
            throw CommandContext.Invalid("latitude", "between -90 and 90 degrees");
        }

        if (!double.IsFinite(altitude) || !double.IsFinite(longitude))
        {
            throw CommandContext.Invalid("altitude", "a finite number of metres");
        }

        RequireInside(body, body.MeanRadius + altitude, "altitude");

        double3 velocity;
        if (context.Vec3("velocityEnu") is { } enu)
        {
            velocity = ToDouble3(enu);
        }
        else
        {
            double speed = context.Num("speed", 0.0);
            double heading = Radians(context.Num("heading", 90.0));
            double pathAngle = Radians(context.Num("flightPathAngle", 0.0));
            double horizontal = speed * Math.Cos(pathAngle);
            velocity = new double3(horizontal * Math.Sin(heading), horizontal * Math.Cos(heading), speed * Math.Sin(pathAngle));
        }

        string frame = context.Str("velocityFrame", "surface")!;
        if (frame is not ("surface" or "inertial"))
        {
            throw CommandContext.Invalid("velocityFrame", "\"surface\" or \"inertial\"");
        }

        return new PlacementSpec
        {
            Body = body,
            Latitude = latitude,
            Longitude = longitude,
            Altitude = altitude,
            AboveTerrain = context.Flag("aboveTerrain", false),
            VelocityEnu = velocity,
            InertialVelocity = frame == "inertial",
            Attitude = AttitudeSpec.Parse(context),
            BodyRates = context.Vec3("bodyRates") is { } rates ? ToDouble3(rates) : double3.Zero,
        };
    }

    /// <summary>
    /// A point at or below the body's centre has no direction, and one outside its sphere of influence belongs to
    /// another body: the game would accept the second and hand the vehicle to that body's parent.
    /// </summary>
    internal static void RequireInside(Celestial body, double radius, string parameter)
    {
        double limit = body.SphereOfInfluence;
        if (!(radius > 0.0) || (limit > 0.0 && double.IsFinite(limit) && radius >= limit))
        {
            string reach = limit > 0.0 && double.IsFinite(limit)
                ? $" and inside its sphere of influence, which ends {limit - body.MeanRadius:0} m above the mean radius"
                : string.Empty;
            throw new BridgeException(
                BridgeProtocol.Errors.InvalidParams,
                $"'{parameter}' must put the vehicle above the centre of '{body.Id}'{reach}. Name another 'body' to go further.");
        }
    }

    /// <summary>The inertial state this description means at <paramref name="time"/>.</summary>
    internal PlacedState Resolve(UniverseTime time)
    {
        IParentBody parent = Body;
        double3 direction = Body.GetDirCcfFromLatLon(Latitude, Longitude);
        double radius = Body.MeanRadius + Altitude;
        if (AboveTerrain)
        {
            radius += Body.GetTerrainHeightFromDirCcf(direction, accurate: true);
        }

        double3 position = (radius * direction).Transform(Body.GetCcf2Cci(time));
        LocalFrame local = LocalFrame.At(position);
        double3 spin = double3.Cross(parent.GetAngularVelocityCci(), position);
        double3 given = local.ToCci(VelocityEnu);
        double3 velocity = InertialVelocity ? given : given + spin;
        double3 airVelocity = velocity - spin;

        doubleQuat? body2Cce = null;
        if (Attitude.Resolve(local, airVelocity) is { } axes)
        {
            doubleQuat cci2Cce = Body.GetCci2Cce();
            body2Cce = Vehicle.ComputeBody2Cce(axes.Forward.Transform(cci2Cce), axes.Up.Transform(cci2Cce));
        }

        return new PlacedState(position, velocity, body2Cce, BodyRates);
    }

    internal JsonObject ToJson() => new()
    {
        ["body"] = Body.Id,
        ["latitude"] = N(Latitude, 5),
        ["longitude"] = N(Longitude, 5),
        ["altitude"] = N(Altitude, 1),
        ["aboveTerrain"] = AboveTerrain,
        ["velocityEnu"] = V(VelocityEnu),
        ["velocityFrame"] = InertialVelocity ? "inertial" : "surface",
        ["attitude"] = Attitude.Mode,
    };
}

internal readonly record struct PlacedState(double3 PositionCci, double3 VelocityCci, doubleQuat? Body2Cce, double3 BodyRates);

/// <summary>
/// Which way the vehicle points. Body axes follow the game: +X is the nose, +Y the right side, +Z down, so "up"
/// here means the direction of the vehicle's top (-Z).
/// </summary>
internal sealed class AttitudeSpec
{
    private static readonly string[] Modes = ["prograde", "retrograde", "up", "down", "explicit", "keep"];

    public required string Mode { get; init; }

    /// <summary>Degrees; applied in the order yaw (nose right), pitch (nose up), roll (right side down).</summary>
    public double Yaw { get; init; }

    public double Pitch { get; init; }

    public double Roll { get; init; }

    public double3 ForwardEnu { get; init; }

    public double3 UpEnu { get; init; }

    internal static AttitudeSpec Parse(CommandContext context)
    {
        bool hasForward = context.Vec3("forwardEnu") is not null;
        string mode = context.Str("attitude", hasForward ? "explicit" : "prograde")!;
        if (Array.IndexOf(Modes, mode) < 0)
        {
            throw CommandContext.Invalid("attitude", "one of " + string.Join(", ", Modes));
        }

        if (mode == "explicit" && !hasForward)
        {
            throw new BridgeException(BridgeProtocol.Errors.InvalidParams, "attitude \"explicit\" needs 'forwardEnu' (and optionally 'upEnu').");
        }

        return new AttitudeSpec
        {
            Mode = mode,
            Yaw = context.Num("yaw", 0.0),
            Pitch = context.Num("pitch", 0.0),
            Roll = context.Num("roll", 0.0),
            ForwardEnu = context.Vec3("forwardEnu") is { } forward ? ToDouble3(forward) : double3.UnitX,
            UpEnu = context.Vec3("upEnu") is { } up ? ToDouble3(up) : double3.UnitZ,
        };
    }

    /// <summary>Nose and top directions in CCI, or null to leave the attitude alone.</summary>
    internal (double3 Forward, double3 Up)? Resolve(LocalFrame local, double3 airVelocityCci)
    {
        if (Mode == "keep")
        {
            return null;
        }

        double3 along = airVelocityCci.Length() > 1e-3 ? airVelocityCci.Normalized() : local.East;
        double3 forward = Mode switch
        {
            "prograde" => along,
            "retrograde" => -along,
            "up" => local.Up,
            "down" => -local.Up,
            _ => local.ToCci(ForwardEnu).NormalizeOrZero(),
        };
        if (forward.Length() < 0.5)
        {
            throw CommandContext.Invalid("forwardEnu", "a direction that is not zero");
        }

        // The top of the vehicle: as close to the wanted "up" as a direction square to the nose can be.
        double3 wanted = Mode == "explicit" ? local.ToCci(UpEnu).NormalizeOrZero() : local.Up;
        double3 up = Perpendicular(wanted, forward);
        if (up.Length() < 1e-6)
        {
            up = Perpendicular(local.North, forward);
        }

        if (up.Length() < 1e-6)
        {
            up = Perpendicular(local.East, forward);
        }

        up = up.Normalized();
        double3 right = double3.Cross(forward, up).Normalized();

        if (Yaw != 0.0)
        {
            (double sin, double cos) = Math.SinCos(Radians(Yaw));
            (forward, right) = (forward * cos + right * sin, right * cos - forward * sin);
        }

        if (Pitch != 0.0)
        {
            (double sin, double cos) = Math.SinCos(Radians(Pitch));
            (forward, up) = (forward * cos + up * sin, up * cos - forward * sin);
        }

        if (Roll != 0.0)
        {
            (double sin, double cos) = Math.SinCos(Radians(Roll));
            up = up * cos + right * sin;
        }

        return (forward.Normalized(), up.Normalized());
    }

    private static double3 Perpendicular(double3 vector, double3 axis) => vector - axis * double3.Dot(vector, axis);
}

/// <summary>
/// Moves vehicles, and keeps the ones a test asked to hold. There are two kinds of hold. A state hold puts the
/// vehicle back at one flight condition every frame: the picture stays put, and nothing about the flight evolves.
/// An attitude hold only keeps the vehicle pointing the asked way while it flies its real trajectory, so a whole
/// entry can be watched without the vehicle tumbling.
/// </summary>
internal static class Placement
{
    internal const string StateHold = "state";
    internal const string AttitudeHold = "attitude";

    private static readonly Dictionary<Vehicle, PlacementSpec> Held = [];
    private static readonly Dictionary<Vehicle, AttitudeSpec> HeldAttitudes = [];
    private static readonly byte4 DefaultOrbitColor = new(255, 170, 60, 255);

    internal static int HeldCount => Held.Count + HeldAttitudes.Count;

    /// <summary>
    /// Puts the vehicle on the orbit through the given state, the way the game's own teleport event does, and
    /// reports whether the game accepted it: a trajectory the game cannot compute is dropped with only a log line.
    /// Must run at the simulation point.
    /// </summary>
    internal static void Apply(Vehicle vehicle, Celestial body, in PlacedState state, UniverseTime time)
    {
        byte4 color = vehicle.Orbit?.OrbitLineColor ?? DefaultOrbitColor;
        Orbit orbit = Orbit.CreateFromStateCci(body, time, state.PositionCci, state.VelocityCci, color);
        Apply(vehicle, orbit, state.Body2Cce, state.BodyRates);
    }

    internal static void Apply(Vehicle vehicle, Orbit orbit, doubleQuat? body2Cce, double3? bodyRates)
    {
        FlightPlan? before = vehicle.FlightPlan;
        new InputEvents.TeleportInputData
        {
            Vehicle = vehicle,
            Orbit = orbit,
            Body2Cce = body2Cce,
            BodyRates = bodyRates,
        }.Apply();

        if (ReferenceEquals(before, vehicle.FlightPlan))
        {
            throw new BridgeException(
                BridgeProtocol.Errors.Failed,
                "The game could not compute a trajectory from that state and left the vehicle where it was. console.tail shows the game's message.");
        }

        vehicle.UpdatePerFrameData();
    }

    /// <summary>
    /// Points the vehicle as the description says for where it is and how it is moving now, keeping its position
    /// and velocity. Returns false when the description is "keep". Must run at the simulation point.
    /// </summary>
    /// <remarks>
    /// The game's teleport can take an attitude without an orbit, but that path re-seeds the vehicle's physics
    /// around a new origin while leaving it in its old physics bubble, which stops a vehicle that is flying in an
    /// atmosphere dead. So the vehicle is always teleported whole, onto the orbit through its current state.
    /// </remarks>
    internal static bool ApplyAttitude(Vehicle vehicle, AttitudeSpec spec, double3 bodyRates)
    {
        if (vehicle.Parent is not Celestial body)
        {
            throw new BridgeException(BridgeProtocol.Errors.Failed, $"'{vehicle.Id}' is not in flight around a celestial body.");
        }

        double3 position = vehicle.GetPositionCci();
        double3 velocity = vehicle.GetVelocityCci();
        if (spec.Resolve(LocalFrame.At(position), vehicle.GetSurfaceVelocityCci()) is not { } axes)
        {
            return false;
        }

        doubleQuat cci2Cce = body.GetCci2Cce();
        doubleQuat body2Cce = Vehicle.ComputeBody2Cce(axes.Forward.Transform(cci2Cce), axes.Up.Transform(cci2Cce));
        Apply(vehicle, body, new PlacedState(position, velocity, body2Cce, bodyRates), Universe.GetElapsedTime());
        return true;
    }

    internal static void Hold(Vehicle vehicle, PlacementSpec spec)
    {
        HeldAttitudes.Remove(vehicle);
        Held[vehicle] = spec;
    }

    internal static void HoldAttitude(Vehicle vehicle, AttitudeSpec spec)
    {
        Held.Remove(vehicle);
        HeldAttitudes[vehicle] = spec;
    }

    internal static bool Release(Vehicle vehicle) => Held.Remove(vehicle) | HeldAttitudes.Remove(vehicle);

    internal static void ReleaseAll()
    {
        Held.Clear();
        HeldAttitudes.Clear();
    }

    /// <summary>"state", "attitude" or null.</summary>
    internal static string? HoldKind(Vehicle vehicle) =>
        Held.ContainsKey(vehicle) ? StateHold : HeldAttitudes.ContainsKey(vehicle) ? AttitudeHold : null;

    /// <summary>
    /// Re-applies every held placement for the current simulation time. Called once per frame at the simulation
    /// point, before commands run, so a held vehicle starts each step from the same flight condition.
    /// </summary>
    internal static void ApplyHeld()
    {
        if (Held.Count == 0 && HeldAttitudes.Count == 0)
        {
            return;
        }

        if (!Program.IsLoaded || Universe.CurrentSystem is null || Program.EditorFlag)
        {
            ReleaseAll();
            return;
        }

        UniverseTime time = Universe.GetElapsedTime();
        List<Vehicle>? gone = null;
        foreach ((Vehicle vehicle, PlacementSpec spec) in Held)
        {
            if (vehicle.IsDisposed)
            {
                (gone ??= []).Add(vehicle);
                continue;
            }

            try
            {
                PlacedState state = spec.Resolve(time);
                Apply(vehicle, spec.Body, in state, time);
            }
            catch (Exception error)
            {
                BridgeLog.Warn($"released the hold on '{vehicle.Id}': {error.Message}");
                (gone ??= []).Add(vehicle);
            }
        }

        foreach ((Vehicle vehicle, AttitudeSpec spec) in HeldAttitudes)
        {
            if (vehicle.IsDisposed)
            {
                (gone ??= []).Add(vehicle);
                continue;
            }

            try
            {
                ApplyAttitude(vehicle, spec, double3.Zero);
            }
            catch (Exception error)
            {
                BridgeLog.Warn($"released the attitude hold on '{vehicle.Id}': {error.Message}");
                (gone ??= []).Add(vehicle);
            }
        }

        if (gone is not null)
        {
            foreach (Vehicle vehicle in gone)
            {
                Release(vehicle);
            }
        }
    }
}
