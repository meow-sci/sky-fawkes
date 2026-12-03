using System.Numerics;

namespace FallingStar.Physics;

/// <summary>
/// Free-stream state at the vehicle: density (kg/m^3), static pressure (Pa), temperature (K), speed of sound (m/s)
/// and air-relative speed (m/s).
/// </summary>
public readonly record struct FreeStream(double Density, double Pressure, double Temperature, double SpeedOfSound, double Speed);

/// <summary>Result of <see cref="EntryModel.Evaluate"/> (DESIGN 4.3); every field is finite.</summary>
/// <param name="Mach">Free-stream Mach number.</param>
/// <param name="ShockTemperature">Equilibrium temperature behind the shock, K (the frozen stagnation temperature
/// below Mach 2.5, where no shock-gas solve runs).</param>
/// <param name="DensityRatio">epsilon = rho_inf / rho_shock, 0..1.</param>
/// <param name="PostShockPressure">p + rho V^2, Pa.</param>
/// <param name="EmissionLog10">log10 of the emission sum S (floored at -40).</param>
/// <param name="Tint">Shock-layer colour: linear RGB, max-normalised (white when nothing emits).</param>
/// <param name="LuminosityLog">L = log10(rho R_n / M * S) (floored at -40).</param>
/// <param name="Brightness">B = saturate((L - L0)/(L1 - L0)), 0..1.</param>
/// <param name="ConvectiveHeatFlux">Stagnation convective heating in the hot-wall form, W/m^2.</param>
/// <param name="WallEquilibriumTemperature">Radiative-equilibrium wall temperature for that heating, K, clamped to
/// the shock temperature and 3800 K. The caller lags the wall toward it with <see cref="WallModel.Advance"/>.</param>
/// <param name="Standoff">Physical shock standoff 0.78 epsilon R_n, m.</param>
/// <param name="MeanFreePath">Free-stream mean free path, m.</param>
/// <param name="Rarefaction">3 lambda / (standoff + 3 lambda), 0..1.</param>
/// <param name="HasPlasma">True when the shock layer emits above the visibility floor L0 (B &gt; 0).</param>
public readonly record struct EntryState(
    double Mach,
    double ShockTemperature,
    double DensityRatio,
    double PostShockPressure,
    double EmissionLog10,
    Vector3 Tint,
    double LuminosityLog,
    double Brightness,
    double ConvectiveHeatFlux,
    double WallEquilibriumTemperature,
    double Standoff,
    double MeanFreePath,
    double Rarefaction,
    bool HasPlasma)
{
    /// <summary>The state for vacuum, rest or nonsense input: nothing happens.</summary>
    public static EntryState None => new(0, 0, 0, 0, LogFloor, Vector3.One, LogFloor, 0, 0, 0, 0, 0, 0, false);

    internal const double LogFloor = -40.0;
}

/// <summary>
/// The per-frame entry model of DESIGN 4.3 and entry-physics 7: shock-layer state, emission, brightness, heating,
/// wall equilibrium, standoff and rarefaction. Pure, allocation-free and thread-safe; never throws.
/// Cost: one shock-gas solve (about 100 to 200 exponentials for the staircase gas, one table lookup at runtime) plus
/// about 20 exponentials for the emission sum, so a few microseconds.
/// </summary>
public static class EntryModel
{
    /// <summary>No plasma maths runs below this Mach number (DESIGN 4.3 step 2).</summary>
    public const double MinPlasmaMach = 2.5;

    /// <summary>No plasma maths runs below this shock temperature, K.</summary>
    public const double MinPlasmaTemperature = 2000.0;

    /// <summary>Standoff over (epsilon R_n) for a sphere in dissociating gas (entry-physics 3.3).</summary>
    public const double StandoffFactor = 0.78;

    /// <summary>Hull emissivity for the radiative equilibrium (entry-physics 6).</summary>
    public const double WallEmissivity = 0.85;

    /// <summary>Carbon/ablator surface limit of the wall temperature, K (entry-physics 6, ESTIMATE).</summary>
    public const double MaxWallTemperature = 3800.0;

