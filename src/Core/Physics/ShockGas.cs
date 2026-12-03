namespace FallingStar.Physics;

/// <summary>Equilibrium gas state behind the shock: temperature (K) and density (kg/m^3).</summary>
public readonly record struct ShockGasState(double Temperature, double Density);

/// <summary>
/// Thermodynamics of the post-shock gas. At runtime the game's per-atmosphere equilibrium table implements it;
/// <see cref="StaircaseShockGas"/> is the pure fallback. Implementations must be allocation-free and must not throw.
/// </summary>
public interface IShockGas
{
    /// <summary>Frozen specific enthalpy at <paramref name="temperature"/>, J/kg, zero at 0 K.</summary>
    double FrozenEnthalpy(double temperature);

    /// <summary>Post-shock equilibrium state at stagnation enthalpy (J/kg) and pressure (Pa).</summary>
    ShockGasState Equilibrium(double enthalpy, double pressure);
}

/// <summary>
/// The "staircase" equilibrium model (entry-physics 3.1 and 3.2): frozen heat capacity plus dissociation and
/// ionization sinks, each switching on logistically around a pressure-dependent half-reaction temperature. The
/// temperature solve is a safeguarded Newton iteration (typically 5 to 12 steps, about ten exponentials each);
/// no allocation, thread-safe. Accuracy against full Cantera equilibrium: a few percent in T, under 10 % in density
/// for air, Mars, Titan and H2-He mixtures.
/// </summary>
public sealed class StaircaseShockGas : IShockGas
{
    private const double MinTemperature = 1.0;
    private const double MaxTemperature = 2.0e6;
    private const double MinPressureAtm = 1.0e-8;
    private const double MaxPressureAtm = 1.0e4;

    private readonly AtmosphereModel atmosphere;

    public StaircaseShockGas(AtmosphereModel atmosphere)
    {
        this.atmosphere = atmosphere ?? AtmosphereModel.Create(string.Empty, []);
    }

    /// <summary>The mixture this gas describes.</summary>
    public AtmosphereModel Atmosphere => atmosphere;

    /// <inheritdoc />
    public double FrozenEnthalpy(double temperature)
    {
        return double.IsFinite(temperature) && temperature > 0.0
            ? atmosphere.FrozenHeatCapacity * Math.Min(temperature, MaxTemperature)
            : 0.0;
    }

    /// <inheritdoc />
    public ShockGasState Equilibrium(double enthalpy, double pressure)
    {
        if (!(enthalpy > 0.0) || atmosphere.IsEmpty)
        {
            return default;
        }

        double molarMass = atmosphere.MolarMass;
        double target = Math.Min(enthalpy, 1.0e13) * molarMass;
        double pressureAtm = double.IsFinite(pressure) && pressure > 0.0
            ? Math.Clamp(pressure / 101325.0, MinPressureAtm, MaxPressureAtm)
            : MinPressureAtm;
        double lnP = Math.Log(pressureAtm);
        double temperature = SolveTemperature(target, lnP);
        double particles = Particles(temperature, lnP);
        double density = double.IsFinite(pressure) && pressure > 0.0
            ? pressure * molarMass / (particles * AtmosphereModel.GasConstant * temperature)
            : 0.0;
        return new ShockGasState(temperature, double.IsFinite(density) ? density : 0.0);
    }

    /// <summary>Particles per initial particle, nu = 1 + sum dn alpha (entry-physics 3.2).</summary>
    public double ParticleRatio(double temperature, double pressure)
    {
        if (!(temperature > 0.0) || !double.IsFinite(temperature))
        {
            return 1.0;
        }

        double pressureAtm = double.IsFinite(pressure) && pressure > 0.0
            ? Math.Clamp(pressure / 101325.0, MinPressureAtm, MaxPressureAtm)
            : MinPressureAtm;
        return Particles(temperature, Math.Log(pressureAtm));
    }

    /// <summary>Molar enthalpy of the initial mixture at T (J/mol) and its derivative in T.</summary>
    private double Enthalpy(double temperature, double lnP, out double slope)
    {
        double cp0 = atmosphere.MolarHeatCapacity;
        double h = cp0 * temperature;
        slope = cp0;
        StaircaseSink[] sinks = atmosphere.Sinks;
        for (int i = 0; i < sinks.Length; i++)
        {
            StaircaseSink sink = sinks[i];
            double half = sink.HalfTemperature(lnP);
            double width = StaircaseSink.Width * half;
            double alpha = AtmosphereModel.Logistic((temperature - half) / width);
            double absorbed = sink.Energy + sink.HeatCapacity * temperature;
            h += alpha * absorbed;
            slope += alpha * sink.HeatCapacity + absorbed * alpha * (1.0 - alpha) / width;
        }

        return h;
    }

    private double Particles(double temperature, double lnP)
    {
        double nu = 1.0;
        StaircaseSink[] sinks = atmosphere.Sinks;
        for (int i = 0; i < sinks.Length; i++)
        {
            StaircaseSink sink = sinks[i];
            double half = sink.HalfTemperature(lnP);
            nu += sink.Particles * AtmosphereModel.Logistic((temperature - half) / (StaircaseSink.Width * half));
        }

        return nu;
    }

    /// <summary>Solves h(T) = target (J/mol) by Newton's method kept inside a shrinking bisection bracket.</summary>
    private double SolveTemperature(double target, double lnP)
    {
        double cp0 = atmosphere.MolarHeatCapacity;
        double sinkEnergy = 0.0, sinkHeatCapacity = 0.0;
        foreach (StaircaseSink sink in atmosphere.Sinks)
        {
            sinkEnergy += sink.Energy;
            sinkHeatCapacity += sink.HeatCapacity;
        }

        // h(T) >= cp0 T bounds T from above; h(T) <= (cp0 + sum dcp) T + sum E bounds it from below.
        double high = Math.Clamp(target / cp0, MinTemperature, MaxTemperature);
        double low = Math.Clamp((target - sinkEnergy) / (cp0 + sinkHeatCapacity), MinTemperature, high);
        if (Enthalpy(high, lnP, out _) <= target)
        {
            return high;
        }

        if (Enthalpy(low, lnP, out _) >= target)
        {
            return low;
        }

        double temperature = 0.5 * (low + high);
        for (int iteration = 0; iteration < 100; iteration++)
        {
            double residual = Enthalpy(temperature, lnP, out double slope) - target;
            if (residual > 0.0)
            {
                high = temperature;
            }
            else
            {
                low = temperature;
            }

            double next = slope > 0.0 ? temperature - residual / slope : double.NaN;
            if (!(next > low && next < high))
            {
                next = 0.5 * (low + high);
            }

            if (Math.Abs(next - temperature) <= 1.0e-7 * temperature || high - low <= 1.0e-9 * high)
            {
                return next;
            }

            temperature = next;
        }

        return temperature;
    }
}
