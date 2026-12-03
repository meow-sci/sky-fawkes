using System.Text.Json.Nodes;
using AgentBridge.Core;
using Brutal.Numerics;
using KSA;
using KsaAgent.Protocol;

namespace AgentBridge.Game;

/// <summary>Look-ups and guards the game commands share.</summary>
internal static class GameAccess
{
    /// <summary>The loaded system; fails with <c>not_ready</c> while the game is loading.</summary>
    internal static CelestialSystem LoadedSystem()
    {
        if (!Program.IsLoaded || Universe.CurrentSystem is not { } system)
        {
            throw new BridgeException(BridgeProtocol.Errors.NotReady, "The game has not finished loading a system.");
        }

        return system;
    }

    /// <summary>Like <see cref="LoadedSystem"/>, and also refuses while the vehicle editor is open.</summary>
    internal static CelestialSystem Flight()
    {
        CelestialSystem system = LoadedSystem();
        if (Program.EditorFlag)
        {
            throw new BridgeException(BridgeProtocol.Errors.NotReady, "The vehicle editor is open; this command needs the flight scene.");
        }

        return system;
    }

    internal static List<Vehicle> Vehicles()
    {
        var vehicles = new List<Vehicle>();
        foreach (Astronomical item in LoadedSystem().All.AsSpan())
        {
            if (item is Vehicle { IsDisposed: false } vehicle)
            {
                vehicles.Add(vehicle);
            }
        }

        return vehicles;
    }

    /// <summary>The vehicle named by the parameter, or the controlled one when the parameter is absent.</summary>
    internal static Vehicle VehicleFor(CommandContext context, string name = "id")
    {
        Flight();
        string? id = context.Str(name);
        if (string.IsNullOrEmpty(id))
        {
            return Program.ControlledVehicle is { IsDisposed: false } controlled
                ? controlled
                : throw new BridgeException(BridgeProtocol.Errors.NotReady, $"No vehicle is controlled; pass '{name}'. vehicle.list shows the ids.");
        }

        return FindVehicle(id)
            ?? throw new BridgeException(BridgeProtocol.Errors.InvalidParams, $"There is no vehicle '{id}'. vehicle.list shows the ids.");
    }

    internal static Vehicle? FindVehicle(string id)
    {
        foreach (Vehicle vehicle in Vehicles())
        {
            if (string.Equals(vehicle.Id, id, StringComparison.Ordinal))
            {
                return vehicle;
            }
        }

        return null;
    }

    /// <summary>The celestial named by the parameter, or <paramref name="fallback"/> when the parameter is absent.</summary>
    internal static Celestial BodyFor(CommandContext context, string name, Celestial? fallback)
    {
        string? id = context.Str(name);
        if (string.IsNullOrEmpty(id))
        {
            return fallback
                ?? throw new BridgeException(BridgeProtocol.Errors.InvalidParams, $"'{name}' is required: the id of a celestial body. game.bodies lists them.");
        }

        foreach (Astronomical item in LoadedSystem().All.AsSpan())
        {
            if (item is Celestial celestial && string.Equals(celestial.Id, id, StringComparison.OrdinalIgnoreCase))
            {
                return celestial;
            }
        }

        throw new BridgeException(BridgeProtocol.Errors.InvalidParams, $"There is no celestial body '{id}'. game.bodies lists them.");
    }

    /// <summary>
    /// The direction from a body's centre to the nearest star, in the body's inertial frame (CCI), with the star;
    /// null in a system without one. CCE shares its axes with the ecliptic frame, so the offset between the two
    /// positions is already a CCE direction.
    /// </summary>
    internal static (double3 DirectionCci, StellarBody Star)? SunDirection(Celestial body)
    {
        double3 origin = body.GetPositionEcl();
        StellarBody? nearest = null;
        double3 offset = default;
        double best = double.MaxValue;
        foreach (Astronomical item in LoadedSystem().All.AsSpan())
        {
            if (item is not StellarBody star)
            {
                continue;
            }

            double3 toStar = star.GetPositionEcl() - origin;
            double distance = toStar.Length();
            if (distance > 0.0 && distance < best)
            {
                best = distance;
                nearest = star;
                offset = toStar;
            }
        }

        return nearest is null ? null : ((offset / best).Transform(body.GetCce2Cci()), nearest);
    }

    internal static JsonNode N(double value, int digits = 3) =>
        JsonUtil.Number(double.IsFinite(value) ? Math.Round(value, digits) : value);

    internal static JsonArray V(double3 value, int digits = 3) =>
        new(N(value.X, digits), N(value.Y, digits), N(value.Z, digits));

    internal static JsonArray Q(doubleQuat value) =>
        new(N(value.X, 6), N(value.Y, 6), N(value.Z, 6), N(value.W, 6));

    internal static double3 ToDouble3((double X, double Y, double Z) value) => new(value.X, value.Y, value.Z);

    internal static double Degrees(double radians) => radians * (180.0 / Math.PI);

    internal static double Radians(double degrees) => degrees * (Math.PI / 180.0);
}

/// <summary>
/// East, north and up at a point above a body, as directions in the body's inertial frame (CCI). The body spins
/// about that frame's Z axis, so east is Z x r. At the poles east is not defined; the X axis stands in.
/// </summary>
internal readonly struct LocalFrame
{
    private LocalFrame(double3 east, double3 north, double3 up)
    {
        East = east;
        North = north;
        Up = up;
    }

    public double3 East { get; }

    public double3 North { get; }

    public double3 Up { get; }

    public static LocalFrame At(double3 positionCci)
    {
        double3 up = positionCci.NormalizeOrZero();
        if (up.Length() < 0.5)
        {
            up = double3.UnitZ;
        }

        double3 east = double3.Cross(double3.UnitZ, up);
        if (east.Length() < 1e-9)
        {
            east = double3.UnitX;
        }

        east = east.Normalized();
        double3 north = double3.Cross(up, east).Normalized();
        return new LocalFrame(east, north, up);
    }

    /// <summary>A direction given as east, north and up components, in CCI.</summary>
    public double3 ToCci(double3 enu) => East * enu.X + North * enu.Y + Up * enu.Z;

    /// <summary>A CCI direction as east, north and up components.</summary>
    public double3 ToEnu(double3 cci) => new(double3.Dot(cci, East), double3.Dot(cci, North), double3.Dot(cci, Up));
}
