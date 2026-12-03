using System.Text.Json.Nodes;
using AgentBridge.Core;
using Brutal.Numerics;
using KSA;
using static AgentBridge.Game.GameAccess;

namespace AgentBridge.Game;

/// <summary>
/// What a vehicle is doing, in the terms a test wants to assert on: where it is over its body, how fast it moves
/// through the air, what the air is like there and which way it points. Everything is read from the state the
/// game last applied, so it is consistent when read at the simulation point.
/// </summary>
internal static class Telemetry
{
    /// <summary>A short row for lists.</summary>
    internal static JsonObject Summary(Vehicle vehicle)
    {
        return new JsonObject
        {
            ["id"] = vehicle.Id,
            ["type"] = vehicle.GetType().Name,
            ["controlled"] = ReferenceEquals(vehicle, Program.ControlledVehicle),
            ["parent"] = vehicle.Parent?.Id,
            ["situation"] = vehicle.Situation.ToString(),
            ["altitude"] = N(vehicle.GetBarometricAltitude(), 1),
            ["surfaceSpeed"] = N(vehicle.GetSurfaceSpeed(), 2),
            ["mass"] = N(vehicle.TotalMass, 1),
            ["parts"] = vehicle.Parts?.Count ?? 0,
        };
    }

    internal static JsonObject Describe(Vehicle vehicle)
    {
        IParentBody parent = vehicle.Parent;
        double3 position = vehicle.GetPositionCci();
        double3 velocity = vehicle.GetVelocityCci();
        double3 surfaceVelocity = vehicle.GetSurfaceVelocityCci();
        LocalFrame local = LocalFrame.At(position);

        double3 lla = parent.GetLlaFromCcf(position.Transform(parent.GetCci2Ccf()));
        double3 surfaceEnu = local.ToEnu(surfaceVelocity);
        double surfaceSpeed = surfaceVelocity.Length();
        double horizontal = Math.Sqrt(surfaceEnu.X * surfaceEnu.X + surfaceEnu.Y * surfaceEnu.Y);

        var info = Summary(vehicle);
        info["simTime"] = N(Universe.GetElapsedSeconds());
        info["onRails"] = vehicle.Situation.IsOnRails();
        info["physicsBubble"] = vehicle.HasPhysicsBubble;
        info["latitude"] = N(lla.X, 5);
        info["longitude"] = N(lla.Y, 5);
        info["altitude"] = N(lla.Z, 1);
        info["radarAltitude"] = N(vehicle.GetRadarAltitude(), 1);
        info["speed"] = new JsonObject
        {
            ["surface"] = N(surfaceSpeed, 2),
            ["inertial"] = N(velocity.Length(), 2),
            ["vertical"] = N(surfaceEnu.Z, 2),
            ["horizontal"] = N(horizontal, 2),
        };

        // Which way it moves over the ground: heading clockwise from north, flight path angle above the horizon.
        info["heading"] = N(horizontal > 1e-6 ? Wrap360(Degrees(Math.Atan2(surfaceEnu.X, surfaceEnu.Y))) : 0.0, 3);
        info["flightPathAngle"] = N(surfaceSpeed > 1e-6 ? Degrees(Math.Asin(Math.Clamp(surfaceEnu.Z / surfaceSpeed, -1.0, 1.0))) : 0.0, 3);
        info["air"] = Air(vehicle, parent, lla.Z, surfaceSpeed);
        info["attitude"] = Attitude(vehicle, parent, local, surfaceVelocity);
        info["sun"] = Sun(parent, local);
        info["orbit"] = OrbitOf(vehicle);
        info["mass"] = new JsonObject
        {
            ["total"] = N(vehicle.TotalMass, 1),
            ["propellant"] = N(vehicle.PropellantMass, 1),
            ["inert"] = N(vehicle.InertMass, 1),
        };
        info["boundingRadius"] = N(vehicle.BoundingSphereRadiusBody, 2);

        ref readonly StructuralLoad load = ref vehicle.StructuralLoad;
        info["loads"] = new JsonObject
        {
            ["g"] = N(load.PeakGLoad, 3),
            ["gLimit"] = N(load.MaxGLoad, 3),
            ["dynamicPressure"] = N(load.PeakDynamicPressure, 1),
            ["dynamicPressureLimit"] = N(load.MaxDynamicPressure, 1),
        };
        info["positionCci"] = V(position, 2);
        info["velocityCci"] = V(velocity, 3);
        return info;
    }

