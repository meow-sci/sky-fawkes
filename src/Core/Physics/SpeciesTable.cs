using System.Numerics;

namespace FallingStar.Physics;

/// <summary>Which share of a parent species an emission mode needs (entry-physics 5.4).</summary>
internal enum EmissionGate : byte
{
    /// <summary>The molecule surviving: (1 - a1)^2.</summary>
    Molecule,

    /// <summary>Atoms from the first dissociation step: a1.</summary>
    Atom,

    /// <summary>The intermediate of a two-step breakdown (CO from CO2, CH from CH4): a1 (1 - a2)^2.</summary>
    Intermediate,

    /// <summary>Atoms from the second dissociation step: a2.</summary>
    Atom2,

    /// <summary>Always present (atoms, or bands that need no particular stage).</summary>
    Any,
}

/// <summary>
/// One dissociation step of a parent molecule (entry-physics 3.1). Energies are per parent molecule; heat capacities
/// are per parent molecule in units of R, with internal modes frozen at their high-temperature limit.
/// </summary>
/// <param name="EnergyEv">Energy absorbed by the step, eV per parent molecule.</param>
/// <param name="HalfTemperature">Temperature of half reaction at 1 atm (K).</param>
/// <param name="PressureSlope">b in 1/T_half(p) = 1/T_half(1 atm) - b ln(p / 1 atm), 1/K.</param>
/// <param name="ParticleGain">Particles added per parent molecule when the step completes.</param>
/// <param name="HeatCapacityAfter">c_p/R of the products per parent molecule.</param>
internal readonly record struct DissociationStep(
    double EnergyEv,
    double HalfTemperature,
    double PressureSlope,
    double ParticleGain,
    double HeatCapacityAfter);

/// <summary>One emission mode of a parent species (entry-physics 5.4).</summary>
/// <param name="Theta">Upper-level excitation energy over k_B (K).</param>
/// <param name="Efficiency">Relative visual efficiency, N2 bands = 1 (all ESTIMATE).</param>
/// <param name="Gate">Which share of the parent emits.</param>
/// <param name="Tint">Render tint, linear sRGB, max-normalised and softened.</param>
/// <param name="CarbonRadical">True for the carbon radicals (CH, CN, C2) whose weight is scaled by the mixture's
/// trace-carbon factor (<see cref="LookTuning.TraceCarbonReference"/>).</param>
internal readonly record struct EmissionMode(
    string Name,
    double Theta,
    double Efficiency,
    EmissionGate Gate,
    Vector3 Tint,
    bool CarbonRadical = false);

/// <summary>Everything the model knows about one gas species.</summary>
/// <param name="Formula">Canonical formula, also the lookup key.</param>
/// <param name="MolarMass">g/mol.</param>
/// <param name="HeatCapacity">Frozen c_p/R per molecule (entry-physics 3.1).</param>
/// <param name="SuttonGraves">Sutton-Graves K, kg s^-1 m^-1.5 atm^-0.5 (NASA TR R-376 Table II or eq. 42).</param>
/// <param name="CollisionDiameter">Lennard-Jones sigma, angstrom.</param>
/// <param name="Steps">Dissociation steps in order (empty for atoms).</param>
/// <param name="Atoms">Atoms per molecule after full breakdown, for the ionization sinks.</param>
/// <param name="Modes">Emission modes.</param>
/// <param name="Carbon">Carbon atoms per molecule that can become free carbon (CN, C2 sources).</param>
/// <param name="CarbonGate">Which dissociation progress frees that carbon: 1 = a1, 2 = a2.</param>
/// <param name="NitrogenSource">Nitrogen available to CN per molecule (entry-physics 5.4: 2 for N2, 1 for NH3).</param>
/// <param name="Hydrocarbon">True when the carbon is bound to hydrogen (CH4 and the like): its carbon makes the CN
/// afterglow in a nitrogen atmosphere, while carbon bound to oxygen (CO2, CO) does not.</param>
/// <param name="Afterglow">Low-excitation (afterglow) colour of the species, linear sRGB.</param>
/// <param name="Known">False for species built from a parsed formula with the documented fallbacks.</param>
internal sealed record SpeciesInfo(
    string Formula,
    double MolarMass,
    double HeatCapacity,
    double SuttonGraves,
    double CollisionDiameter,
    DissociationStep[] Steps,
    (string Element, int Count)[] Atoms,
    EmissionMode[] Modes,
    int Carbon,
    int CarbonGate,
    double NitrogenSource,
    bool Hydrocarbon,
    Vector3 Afterglow,
    bool Known);

