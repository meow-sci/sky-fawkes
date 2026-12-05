using System.Numerics;
using Brutal.Numerics;
using SkyFawkes.Physics;
using KSA;

namespace SkyFawkes.Runtime;

internal enum FlightStatus
{
    /// <summary>No atmosphere, above its top, or no air density.</summary>
    NoAtmosphere,

    /// <summary>In the air but touching ground or water.</summary>
    GroundContact,

    /// <summary>In free flight inside an atmosphere: <see cref="FlightSample.Stream"/> is valid.</summary>
    InAtmosphere,
}

/// <summary>One vehicle's flight state for one frame (main thread). Holds game references for this frame only.</summary>
internal struct FlightSample
{
    public IParentBody? Body;
    public PhysicalAtmosphere? Atmosphere;

    /// <summary>Barometric altitude above the mean radius, m.</summary>
    public double Altitude;

    /// <summary>Free stream; valid when the status is not <see cref="FlightStatus.NoAtmosphere"/>.</summary>
    public FreeStream Stream;

    /// <summary>The vehicle's velocity through the air in the body's inertial axes (CCI), m/s; zero when it has
    /// none. <see cref="FlightSampler.AirVelocityAsmb"/> turns it into assembly axes for a vehicle that needs it.</summary>
    public double3 AirVelocityCci;

    /// <summary>|air-relative velocity|, m/s.</summary>
    public double AirSpeed;

    /// <summary>True when ρ, p, T and a came from the physics solver's environment rather than the pure model.</summary>
    public bool FromPhysics;
}

/// <summary>
/// The recommended data path of research/atmosphere-data.md: body from <c>vehicle.Parent</c>, the atmosphere
/// re-fetched every frame, the solver's environment values only when they belong to that body, the pure model
/// otherwise; air-relative velocity rotated from CCI into assembly axes. Allocation-free.
/// </summary>
/// <remarks>This runs for every vehicle of the star system in every frame, and nearly all of them are nowhere near
/// glowing, so it is laid out for them: <see cref="NotFlyingInAir"/> turns away a landed craft and a craft in space
/// before anything is sampled, and the rotation into assembly axes is left until a vehicle has passed the speed test
/// (<see cref="AirVelocityAsmb"/>).</remarks>
/// <remarks>Members used (KSA 5949): <c>Vehicle.Parent</c> (Vehicle.cs:438, = Orbit.Parent),
/// <c>IParentBody.GetPhysicalAtmosphere()</c> (IParentBody.cs:59), <c>PhysicalAtmosphere.Height</c> (:20) and
/// <c>ComputeConditionsAtAltitude(double)</c> (:91, immutable, no clamp above Height), <c>Vehicle.GetBarometricAltitude()</c>
/// (:4259), <c>ref readonly PhysicsEnvironment Vehicle.PhysicsEnvironment</c> (:636; <c>ClosestParent</c>,
/// <c>AtmosphericDensity/Pressure/Temperature</c>, <c>SpeedOfSound</c> are fields, floats),
/// <c>AtmosphericMixture.ComputeSpeedOfSound(double)</c> (:43), <c>Vehicle.GetSurfaceVelocityCci()</c> (:3202, co-rotating
/// air), <c>Celestial.GetCci2Cce()</c> via IParentBody (:51), <c>Vehicle.Body2Cce</c> (:569, Body and Asmb share axes),
/// Brutal.Numerics <c>double3.Transform(double3, doubleQuat)</c> and <c>doubleQuat.Inverse</c>,
/// <c>Vehicle.Situation</c> (:642) with <c>SituationEx.HasAnyContact</c>.</remarks>
internal static class FlightSampler
{
    /// <summary>
    /// True when <see cref="Sample"/> would answer <see cref="FlightStatus.NoAtmosphere"/> because the vehicle's body
    /// has no atmosphere or the vehicle is above it: the same test on the same values, and nothing else.
    /// </summary>
    internal static bool OutsideAtmosphere(Vehicle vehicle)
    {
        PhysicalAtmosphere? atmosphere = vehicle.Parent.GetPhysicalAtmosphere();
        return atmosphere is null || !(atmosphere.Height > 0.0) || !(vehicle.GetBarometricAltitude() < atmosphere.Height);
    }