    /// <summary>
    /// Where the star is in the vehicle's sky: elevation above the local horizon (negative at night) and azimuth
    /// clockwise from north. What a picture looks like depends on it more than on anything else.
    /// </summary>
    private static JsonObject? Sun(IParentBody parent, LocalFrame local)
    {
        if (parent is not Celestial body || SunDirection(body) is not { } sun)
        {
            return null;
        }

        double3 enu = local.ToEnu(sun.DirectionCci);
        return new JsonObject
        {
            ["star"] = sun.Star.Id,
            ["elevation"] = N(Degrees(Math.Asin(Math.Clamp(enu.Z, -1.0, 1.0))), 2),
            ["azimuth"] = N(Wrap360(Degrees(Math.Atan2(enu.X, enu.Y))), 2),
        };
    }

    /// <summary>The single numbers a test can wait on (vehicle.waitUntil).</summary>
    internal static readonly string[] Quantities =
    [
        "altitude", "radarAltitude", "surfaceSpeed", "inertialSpeed", "verticalSpeed", "flightPathAngle", "mach", "dynamicPressure", "g",
    ];

    /// <summary>One of <see cref="Quantities"/>, with the same meaning and units as in <see cref="Describe"/>.</summary>
    internal static double Quantity(Vehicle vehicle, string name)
    {
        IParentBody parent = vehicle.Parent;
        double3 position = vehicle.GetPositionCci();
        switch (name)
        {
            case "altitude":
                return parent.GetLlaFromCcf(position.Transform(parent.GetCci2Ccf())).Z;
            case "radarAltitude":
                return vehicle.GetRadarAltitude();
            case "inertialSpeed":
                return vehicle.GetVelocityCci().Length();
            case "dynamicPressure":
                return vehicle.ComputeDynamicPressure();
            case "g":
                return vehicle.StructuralLoad.PeakGLoad;
        }

        double3 surfaceVelocity = vehicle.GetSurfaceVelocityCci();
        double surfaceSpeed = surfaceVelocity.Length();
        switch (name)
        {
            case "surfaceSpeed":
                return surfaceSpeed;
            case "verticalSpeed":
                return LocalFrame.At(position).ToEnu(surfaceVelocity).Z;
            case "flightPathAngle":
                double up = LocalFrame.At(position).ToEnu(surfaceVelocity).Z;
                return surfaceSpeed > 1e-6 ? Degrees(Math.Asin(Math.Clamp(up / surfaceSpeed, -1.0, 1.0))) : 0.0;
            case "mach":
                // From the body's atmosphere at the vehicle's altitude, so it is defined on rails too; 0 in vacuum.
                PhysicalAtmosphere? atmosphere = parent.GetPhysicalAtmosphere();
                double altitude = parent.GetLlaFromCcf(position.Transform(parent.GetCci2Ccf())).Z;
                if (atmosphere is null || altitude >= atmosphere.Height)
                {
                    return 0.0;
                }

                double soundSpeed = atmosphere.Mixture.ComputeSpeedOfSound(atmosphere.ComputeConditionsAtAltitude(Math.Max(altitude, 0.0)).Temperature);
                return soundSpeed > 0.0 ? surfaceSpeed / soundSpeed : 0.0;
            default:
                throw CommandContext.Invalid("quantity", "one of " + string.Join(", ", Quantities));
        }
    }