/// <summary>
/// Species data for the fourteen gases the model knows (entry-physics 1.1, 3.1, 5.4) and the fallback rules for any
/// other formula. Values marked ESTIMATE in the research stay estimates here.
/// </summary>
internal static class SpeciesTable
{
    // Render tints shared by several modes (entry-physics 5.4, softened).
    private static readonly Vector3 N2Bands = new(1.00f, 0.22f, 0.32f);
    private static readonly Vector3 NitrogenLines = new(0.62f, 0.70f, 1.00f);
    private static readonly Vector3 OxygenLines = new(1.00f, 0.36f, 0.30f);
    private static readonly Vector3 OxygenContinuum = new(0.60f, 0.70f, 1.00f);
    private static readonly Vector3 CarbonOxygenBand = new(0.20f, 0.45f, 1.00f);
    private static readonly Vector3 CarbonOxygenLines = new(0.70f, 0.80f, 1.00f);
    private static readonly Vector3 Angstrom = new(0.25f, 0.60f, 1.00f);
    private static readonly Vector3 Balmer = new(0.95f, 0.25f, 1.00f);
    private static readonly Vector3 ChBand = new(0.35f, 0.20f, 1.00f);

    // Afterglow (low-excitation) colours, linear sRGB (DESIGN 4.4, entry-physics 5.3).
    private static readonly Vector3 AirAfterglow = new(1.00f, 0.55f, 0.17f);      // NO + O / N2 Lewis-Rayleigh
    private static readonly Vector3 CarbonAfterglow = new(0.20f, 0.45f, 1.00f);   // CO + O continuum, CO Angstrom
    private static readonly Vector3 BalmerPink = new(1.00f, 0.32f, 0.62f);        // H Balmer recombination

    /// <summary>Fallback emitter for species the table does not know (entry-physics 5.4, last row).</summary>
    internal static readonly EmissionMode FallbackMode = new("fallback", 130000.0, 1.0, EmissionGate.Any, new Vector3(0.80f, 0.80f, 1.00f));

    /// <summary>CN violet, made from free carbon and a nitrogen source (entry-physics 5.4 synergy emitter).</summary>
    internal static readonly EmissionMode CyanogenMode = new("CN violet", 37000.0, 2.0, EmissionGate.Any, new Vector3(0.40f, 0.15f, 1.00f), true);

    /// <summary>
    /// C2 Swan, made from two free carbons. Efficiency 0.01 instead of the research's 0.1: with 0.1 the 0.2 to 0.5 %
    /// methane of the game's gas giants glows green below 20 km/s, against DESIGN 4.5 and the research's own advice
    /// (entry-physics 7.5, note under the table).
    /// </summary>
    internal static readonly EmissionMode DicarbonMode = new("C2 Swan", 28800.0, 0.01, EmissionGate.Any, new Vector3(0.20f, 1.00f, 0.65f), true);

    /// <summary>Survival of CN against dissociation: D/k (K) and the temperature of half survival (K).</summary>
    internal const double CyanogenBondTheta = 89600.0;
    internal const double CyanogenSurvivalTemperature = 6500.0;

    /// <summary>Survival of C2 against dissociation: D/k (K) and the temperature of half survival (K).</summary>
    internal const double DicarbonBondTheta = 72000.0;
    internal const double DicarbonSurvivalTemperature = 5500.0;

