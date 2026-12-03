using FallingStar.Physics;

namespace FallingStar.TestSupport;

/// <summary>
/// Atmosphere compositions and named flight cases shared by the checks and the preview tools.
/// Game mixtures are verbatim from <c>Core/Atmospheres.xml</c> (docs/research/atmosphere-data.md 3.1); the
/// "Research" mixtures are the ones entry-physics.md used for its sanity tables (7.5).
/// </summary>
public static class AtmosphereFixtures
{
    public static readonly GasComponent[] Earth =
        [new("N2", 0.780793), new("O2", 0.209447), new("Ar", 0.009339), new("CO2", 0.000420)];

    public static readonly GasComponent[] Venus =
    [
        new("CO2", 0.964752), new("N2", 0.034991), new("SO2", 1.4996e-4), new("Ar", 6.998e-5), new("H2O", 1.999e-5),
        new("CO", 1.700e-5),
    ];

    public static readonly GasComponent[] Mars =
        [new("CO2", 0.952429), new("N2", 0.025939), new("Ar", 0.019429), new("O2", 0.0016024), new("CO", 6.009e-4)];

    public static readonly GasComponent[] Jupiter = [new("H2", 0.862), new("He", 0.136), new("CH4", 0.002)];

    public static readonly GasComponent[] Saturn = [new("H2", 0.935468), new("He", 0.060030), new("CH4", 0.004502)];

    public static readonly GasComponent[] Uranus = [new("H2", 0.8471), new("He", 0.152), new("CH4", 0.0009)];

    public static readonly GasComponent[] Neptune = [new("H2", 0.80885), new("He", 0.19), new("CH4", 0.00115)];

    public static readonly GasComponent[] Titan = [new("N2", 0.942481), new("CH4", 0.056529), new("H2", 9.905e-4)];

    /// <summary>entry-physics 1.1 / 7.5 air: 78.08 % N2, 20.95 % O2, 0.93 % Ar.</summary>
    public static readonly GasComponent[] ResearchAir = [new("N2", 0.7808), new("O2", 0.2095), new("Ar", 0.0093)];

    /// <summary>entry-physics Mars: 95.32 % CO2, 2.7 % N2, 1.6 % Ar, 0.13 % O2.</summary>
    public static readonly GasComponent[] ResearchMars = [new("CO2", 0.9532), new("N2", 0.027), new("Ar", 0.016), new("O2", 0.0013)];

    /// <summary>Huygens composition (Johnston et al.): N2/CH4/Ar 0.9699/0.0230/0.0071.</summary>
    public static readonly GasComponent[] Huygens = [new("N2", 0.9699), new("CH4", 0.0230), new("Ar", 0.0071)];

    /// <summary>Galileo composition: 86.4 % H2, 13.6 % He.</summary>
    public static readonly GasComponent[] ResearchJupiter = [new("H2", 0.864), new("He", 0.136)];

    /// <summary>entry-physics Venus (Pioneer Venus): 96.5 % CO2, 3.5 % N2.</summary>
    public static readonly GasComponent[] ResearchVenus = [new("CO2", 0.965), new("N2", 0.035)];

    /// <summary>entry-physics Uranus: 82.5 % H2, 15.2 % He, 2.3 % CH4 (uniform methane, an upper bound).</summary>
    public static readonly GasComponent[] ResearchUranus = [new("H2", 0.825), new("He", 0.152), new("CH4", 0.023)];

    /// <summary>The eight game atmospheres with plasma-relevant densities, by name.</summary>
    public static IReadOnlyList<(string Name, GasComponent[] Components)> GameMixtures { get; } =
    [
        ("Earth", Earth), ("Mars", Mars), ("Venus", Venus), ("Titan", Titan),
        ("Jupiter", Jupiter), ("Saturn", Saturn), ("Uranus", Uranus), ("Neptune", Neptune),
    ];

    /// <summary>Composition by name (game mixtures and the research mixtures above).</summary>
    public static GasComponent[] Composition(string name) => name switch
    {
        "Earth" => Earth,
        "Venus" => Venus,
        "Mars" => Mars,
        "Jupiter" => Jupiter,
        "Saturn" => Saturn,
        "Uranus" => Uranus,
        "Neptune" => Neptune,
        "Titan" => Titan,
        "ResearchAir" => ResearchAir,
        "ResearchMars" => ResearchMars,
        "Huygens" => Huygens,
        "ResearchJupiter" => ResearchJupiter,
        "ResearchVenus" => ResearchVenus,
        "ResearchUranus" => ResearchUranus,
        _ => throw new ArgumentException($"Unknown fixture atmosphere '{name}'.", nameof(name)),
    };