    /// <summary>Stefan-Boltzmann constant, W/(m^2 K^4).</summary>
    public const double StefanBoltzmann = 5.670374419e-8;

    /// <summary>Avogadro constant, 1/mol.</summary>
    public const double Avogadro = 6.02214076e23;

    /// <summary>Above this shock temperature (K) the tint blends toward the blackbody colour of T_s ...</summary>
    public const double ContinuumOnset = 9000.0;

    /// <summary>... reaching it fully this many kelvin later (entry-physics 5.1, ESTIMATE).</summary>
    public const double ContinuumRange = 7000.0;

    // Input sanity limits: anything beyond is clamped (density, speed, temperature) or treated as nonsense.
    private const double MaxDensity = 1.0e4;
    private const double MaxSpeed = 3.0e5;
    private const double MaxTemperature = 1.0e5;
    private const double MaxMeanFreePath = 1.0e9;

    /// <summary>
    /// Evaluates the entry state for one vehicle and frame.
    /// </summary>
    /// <param name="stream">Free-stream state. Density, speed or nose radius that is zero, negative or not finite
    /// gives <see cref="EntryState.None"/>; a missing pressure, temperature or speed of sound is derived from the
    /// others.</param>
    /// <param name="atmosphere">Mixture constants.</param>
    /// <param name="gas">Post-shock gas; null uses the mixture's <see cref="AtmosphereModel.Staircase"/>.</param>
    /// <param name="noseRadius">Effective nose radius, m (<see cref="PlasmaLookSolver.NoseRadius"/>).</param>
    /// <param name="wallTemperature">Current (lagged) wall temperature, K, for the hot-wall heating factor.</param>
    public static EntryState Evaluate(in FreeStream stream, AtmosphereModel atmosphere, IShockGas gas, double noseRadius, double wallTemperature)
    {
        if (atmosphere is null || atmosphere.IsEmpty)
        {
            return EntryState.None;
        }

        double rho = stream.Density;
        double speed = stream.Speed;
        if (!(rho > 0.0) || !(speed > 0.0) || !(noseRadius > 0.0) || !double.IsFinite(noseRadius))
        {
            return EntryState.None;
        }

        gas ??= atmosphere.Staircase;
        rho = Math.Min(rho, MaxDensity);
        speed = Math.Min(speed, MaxSpeed);
        double rn = Math.Clamp(noseRadius, 1.0e-4, 1.0e4);
        double molarMass = atmosphere.MolarMass;
        double gasConstant = atmosphere.SpecificGasConstant;
        double cp = atmosphere.FrozenHeatCapacity;

        double temperature = stream.Temperature;
        double pressure = stream.Pressure;
        if (!(temperature > 0.0) || !double.IsFinite(temperature))
        {
            temperature = double.IsFinite(pressure) && pressure > 0.0 ? pressure / (rho * gasConstant) : 200.0;
        }

        temperature = Math.Clamp(temperature, 1.0, MaxTemperature);
        if (!(pressure > 0.0) || !double.IsFinite(pressure))
        {
            pressure = rho * gasConstant * temperature;
        }

        double soundSpeed = stream.SpeedOfSound;
        if (!(soundSpeed > 0.0) || !double.IsFinite(soundSpeed))
        {
            soundSpeed = Math.Sqrt(atmosphere.ColdGamma * gasConstant * temperature);
        }

        double mach = Math.Min(speed / Math.Max(soundSpeed, 1.0e-3), 1.0e6);
        double kinetic = 0.5 * speed * speed;
        double dynamic = rho * speed * speed;
        double shockPressure = Math.Min(pressure + dynamic, 1.0e12);
        double wall = double.IsFinite(wallTemperature) ? Math.Clamp(wallTemperature, 0.0, 1.0e4) : 0.0;

        // Step 6: Sutton-Graves stagnation heating in the hot-wall form.
        double freeEnthalpy = kinetic + cp * temperature;
        double hotWall = Math.Max(0.0, 1.0 - cp * wall / freeEnthalpy);
        double heatFlux = atmosphere.SuttonGravesConstant * Math.Sqrt(rho / rn) * speed * speed * speed * hotWall;

        // Steps 1 and 2: stagnation enthalpy, equilibrium shock temperature and density ratio.
        double shockTemperature;
        double epsilon;
        bool solved = mach >= MinPlasmaMach;
        if (solved)
        {
            double frozen = gas.FrozenEnthalpy(temperature);
            if (!double.IsFinite(frozen) || frozen < 0.0)
            {
                frozen = cp * temperature;
            }

            ShockGasState state = gas.Equilibrium(frozen + kinetic, shockPressure);
            shockTemperature = double.IsFinite(state.Temperature) ? Math.Clamp(state.Temperature, 0.0, 1.0e7) : 0.0;
            double atShockPressure = state.Density > 0.0 && double.IsFinite(state.Density) ? rho / state.Density : 0.0;
            epsilon = MomentumDensityRatio(atShockPressure, pressure / dynamic);
        }
        else
        {
            // Below Mach 2.5: frozen total temperature and the perfect-gas normal-shock density ratio.
            shockTemperature = temperature + kinetic / cp;
            double gamma = atmosphere.ColdGamma;
            double m2 = Math.Max(mach * mach, 1.0);
            epsilon = Math.Clamp((gamma - 1.0) / (gamma + 1.0) + 2.0 / ((gamma + 1.0) * m2), 0.0, 1.0);
        }

        // Step 7: radiative-equilibrium wall temperature, clamped.
        double radiative = Math.Pow(heatFlux / (WallEmissivity * StefanBoltzmann), 0.25);
        double wallEquilibrium = Math.Max(0.0, Math.Min(radiative, Math.Min(shockTemperature, MaxWallTemperature)));
        if (!double.IsFinite(wallEquilibrium))
        {
            wallEquilibrium = 0.0;
        }

        // Steps 3 to 5: dissociation gates, emission sum and tint, brightness.
        double emissionLog = EntryState.LogFloor;
        double luminosityLog = EntryState.LogFloor;
        double brightness = 0.0;
        Vector3 tint = Vector3.One;
        if (solved && shockTemperature >= MinPlasmaTemperature)
        {
            double pressureAtm = Math.Clamp(shockPressure / 101325.0, 1.0e-8, 1.0e4);
            double sum = atmosphere.Emission(shockTemperature, pressureAtm, out Vector3 modeTint);
            double continuum = Math.Clamp((shockTemperature - ContinuumOnset) / ContinuumRange, 0.0, 1.0);
            tint = ColorMath.MaxNormalize(Vector3.Lerp(modeTint, Blackbody.Color(shockTemperature), (float)continuum), Vector3.One);
            if (sum > 0.0)
            {
                emissionLog = Math.Max(Math.Log10(sum), EntryState.LogFloor);
                luminosityLog = Math.Max(Math.Log10(rho * rn / molarMass) + emissionLog, EntryState.LogFloor);
                brightness = Math.Clamp(
                    (luminosityLog - LookTuning.BrightnessFloorLog) / (LookTuning.BrightnessCeilingLog - LookTuning.BrightnessFloorLog),
                    0.0,
                    1.0);
            }
        }

        // Step 8: standoff, mean free path, rarefaction.
        double standoff = StandoffFactor * epsilon * rn;
        double d = atmosphere.CollisionDiameter;
        double meanFreePath = Math.Min(molarMass / (Math.Sqrt(2.0) * Math.PI * d * d * Avogadro * rho), MaxMeanFreePath);
        double blur = 3.0 * meanFreePath;
        double rarefaction = standoff + blur > 0.0 ? blur / (standoff + blur) : 0.0;

        return new EntryState(
            mach,
            shockTemperature,
            epsilon,
            shockPressure,
            emissionLog,
            tint,
            luminosityLog,
            brightness,
            Finite(heatFlux),
            wallEquilibrium,
            Finite(standoff),
            Finite(meanFreePath),
            Finite(rarefaction),
            brightness > 0.0);
    }