    /// <summary>Red-violet afterglow of CN, made by hydrocarbon carbon in a nitrogen atmosphere (Titan).</summary>
    internal static readonly Vector3 CyanogenAfterglow = new(0.90f, 0.20f, 1.00f);

    /// <summary>Afterglow strength of the CN term per unit hydrocarbon-carbon mole fraction (relative to 1 per mole
    /// for every other species): CN outshines the nitrogen afterglow from a few percent of methane up.</summary>
    internal const double CyanogenAfterglowStrength = 40.0;

    /// <summary>Fallback Lennard-Jones diameter scale for unknown molecules (angstrom at 28 g/mol).</summary>
    private const double FallbackDiameter = 3.7;

    /// <summary>Energy per bond of the fallback dissociation step (eV) and its half-reaction temperature at 1 atm
    /// (entry-physics 3.1 fallback: T_half about 700 K per eV of bond energy, b about 1.5e-5).</summary>
    private const double FallbackBondEnergy = 4.5;
    private const double FallbackPressureSlope = 1.5e-5;

    private static readonly SpeciesInfo[] Table = BuildKnown();

    private static readonly Dictionary<string, SpeciesInfo> ByFormula = BuildIndex();

    /// <summary>The known species, in table order.</summary>
    internal static IReadOnlyList<SpeciesInfo> All => Table;