    /// <summary>Builds the model for a named composition.</summary>
    public static AtmosphereModel Model(string name) => AtmosphereModel.Create(name, Composition(name));

    /// <summary>Specific gas constant (J/(kg K)) and low-temperature ratio of specific heats per game atmosphere
    /// (atmosphere-data.md 3.1), for deriving pressure and speed of sound.</summary>
    private static (double GasConstant, double Gamma) Gas(string atmosphere) => atmosphere switch
    {
        "Earth" => (287.04, 1.40),
        "Mars" => (191.20, 1.30),
        "Venus" => (191.35, 1.30),
        "Titan" => (304.44, 1.40),
        "Jupiter" => (3592.9, 1.45),
        _ => (287.04, 1.40),
    };

    /// <summary>
    /// The named flight cases of DESIGN 4.5 and the matching rows of entry-physics 7.5. Densities and temperatures
    /// are those of the research tables; pressure and speed of sound follow from the game mixture's gas constant.
    /// </summary>
    public static IReadOnlyList<FlightCase> FlightCases { get; } =
    [
        Case("earth-70km", "Earth", "Earth, 7.5 km/s at 70 km (Shuttle peak heating)", 7500, 8.283e-5, 220.0, 1.0),
        Case("earth-85km", "Earth", "Earth, 7.5 km/s at 85 km (Shuttle early glow)", 7500, 8.2e-6, 189.0, 1.0),
        Case("earth-100km-onset", "Earth", "Earth, 7.4 km/s at 100 km (Starship onset)", 7400, 5.604e-7, 195.0, 4.5),
        Case("earth-55km-mach13", "Earth", "Earth, 4.3 km/s at 55 km (Starship, Mach 13)", 4300, 5.7e-4, 260.0, 4.5),
        Case("earth-60km-lunar", "Earth", "Earth, 10.5 km/s at 60 km (Apollo lunar return)", 10500, 3.097e-4, 247.0, 4.69),
        Case("earth-2kms-30km", "Earth", "Earth, 2 km/s at 30 km", 2000, 1.841e-2, 227.0, 0.5),
        Case("earth-2kms-50km", "Earth", "Earth, 2 km/s at 50 km", 2000, 1.027e-3, 271.0, 0.5),
        Case("earth-3kms-40km", "Earth", "Earth, 3 km/s at 40 km", 3000, 3.996e-3, 250.0, 0.5),
        Case("mars-30km", "Mars", "Mars, 5.5 km/s at 30 km", 5500, 1.34e-3, 183.0, 1.0),
        Case("titan-huygens", "Titan", "Titan, 5.1 km/s (Huygens peak heating)", 5126, 2.96e-4, 176.6, 1.35),
        Case("jupiter-15kms", "Jupiter", "Jupiter, 15 km/s", 15000, 1.0e-4, 160.0, 1.0),
        Case("jupiter-galileo-peak", "Jupiter", "Jupiter, 38.6 km/s at 120 km (Galileo peak heating)", 38617, 5.56e-4, 153.6, 0.222),
        Case("jupiter-galileo-190km", "Jupiter", "Jupiter, 47.0 km/s at 190 km (Galileo first contact)", 46951, 3.16e-5, 165.0, 0.222),
    ];

    /// <summary>Finds a flight case by name.</summary>
    public static FlightCase Flight(string name)
    {
        foreach (FlightCase flight in FlightCases)
        {
            if (flight.Name == name)
            {
                return flight;
            }
        }

        throw new ArgumentException($"Unknown flight case '{name}'.", nameof(name));
    }

    /// <summary>A free stream for a named atmosphere at a density, temperature and speed.</summary>
    public static FreeStream Stream(string atmosphere, double density, double temperature, double speed)
    {
        (double gasConstant, double gamma) = Gas(atmosphere);
        return new FreeStream(density, density * gasConstant * temperature, temperature, Math.Sqrt(gamma * gasConstant * temperature), speed);
    }

    private static FlightCase Case(string name, string atmosphere, string description, double speed, double density, double temperature, double noseRadius)
    {
        FreeStream stream = Stream(atmosphere, density, temperature, speed);
        return new FlightCase(name, atmosphere, description, stream.Density, stream.Pressure, stream.Temperature, stream.SpeedOfSound, stream.Speed, noseRadius);
    }
}

/// <summary>A named flight condition: free stream (SI) and effective nose radius (m).</summary>
public sealed record FlightCase(
    string Name,
    string Atmosphere,
    string Description,
    double Density,
    double Pressure,
    double Temperature,
    double SpeedOfSound,
    double Speed,
    double NoseRadius)
{
    public FreeStream Stream => new(Density, Pressure, Temperature, SpeedOfSound, Speed);
}