    /// <summary>
    /// The steady hot-wall radiative-equilibrium temperature (entry-physics 6): the root of
    /// eps sigma T^4 = q_cold max(0, 1 - c_p T/(V^2/2 + c_p T_inf)), clamped to the shock temperature and 3800 K.
    /// This is the temperature the lagged wall settles at; previews and checks use it directly.
    /// </summary>
    public static double SteadyWallTemperature(in FreeStream stream, AtmosphereModel atmosphere, IShockGas gas, double noseRadius)
    {
        EntryState cold = Evaluate(stream, atmosphere, gas, noseRadius, 0.0);
        double coldFlux = cold.ConvectiveHeatFlux;
        if (!(coldFlux > 0.0))
        {
            return 0.0;
        }

        double cap = Math.Min(cold.ShockTemperature, MaxWallTemperature);
        double cp = atmosphere.FrozenHeatCapacity;
        double speed = Math.Min(stream.Speed, MaxSpeed);
        double temperature = double.IsFinite(stream.Temperature) && stream.Temperature > 0.0
            ? Math.Min(stream.Temperature, MaxTemperature)
            : 200.0;
        double freeEnthalpy = 0.5 * speed * speed + cp * temperature;
        double low = 0.0, high = Math.Max(cap, 0.0);
        if (Residual(high) <= 0.0)
        {
            return high;
        }

        for (int i = 0; i < 60; i++)
        {
            double mid = 0.5 * (low + high);
            if (Residual(mid) > 0.0)
            {
                high = mid;
            }
            else
            {
                low = mid;
            }
        }

        return 0.5 * (low + high);

        double Residual(double t) =>
            WallEmissivity * StefanBoltzmann * t * t * t * t - coldFlux * Math.Max(0.0, 1.0 - cp * t / freeEnthalpy);
    }