    /// <summary>
    /// The air at the vehicle. "model" is the body's atmosphere evaluated at the vehicle's altitude and is always
    /// available; "physics" is what the game's own physics last used, which is zero while the vehicle is on rails.
    /// Densities span twelve orders of magnitude, so they are given in full rather than rounded to a fixed digit.
    /// </summary>
    private static JsonObject Air(Vehicle vehicle, IParentBody parent, double altitude, double surfaceSpeed)
    {
        var air = new JsonObject();
        PhysicalAtmosphere? atmosphere = parent.GetPhysicalAtmosphere();
        air["atmosphereHeight"] = atmosphere is null ? null : N(atmosphere.Height, 0);
        air["inAtmosphere"] = atmosphere is not null && altitude < atmosphere.Height;

        if (atmosphere is not null && altitude < atmosphere.Height)
        {
            AtmosphericConditions conditions = atmosphere.ComputeConditionsAtAltitude(Math.Max(altitude, 0.0));
            double soundSpeed = atmosphere.Mixture.ComputeSpeedOfSound(conditions.Temperature);
            air["model"] = new JsonObject
            {
                ["pressure"] = N(conditions.Pressure, 4),
                ["density"] = JsonUtil.Number(conditions.Density),
                ["temperature"] = N(conditions.Temperature, 2),
                ["speedOfSound"] = N(soundSpeed, 2),
                ["mach"] = N(soundSpeed > 0.0 ? surfaceSpeed / soundSpeed : 0.0, 3),
                ["dynamicPressure"] = N(0.5 * conditions.Density * surfaceSpeed * surfaceSpeed, 2),
            };
        }

        ref readonly PhysicsEnvironment environment = ref vehicle.PhysicsEnvironment;
        air["physics"] = new JsonObject
        {
            ["pressure"] = N(environment.AtmosphericPressure, 4),
            ["density"] = JsonUtil.Number(environment.AtmosphericDensity),
            ["temperature"] = N(environment.AtmosphericTemperature, 2),
            ["speedOfSound"] = N(environment.SpeedOfSound, 2),
            ["mach"] = N(environment.SpeedOfSound > 0f ? surfaceSpeed / environment.SpeedOfSound : 0.0, 3),
            ["dynamicPressure"] = N(vehicle.ComputeDynamicPressure(), 2),
        };
        return air;
    }

    private static JsonObject Attitude(Vehicle vehicle, IParentBody parent, LocalFrame local, double3 surfaceVelocity)
    {
        doubleQuat cce2Cci = parent.GetCce2Cci();
        double3 noseEnu = local.ToEnu(double3.UnitX.Transform(vehicle.Body2Cce).Transform(cce2Cci));
        double3 topEnu = local.ToEnu((-double3.UnitZ).Transform(vehicle.Body2Cce).Transform(cce2Cci));
        double noseHorizontal = Math.Sqrt(noseEnu.X * noseEnu.X + noseEnu.Y * noseEnu.Y);

        var attitude = new JsonObject
        {
            ["body2Cce"] = Q(vehicle.Body2Cce),
            ["bodyRates"] = V(vehicle.BodyRates, 5),
            ["noseEnu"] = V(noseEnu, 5),
            ["topEnu"] = V(topEnu, 5),
            ["heading"] = N(noseHorizontal > 1e-6 ? Wrap360(Degrees(Math.Atan2(noseEnu.X, noseEnu.Y))) : 0.0, 3),
            ["pitch"] = N(Degrees(Math.Asin(Math.Clamp(noseEnu.Z, -1.0, 1.0))), 3),
        };

        // The angle between the nose and the oncoming air: 0 flying nose first, 180 flying tail first.
        // Null when the vehicle is not moving through the air.
        double speed = surfaceVelocity.Length();
        attitude["noseToVelocityAngle"] = speed > 1e-3
            ? N(Degrees(Math.Acos(Math.Clamp(double3.Dot(noseEnu, local.ToEnu(surfaceVelocity / speed)), -1.0, 1.0))), 3)
            : null;

        return attitude;
    }

    private static JsonObject? OrbitOf(Vehicle vehicle)
    {
        Orbit? orbit = vehicle.Orbit;
        if (orbit is null)
        {
            return null;
        }

        return new JsonObject
        {
            ["parent"] = orbit.Parent?.Id,
            ["apoapsisAltitude"] = N(orbit.ApoapsisAltitude, 1),
            ["periapsisAltitude"] = N(orbit.PeriapsisAltitude, 1),
            ["semiMajorAxis"] = N(orbit.SemiMajorAxis, 1),
            ["eccentricity"] = N(orbit.Eccentricity, 7),
            ["inclination"] = N(Degrees(orbit.Inclination), 4),
            ["longitudeOfAscendingNode"] = N(Degrees(orbit.LongitudeOfAscendingNode), 4),
            ["argumentOfPeriapsis"] = N(Degrees(orbit.ArgumentOfPeriapsis), 4),
            ["period"] = N(orbit.Period, 2),
        };
    }

    private static double Wrap360(double degrees)
    {
        degrees %= 360.0;
        return degrees < 0.0 ? degrees + 360.0 : degrees;
    }
}