    /// <summary>Finds a known species by its canonical formula (exact first, then ignoring case).</summary>
    internal static SpeciesInfo? Find(string formula)
    {
        if (ByFormula.TryGetValue(formula, out SpeciesInfo? species))
        {
            return species;
        }

        foreach (SpeciesInfo candidate in Table)
        {
            if (string.Equals(candidate.Formula, formula, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// Builds a species for a formula outside the table with the documented fallbacks: molar mass from the parsed
    /// formula, K = 0.11 sqrt(M/28) clamped to 0.04..0.21, one diatomic-like dissociation step, the 130,000 K
    /// fallback emitter. An unparseable formula becomes a generic diatomic of 28 g/mol.
    /// </summary>
    internal static SpeciesInfo Fallback(string formula)
    {
        (string Element, int Count)[] atoms = ChemicalFormula.Parse(formula);
        double mass = 0.0;
        int atomCount = 0;
        int carbon = 0;
        int nitrogen = 0;
        int hydrogen = 0;
        foreach ((string element, int count) in atoms)
        {
            mass += Elements.Mass(element) * count;
            atomCount += count;
            if (element == "C") carbon += count;
            if (element == "N") nitrogen += count;
            if (element is "H" or "D" or "T") hydrogen += count;
        }

        if (atomCount == 0 || !(mass > 0.0))
        {
            // Nothing recognisable: a generic diatomic whose atoms ionize like a typical light element.
            atoms = [(Elements.Unknown, 2)];
            mass = 28.0;
            atomCount = 2;
        }

        double heatCapacity = atomCount switch
        {
            1 => 2.5,
            2 => 4.0,
            _ => Math.Min(3.5 + atomCount, 12.0),
        };

        DissociationStep[] steps = [];
        if (atomCount >= 2)
        {
            double bonds = atomCount - 1;
            steps =
            [
                new DissociationStep(
                    FallbackBondEnergy * bonds,
                    700.0 * FallbackBondEnergy,
                    FallbackPressureSlope,
                    bonds,
                    2.5 * atomCount),
            ];
        }

        double k = Math.Clamp(0.11 * Math.Sqrt(mass / 28.0), 0.04, 0.21);
        double sigma = Math.Clamp(FallbackDiameter * Math.Pow(mass / 28.0, 1.0 / 6.0), 2.5, 7.0);
        return new SpeciesInfo(
            formula,
            mass,
            heatCapacity,
            k,
            sigma,
            steps,
            atoms,
            [FallbackMode],
            carbon,
            1,
            nitrogen,
            carbon > 0 && hydrogen > 0,
            new Vector3(0.85f, 0.85f, 1.00f),
            Known: false);
    }

    private static Dictionary<string, SpeciesInfo> BuildIndex()
    {
        var index = new Dictionary<string, SpeciesInfo>(StringComparer.Ordinal);
        foreach (SpeciesInfo species in Table)
        {
            index[species.Formula] = species;
        }

        return index;
    }

    private static SpeciesInfo[] BuildKnown()
    {
        // Columns: formula, M (g/mol), c_p/R, Sutton-Graves K, LJ sigma (A); dissociation steps; atoms; modes;
        // free-carbon count and gate; nitrogen source; hydrocarbon; afterglow colour.
        // K: NASA TR R-376 Table II where listed, eq. 42 with Svehla's Lennard-Jones values otherwise (H2O, CO, SO2,
        // Kr, Xe). Steps, energies and half-reaction temperatures: entry-physics 3.1 (computed with Cantera/NASA-9).
        // Emission modes: entry-physics 5.4 (theta verified, efficiencies and tints ESTIMATE).
        return
        [
            new("N2", 28.0134, 4.0, 0.1112, 3.798,
                [new(9.80, 7123, 8.36e-6, 1.0, 5.0)],
                [("N", 2)],
                [
                    new("N2 bands", 85800, 1.0, EmissionGate.Molecule, N2Bands),
                    new("N lines + continuum", 139000, 3.0, EmissionGate.Atom, NitrogenLines),
                ],
                0, 1, 2.0, false, AirAfterglow, true),
            new("O2", 31.9988, 4.0, 0.1201, 3.467,
                [new(5.17, 3873, 1.62e-5, 1.0, 5.0)],
                [("O", 2)],
                [
                    new("O I lines", 124600, 0.3, EmissionGate.Atom, OxygenLines),
                    new("O+ continuum", 160000, 2.0, EmissionGate.Atom, OxygenContinuum),
                ],
                0, 1, 0.0, false, AirAfterglow, true),
            new("Ar", 39.948, 2.5, 0.1495, 3.542,
                [],
                [("Ar", 1)],
                [
                    new("Ar I", 151800, 1.0, EmissionGate.Any, new Vector3(0.44f, 0.25f, 1.00f)),
                    new("Ar II", 410000, 1.0, EmissionGate.Any, new Vector3(0.25f, 0.34f, 1.00f)),
                ],
                0, 1, 0.0, false, new Vector3(0.55f, 0.35f, 1.00f), true),
            new("CO2", 44.0095, 6.5, 0.1210, 3.941,
                [new(5.51, 3059, 1.53e-5, 1.0, 7.0), new(11.16, 7146, 7.43e-6, 1.0, 7.5)],
                [("C", 1), ("O", 2)],
                [
                    new("CO + O continuum, CO Angstrom", 60000, 0.3, EmissionGate.Intermediate, CarbonOxygenBand),
                    new("C/O lines + continuum", 125100, 3.0, EmissionGate.Atom2, CarbonOxygenLines),
                ],
                1, 2, 0.0, false, CarbonAfterglow, true),
            new("SO2", 64.0638, 7.0, 0.1392, 4.112,
                [new(11.11, 3441, 1.43e-5, 2.0, 7.5)],
                [("S", 1), ("O", 2)],
                [
                    new("S2/SO bands", 70000, 0.5, EmissionGate.Any, new Vector3(0.30f, 0.25f, 1.00f)),
                    new("S/O lines + continuum", 130000, 3.0, EmissionGate.Atom, new Vector3(0.60f, 0.80f, 1.00f)),
                ],
                0, 1, 0.0, false, new Vector3(0.35f, 0.30f, 1.00f), true),
            new("H2O", 18.01528, 6.0, 0.1076, 2.641,
                [new(9.61, 3346, 1.62e-5, 2.0, 7.5)],
                [("H", 2), ("O", 1)],
                [
                    new("OH + H-alpha", 90000, 0.5, EmissionGate.Any, new Vector3(1.00f, 0.30f, 0.55f)),
                    new("Balmer + O", 140300, 3.0, EmissionGate.Atom, new Vector3(0.90f, 0.50f, 1.00f)),
                ],
                0, 1, 0.0, false, new Vector3(1.00f, 0.35f, 0.55f), true),
            new("CO", 28.0101, 4.0, 0.1130, 3.690,
                [new(11.16, 7146, 7.43e-6, 1.0, 5.0)],
                [("C", 1), ("O", 1)],
                [
                    new("CO Angstrom", 125100, 0.5, EmissionGate.Molecule, Angstrom),
                    new("C/O lines + continuum", 140000, 3.0, EmissionGate.Atom, CarbonOxygenLines),
                ],
                1, 1, 0.0, false, CarbonAfterglow, true),
            new("H2", 2.01588, 4.0, 0.0395, 2.827,
                [new(4.52, 3821, 1.80e-5, 1.0, 5.0)],
                [("H", 2)],
                [new("H Balmer", 140300, 2.0, EmissionGate.Atom, Balmer)],
                0, 1, 0.0, false, BalmerPink, true),
            new("He", 4.002602, 2.5, 0.0797, 2.551,
                [],
                [("He", 1)],
                [new("He I", 267700, 1.0, EmissionGate.Any, new Vector3(1.00f, 0.45f, 0.50f))],
                0, 1, 0.0, false, new Vector3(1.00f, 0.50f, 0.45f), true),
            // CH efficiency 0.002 instead of the research's 0.5: thermal CH is a minor radical, and with 0.5 the
            // 0.2 % methane of the game's Jupiter alone makes a 15 km/s entry glow at B 0.45 (DESIGN 4.5: dark).
            new("CH4", 16.04246, 8.0, 0.0807, 3.758,
                [new(8.20, 1414, 4.12e-5, 2.0, 10.5), new(9.04, 3821, 1.80e-5, 2.0, 12.5)],
                [("C", 1), ("H", 4)],
                [
                    new("CH 431", 33400, 0.002, EmissionGate.Intermediate, ChBand, true),
                    new("H Balmer", 140300, 4.0, EmissionGate.Atom2, Balmer),
                ],
                1, 1, 0.0, true, new Vector3(0.75f, 0.30f, 1.00f), true),
            new("NH3", 17.031, 7.0, 0.0990, 2.900,
                [new(0.48, 427, 1.55e-4, 1.0, 8.25), new(6.78, 3821, 1.80e-5, 1.5, 9.75), new(4.90, 7123, 8.36e-6, 0.5, 10.0)],
                [("N", 1), ("H", 3)],
                [
                    new("NH2 alpha bands", 40000, 0.3, EmissionGate.Any, new Vector3(1.00f, 0.35f, 0.10f)),
                    new("Balmer + N", 140300, 3.0, EmissionGate.Atom2, new Vector3(0.95f, 0.35f, 0.90f)),
                ],
                0, 1, 1.0, false, new Vector3(1.00f, 0.45f, 0.12f), true),
            new("Ne", 20.1797, 2.5, 0.1474, 2.820,
                [],
                [("Ne", 1)],
                [new("Ne I", 215300, 1.0, EmissionGate.Any, new Vector3(1.00f, 0.30f, 0.08f))],
                0, 1, 0.0, false, new Vector3(1.00f, 0.30f, 0.08f), true),
            new("Kr", 83.798, 2.5, 0.1877, 3.655,
                [],
                [("Kr", 1)],
                [new("Kr I", 140900, 1.0, EmissionGate.Any, new Vector3(0.85f, 0.65f, 1.00f))],
                0, 1, 0.0, false, new Vector3(0.85f, 0.65f, 1.00f), true),
            new("Xe", 131.293, 2.5, 0.2082, 4.047,
                [],
                [("Xe", 1)],
                [new("Xe I", 127300, 1.0, EmissionGate.Any, new Vector3(0.30f, 0.35f, 1.00f))],
                0, 1, 0.0, false, new Vector3(0.40f, 0.45f, 1.00f), true),
        ];
    }
}