    /// <summary>
    /// Density ratio behind a normal shock from the one the shock gas gives at p + rho V^2. Normal-shock momentum puts
    /// the post-shock static pressure at p + rho V^2 (1 - eps), so at the same temperature
    /// eps (P + 1 - eps) = eps0 (P + 1) with P = p / (rho V^2): the quadratic of entry-physics 3.2
    /// (eps = (1 - sqrt(1 - 4c))/2 for P = 0). Matters at low speed: 0.136 becomes 0.162 at 2 km/s.
    /// </summary>
    private static double MomentumDensityRatio(double atShockPressure, double pressureRatio)
    {
        if (!(atShockPressure > 0.0) || !double.IsFinite(atShockPressure))
        {
            return 0.0;
        }

        double total = 1.0 + (double.IsFinite(pressureRatio) ? Math.Clamp(pressureRatio, 0.0, 1.0e6) : 0.0);
        double discriminant = Math.Max(total * total - 4.0 * atShockPressure * total, 0.0);
        return Math.Clamp(0.5 * (total - Math.Sqrt(discriminant)), 0.0, 1.0);
    }

    private static double Finite(double value) => double.IsFinite(value) ? value : 0.0;
}

/// <summary>Thermal lag of the hull toward its equilibrium temperature (DESIGN 4.3 step 7, entry-physics 6).</summary>
public static class WallModel
{
    /// <summary>Time constant while heating, s (simulation time).</summary>
    public const double HeatingTimeConstant = 8.0;

    /// <summary>Time constant while cooling, s (simulation time).</summary>
    public const double CoolingTimeConstant = 14.0;

    /// <summary>
    /// Moves the wall temperature toward the equilibrium one with an exact first-order step: it never overshoots,
    /// converges for any step length and ignores non-positive or non-finite steps. Non-finite temperatures are
    /// treated as 0 K (wall) or as "no change" (equilibrium).
    /// </summary>
    public static double Advance(double wallTemperature, double equilibriumTemperature, double dtSeconds)
    {
        double wall = double.IsFinite(wallTemperature) ? Math.Clamp(wallTemperature, 0.0, 1.0e4) : 0.0;
        if (!double.IsFinite(equilibriumTemperature) || !(dtSeconds > 0.0))
        {
            return wall;
        }

        double target = Math.Clamp(equilibriumTemperature, 0.0, 1.0e4);
        double tau = target > wall ? HeatingTimeConstant : CoolingTimeConstant;
        double blend = double.IsFinite(dtSeconds) ? -double.ExpM1(-dtSeconds / tau) : 1.0;
        return wall + (target - wall) * blend;
    }
}