    /// <summary>
    /// True when <see cref="Sample"/> would not answer <see cref="FlightStatus.InAtmosphere"/>: the vehicle touches
    /// ground or water, which is one field of it, or is outside an atmosphere. The tests of Sample on the same values,
    /// the cheapest first, and nothing else: a base of landed craft costs a frame one read each.
    /// </summary>
    internal static bool NotFlyingInAir(Vehicle vehicle) => vehicle.Situation.HasAnyContact() || OutsideAtmosphere(vehicle);

    /// <summary>The vehicle's velocity through the air in assembly axes, m/s (the airflow is its negation); zero
    /// when the sample has none.</summary>
    internal static Vector3 AirVelocityAsmb(Vehicle vehicle, in FlightSample sample)
    {
        if (!(sample.AirSpeed > 0.0) || sample.Body is not { } body) return default;
        // Brutal's double3.Transform(v, q) is q v q* (the same rotation as KSA's Double3Ex.Transform, whose overload set
        // would need a BepuUtilities reference).
        double3 airCce = double3.Transform(sample.AirVelocityCci, body.GetCci2Cce());
        double3 airAsmb = double3.Transform(airCce, doubleQuat.Inverse(vehicle.Body2Cce));
        return new Vector3((float)airAsmb.X, (float)airAsmb.Y, (float)airAsmb.Z);
    }

    internal static FlightStatus Sample(Vehicle vehicle, out FlightSample sample)
    {
        sample = default;
        IParentBody body = vehicle.Parent;
        sample.Body = body;

        double3 airCci = vehicle.GetSurfaceVelocityCci();
        double speed = airCci.Length();
        if (double.IsFinite(speed) && speed > 0.0)
        {
            sample.AirVelocityCci = airCci;
            sample.AirSpeed = speed;
        }

        PhysicalAtmosphere? atmosphere = body.GetPhysicalAtmosphere();
        sample.Atmosphere = atmosphere;
        double altitude = vehicle.GetBarometricAltitude();
        sample.Altitude = altitude;
        if (atmosphere is null || !(atmosphere.Height > 0.0) || !(altitude < atmosphere.Height)) return FlightStatus.NoAtmosphere;

        double density, pressure, temperature, soundSpeed;
        ref readonly PhysicsEnvironment environment = ref vehicle.PhysicsEnvironment;
        if (ReferenceEquals(environment.ClosestParent, body) && environment.AtmosphericDensity > 0f
            && float.IsFinite(environment.AtmosphericDensity) && environment.AtmosphericTemperature > 0f
            && environment.SpeedOfSound > 0f)
        {
            density = environment.AtmosphericDensity;
            pressure = environment.AtmosphericPressure;
            temperature = environment.AtmosphericTemperature;
            soundSpeed = environment.SpeedOfSound;
            sample.FromPhysics = true;
        }
        else
        {
            AtmosphericConditions conditions = atmosphere.ComputeConditionsAtAltitude(Math.Max(altitude, 0.0));
            density = conditions.Density;
            pressure = conditions.Pressure;
            temperature = conditions.Temperature;
            soundSpeed = atmosphere.Mixture.ComputeSpeedOfSound(temperature);
        }

        if (!(density > 0.0) || !double.IsFinite(density)) return FlightStatus.NoAtmosphere;
        sample.Stream = new FreeStream(density, pressure, temperature, soundSpeed, sample.AirSpeed);
        return vehicle.Situation.HasAnyContact() ? FlightStatus.GroundContact : FlightStatus.InAtmosphere;
    }
}
