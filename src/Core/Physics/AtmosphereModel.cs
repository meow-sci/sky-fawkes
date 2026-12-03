using System.Numerics;

namespace FallingStar.Physics;

/// <summary>One gas of a mixture: chemical formula (as the game's substance id, e.g. "N2") and mole fraction.</summary>
public readonly record struct GasComponent(string Formula, double MoleFraction);

/// <summary>
/// Immutable per-mixture constants (DESIGN 4.2): mean molar mass, mass fractions, Sutton-Graves constant, frozen
/// heat capacity, collision diameter, the energy sinks of the staircase shock model, the dissociation gates and
/// emission modes, and the afterglow colour. Built once per mixture (cache it by id); every member is read-only, so
/// one instance may be shared between threads.
/// </summary>
public sealed class AtmosphereModel
{
    /// <summary>Universal gas constant, J/(mol K).</summary>
    public const double GasConstant = 8.314462618;

    /// <summary>J/mol per eV per particle (Faraday constant).</summary>
    internal const double JoulesPerMolePerEv = 96485.33212;

    /// <summary>Kelvin per eV.</summary>
    internal const double KelvinPerEv = 11604.518;

    private static readonly AtmosphereModel EmptyModel = new("empty");

    private readonly GasComponent[] components;
    private readonly double[] massFractions;
    private readonly string[] unknownFormulas;

    /// <summary>The inert model: no gas, nothing ever glows.</summary>
    private AtmosphereModel(string id)
    {
        Id = id;
        components = [];
        massFractions = [];
        unknownFormulas = [];
        IsEmpty = true;
        MolarMass = 0.028965;
        SuttonGravesConstant = 0.1113 * SuttonGravesToSi;
        FrozenHeatCapacity = 1004.0;
        ColdGamma = 1.4;
        CollisionDiameter = 3.65e-10;
        AfterglowTint = Vector3.One;
        TraceCarbonFactor = 0.0;
        MolarHeatCapacity = FrozenHeatCapacity * MolarMass;
        Sinks = [];
        GateSteps = [];
        Species = [];
        Modes = [];
        Staircase = new StaircaseShockGas(this);
    }

    private AtmosphereModel(string id, List<(SpeciesInfo Species, double Fraction)> mixture)
    {
        Id = id;
        double molarMassGrams = 0.0;
        double heatCapacityR = 0.0;
        double coldHeatCapacityR = 0.0;
        double sigma = 0.0;
        double carbon = 0.0;
        double hydrocarbonCarbon = 0.0;
        double nitrogenSource = 0.0;
        foreach ((SpeciesInfo species, double x) in mixture)
        {
            molarMassGrams += x * species.MolarMass;
            heatCapacityR += x * species.HeatCapacity;
            coldHeatCapacityR += x * ColdHeatCapacity(species);
            sigma += x * species.CollisionDiameter;
            carbon += x * species.Carbon;
            if (species.Hydrocarbon)
            {
                hydrocarbonCarbon += x * species.Carbon;
            }

            nitrogenSource += x * species.NitrogenSource;
        }

        components = new GasComponent[mixture.Count];
        massFractions = new double[mixture.Count];
        var unknown = new List<string>();
        double inverseKSquared = 0.0;
        for (int i = 0; i < mixture.Count; i++)
        {
            (SpeciesInfo species, double x) = mixture[i];
            components[i] = new GasComponent(species.Formula, x);
            massFractions[i] = x * species.MolarMass / molarMassGrams;
            inverseKSquared += massFractions[i] / (species.SuttonGraves * species.SuttonGraves);
            if (!species.Known)
            {
                unknown.Add(species.Formula);
            }
        }

        unknownFormulas = unknown.ToArray();
        MolarMass = molarMassGrams * 1.0e-3;
        SuttonGravesConstant = SuttonGravesToSi / Math.Sqrt(inverseKSquared);
        MolarHeatCapacity = heatCapacityR * GasConstant;
        FrozenHeatCapacity = MolarHeatCapacity / MolarMass;
        ColdGamma = coldHeatCapacityR / (coldHeatCapacityR - 1.0);
        CollisionDiameter = sigma * 1.0e-10;
        NitrogenSource = nitrogenSource;

        double reference = LookTuning.TraceCarbonReference;
        double cube = carbon * carbon * carbon;
        TraceCarbonFactor = carbon > 0.0 ? cube / (cube + reference * reference * reference) : 0.0;

        Sinks = BuildSinks(mixture);
        (GateSteps, Species, Modes) = BuildEmission(mixture, TraceCarbonFactor);
        CyanogenWeight = nitrogenSource > 0.0 ? SpeciesTable.CyanogenMode.Efficiency * TraceCarbonFactor : 0.0;
        DicarbonWeight = SpeciesTable.DicarbonMode.Efficiency * TraceCarbonFactor;
        AfterglowTint = BuildAfterglow(mixture, hydrocarbonCarbon, nitrogenSource, TraceCarbonFactor);
        Staircase = new StaircaseShockGas(this);
    }

    /// <summary>SI Sutton-Graves constant per unit of the paper's K: 1 / (2 sqrt(101325 Pa/atm)).</summary>
    internal static double SuttonGravesToSi => 1.0 / (2.0 * Math.Sqrt(101325.0));

    /// <summary>Mixture id (for caching and diagnostics).</summary>
    public string Id { get; }

    /// <summary>True for the inert model of an empty or all-zero composition.</summary>
    public bool IsEmpty { get; }

    /// <summary>Mean molar mass, kg/mol.</summary>
    public double MolarMass { get; }

    /// <summary>Sutton-Graves k in SI (kg^0.5/m) for q = k sqrt(rho/R_n) V^3 in W/m^2, from the mass-fraction mixture
    /// rule 1/K^2 = sum c_i/K_i^2 (entry-physics 1.1).</summary>
    public double SuttonGravesConstant { get; }

    /// <summary>Frozen specific heat at constant pressure with internal modes at their high-temperature limit,
    /// J/(kg K) (entry-physics 1.1: about 1144 for air).</summary>
    public double FrozenHeatCapacity { get; }

    /// <summary>Ratio of specific heats with vibration unexcited (for a speed-of-sound fallback only).</summary>
    public double ColdGamma { get; }

    /// <summary>Mole-weighted Lennard-Jones collision diameter, m.</summary>
    public double CollisionDiameter { get; }

    /// <summary>Specific gas constant R/M, J/(kg K).</summary>
    public double SpecificGasConstant => GasConstant / MolarMass;

    /// <summary>
    /// The wake's low-excitation colour: per-species afterglow colours, mole-fraction weighted (plus the CN term of
    /// hydrocarbon carbon in a nitrogen atmosphere), softened toward white by
    /// <see cref="LookTuning.AfterglowSoftening"/>. Linear RGB, max-normalised.
    /// </summary>
    public Vector3 AfterglowTint { get; }

    /// <summary>
    /// 0..1 scale on the carbon-radical emitters (CH, CN, C2): x_C^3 / (x_C^3 + x_ref^3) with x_C the carbon atoms
    /// per molecule of mixture (<see cref="LookTuning.TraceCarbonReference"/>).
    /// </summary>
    public double TraceCarbonFactor { get; }

    /// <summary>The normalised composition (fractions sum to 1, duplicates merged, invalid entries dropped).</summary>
    public IReadOnlyList<GasComponent> Components => components;

    /// <summary>Mass fractions, in the order of <see cref="Components"/>.</summary>
    public IReadOnlyList<double> MassFractions => massFractions;

    /// <summary>Formulas the species table does not know; they use the documented fallbacks. Log them once.</summary>
    public IReadOnlyList<string> UnknownFormulas => unknownFormulas;

    /// <summary>The pure staircase shock gas for this mixture (research 3.1, 3.2), shared and thread-safe.</summary>
    public StaircaseShockGas Staircase { get; }

    /// <summary>Frozen heat capacity per mole of the initial mixture, J/(mol K).</summary>
    internal double MolarHeatCapacity { get; }

    /// <summary>Energy sinks of the staircase model, merged where their onset coincides.</summary>
    internal StaircaseSink[] Sinks { get; }

    /// <summary>Dissociation steps of every species for the emission gates.</summary>
    internal GateStep[] GateSteps { get; }

    /// <summary>Per-species slices of <see cref="GateSteps"/> and <see cref="Modes"/>.</summary>
    internal SpeciesSlot[] Species { get; }

    /// <summary>Emission modes with the mole fraction and efficiency folded into the weight.</summary>
    internal ModeSlot[] Modes { get; }

    /// <summary>N_src = 2 x_N2 + x_NH3 (+ nitrogen of unknown species).</summary>
    internal double NitrogenSource { get; }

    /// <summary>CN weight per (free carbon x nitrogen source): efficiency times the trace-carbon factor.</summary>
    internal double CyanogenWeight { get; }

    /// <summary>C2 weight per free carbon squared.</summary>
    internal double DicarbonWeight { get; }

    /// <summary>
    /// Builds the constants for a mixture. Fractions are normalised; non-finite or non-positive entries and empty
    /// formulas are dropped; an empty result gives the inert model. Never throws.
    /// </summary>
    public static AtmosphereModel Create(string id, IReadOnlyList<GasComponent> components)
    {
        id ??= string.Empty;
        if (components is null || components.Count == 0)
        {
            return id.Length == 0 ? EmptyModel : new AtmosphereModel(id);
        }

        var mixture = new List<(SpeciesInfo Species, double Fraction)>();
        double total = 0.0;
        for (int i = 0; i < components.Count; i++)
        {
            GasComponent component = components[i];
            double x = component.MoleFraction;
            if (!double.IsFinite(x) || x <= 0.0)
            {
                continue;
            }

            string formula = ChemicalFormula.Canonical(component.Formula);
            if (formula.Length == 0)
            {
                continue;
            }

            SpeciesInfo species = SpeciesTable.Find(formula) ?? SpeciesTable.Fallback(formula);
            int existing = mixture.FindIndex(m => m.Species.Formula == species.Formula);
            if (existing >= 0)
            {
                mixture[existing] = (mixture[existing].Species, mixture[existing].Fraction + x);
            }
            else
            {
                mixture.Add((species, x));
            }

            total += x;
        }

        if (!(total > 0.0) || !double.IsFinite(total))
        {
            return new AtmosphereModel(id);
        }

        for (int i = 0; i < mixture.Count; i++)
        {
            mixture[i] = (mixture[i].Species, mixture[i].Fraction / total);
        }

        return new AtmosphereModel(id, mixture);
    }

    /// <summary>
    /// Emission sum S = sum x eta gate exp(-theta/T) over every mode plus the CN and C2 synergy emitters
    /// (entry-physics 5.1, 5.4), and its intensity-weighted tint (not yet blended toward the blackbody, not
    /// normalised). Allocation-free.
    /// </summary>
    internal double Emission(double temperature, double pressureAtm, out Vector3 tint)
    {
        double invT = 1.0 / temperature;
        double lnP = Math.Log(pressureAtm);
        double sum = 0.0, red = 0.0, green = 0.0, blue = 0.0;
        double freeCarbon = 0.0;
        GateStep[] steps = GateSteps;
        ModeSlot[] modes = Modes;
        SpeciesSlot[] species = Species;
        for (int s = 0; s < species.Length; s++)
        {
            SpeciesSlot slot = species[s];
            double a1 = 1.0, a2 = 1.0;
            if (slot.StepCount > 0)
            {
                a1 = steps[slot.StepStart].Progress(invT, lnP);
                a2 = slot.StepCount > 1 ? steps[slot.StepStart + 1].Progress(invT, lnP) : a1;
            }

            freeCarbon += slot.CarbonCoefficient * (slot.CarbonGate == 2 ? a2 : a1);
            int end = slot.ModeStart + slot.ModeCount;
            for (int m = slot.ModeStart; m < end; m++)
            {
                ModeSlot mode = modes[m];
                double gate = mode.Gate switch
                {
                    EmissionGate.Molecule => (1.0 - a1) * (1.0 - a1),
                    EmissionGate.Atom => a1,
                    EmissionGate.Intermediate => a1 * (1.0 - a2) * (1.0 - a2),
                    EmissionGate.Atom2 => a2,
                    _ => 1.0,
                };
                double weight = mode.Weight * gate;
                if (weight <= 0.0)
                {
                    continue;
                }

                weight *= Math.Exp(-mode.Theta * invT);
                sum += weight;
                red += weight * mode.Tint.X;
                green += weight * mode.Tint.Y;
                blue += weight * mode.Tint.Z;
            }
        }

        if (freeCarbon > 0.0)
        {
            if (CyanogenWeight > 0.0)
            {
                EmissionMode cn = SpeciesTable.CyanogenMode;
                double weight = CyanogenWeight * freeCarbon * NitrogenSource * Math.Exp(-cn.Theta * invT) *
                    Survival(invT, SpeciesTable.CyanogenBondTheta, SpeciesTable.CyanogenSurvivalTemperature);
                sum += weight;
                red += weight * cn.Tint.X;
                green += weight * cn.Tint.Y;
                blue += weight * cn.Tint.Z;
            }

            if (DicarbonWeight > 0.0)
            {
                EmissionMode c2 = SpeciesTable.DicarbonMode;
                double weight = DicarbonWeight * freeCarbon * freeCarbon * Math.Exp(-c2.Theta * invT) *
                    Survival(invT, SpeciesTable.DicarbonBondTheta, SpeciesTable.DicarbonSurvivalTemperature);
                sum += weight;
                red += weight * c2.Tint.X;
                green += weight * c2.Tint.Y;
                blue += weight * c2.Tint.Z;
            }
        }

        tint = sum > 0.0 && double.IsFinite(sum)
            ? new Vector3((float)(red / sum), (float)(green / sum), (float)(blue / sum))
            : Vector3.One;
        return double.IsFinite(sum) ? sum : 0.0;
    }

    /// <summary>Logistic of x, safe for any finite or infinite argument.</summary>
    internal static double Logistic(double x)
    {
        x = Math.Clamp(x, -60.0, 60.0);
        return 1.0 / (1.0 + Math.Exp(-x));
    }

    /// <summary>Molecular survival against dissociation: 1/(1 + exp(-(D/k)(1/T - 1/T_surv))).</summary>
    private static double Survival(double invT, double bondTheta, double survivalTemperature) =>
        Logistic(bondTheta * (invT - 1.0 / survivalTemperature));

    private static double ColdHeatCapacity(SpeciesInfo species)
    {
        int atoms = 0;
        foreach ((string _, int count) in species.Atoms)
        {
            atoms += count;
        }

        return atoms <= 1 ? 2.5 : atoms == 2 ? 3.5 : 4.0;
    }

    private static StaircaseSink[] BuildSinks(List<(SpeciesInfo Species, double Fraction)> mixture)
    {
        var sinks = new List<StaircaseSink>();
        var ionization = new List<(string Element, double Atoms)>();
        foreach ((SpeciesInfo species, double x) in mixture)
        {
            double before = species.HeatCapacity;
            foreach (DissociationStep step in species.Steps)
            {
                AddSink(
                    sinks,
                    step.HalfTemperature,
                    step.PressureSlope,
                    x * step.EnergyEv * JoulesPerMolePerEv,
                    x * (step.HeatCapacityAfter - before) * GasConstant,
                    x * step.ParticleGain);
                before = step.HeatCapacityAfter;
            }

            foreach ((string element, int count) in species.Atoms)
            {
                int index = ionization.FindIndex(e => e.Element == element);
                if (index < 0)
                {
                    ionization.Add((element, x * count));
                }
                else
                {
                    ionization[index] = (element, ionization[index].Atoms + x * count);
                }
            }
        }

        // First ionization of every atom: +E per ion, +2.5 R and one particle for the electron (entry-physics 3.1).
        foreach ((string element, double atoms) in ionization)
        {
            (double energy, double halfTemperature, double slope) = Elements.Ionization(element);
            AddSink(sinks, halfTemperature, slope, atoms * energy * JoulesPerMolePerEv, atoms * 2.5 * GasConstant, atoms);
        }

        return sinks.ToArray();
    }

    private static void AddSink(List<StaircaseSink> sinks, double halfTemperature, double slope, double energy, double heatCapacity, double particles)
    {
        double inverse = 1.0 / halfTemperature;
        for (int i = 0; i < sinks.Count; i++)
        {
            StaircaseSink sink = sinks[i];
            if (sink.InverseHalfTemperature == inverse && sink.PressureSlope == slope)
            {
                sinks[i] = sink with
                {
                    Energy = sink.Energy + energy,
                    HeatCapacity = sink.HeatCapacity + heatCapacity,
                    Particles = sink.Particles + particles,
                };
                return;
            }
        }

        sinks.Add(new StaircaseSink(inverse, slope, energy, heatCapacity, particles));
    }

    private static (GateStep[] Steps, SpeciesSlot[] Species, ModeSlot[] Modes) BuildEmission(
        List<(SpeciesInfo Species, double Fraction)> mixture, double traceCarbon)
    {
        var steps = new List<GateStep>();
        var slots = new List<SpeciesSlot>();
        var modes = new List<ModeSlot>();
        foreach ((SpeciesInfo species, double x) in mixture)
        {
            int stepStart = steps.Count;
            foreach (DissociationStep step in species.Steps)
            {
                // Equilibrium-tail gate form: alpha = 1/(1 + exp(-(E/2k)(1/T_half - 1/T))) (entry-physics 5.4).
                steps.Add(new GateStep(1.0 / step.HalfTemperature, step.PressureSlope, 0.5 * step.EnergyEv * KelvinPerEv));
            }

            int modeStart = modes.Count;
            foreach (EmissionMode mode in species.Modes)
            {
                double weight = x * mode.Efficiency * (mode.CarbonRadical ? traceCarbon : 1.0);
                modes.Add(new ModeSlot(mode.Theta, weight, mode.Gate, mode.Tint));
            }

            slots.Add(new SpeciesSlot(
                stepStart,
                species.Steps.Length,
                modeStart,
                species.Modes.Length,
                x * species.Carbon,
                species.CarbonGate));
        }

        return (steps.ToArray(), slots.ToArray(), modes.ToArray());
    }

    private static Vector3 BuildAfterglow(
        List<(SpeciesInfo Species, double Fraction)> mixture, double hydrocarbonCarbon, double nitrogenSource, double traceCarbon)
    {
        Vector3 sum = Vector3.Zero;
        foreach ((SpeciesInfo species, double x) in mixture)
        {
            sum += species.Afterglow * (float)x;
        }

        if (hydrocarbonCarbon > 0.0 && nitrogenSource > 0.0)
        {
            double weight = SpeciesTable.CyanogenAfterglowStrength * Math.Min(hydrocarbonCarbon, nitrogenSource) * traceCarbon;
            sum += SpeciesTable.CyanogenAfterglow * (float)weight;
        }

        Vector3 colour = ColorMath.MaxNormalize(sum, Vector3.One);
        colour = Vector3.Lerp(colour, Vector3.One, LookTuning.AfterglowSoftening);
        return ColorMath.MaxNormalize(colour, Vector3.One);
    }
}

/// <summary>An energy sink of the staircase model, per mole of the initial mixture (entry-physics 3.1).</summary>
internal readonly record struct StaircaseSink(
    double InverseHalfTemperature,
    double PressureSlope,
    double Energy,
    double HeatCapacity,
    double Particles)
{
    /// <summary>Relative width of every sink's logistic switch in temperature.</summary>
    internal const double Width = 0.10;

    /// <summary>Half-reaction temperature at ln(p/atm), clamped to a sane range.</summary>
    internal double HalfTemperature(double lnP)
    {
        double inverse = InverseHalfTemperature - PressureSlope * lnP;
        return 1.0 / Math.Max(inverse, 1.0e-7);
    }
}

/// <summary>A dissociation step for the emission gates.</summary>
internal readonly record struct GateStep(double InverseHalfTemperature, double PressureSlope, double HalfBondTheta)
{
    /// <summary>Dissociation progress at 1/T and ln(p/atm).</summary>
    internal double Progress(double invT, double lnP)
    {
        double inverseHalf = Math.Max(InverseHalfTemperature - PressureSlope * lnP, 1.0e-7);
        return AtmosphereModel.Logistic(-HalfBondTheta * (invT - inverseHalf));
    }
}

/// <summary>Slices of the gate and mode arrays belonging to one species, and its free-carbon contribution.</summary>
internal readonly record struct SpeciesSlot(
    int StepStart,
    int StepCount,
    int ModeStart,
    int ModeCount,
    double CarbonCoefficient,
    int CarbonGate);

/// <summary>An emission mode with x * eta (and the trace-carbon factor) folded into its weight.</summary>
internal readonly record struct ModeSlot(double Theta, double Weight, EmissionGate Gate, Vector3 Tint);

/// <summary>Small colour helpers.</summary>
internal static class ColorMath
{
    /// <summary>Divides by the largest channel; non-finite or non-positive input gives <paramref name="fallback"/>.</summary>
    internal static Vector3 MaxNormalize(Vector3 colour, Vector3 fallback)
    {
        if (!float.IsFinite(colour.X) || !float.IsFinite(colour.Y) || !float.IsFinite(colour.Z))
        {
            return fallback;
        }

        colour = Vector3.Max(colour, Vector3.Zero);
        float peak = MathF.Max(colour.X, MathF.Max(colour.Y, colour.Z));
        return peak > 1.0e-12f ? colour / peak : fallback;
    }

    /// <summary>Largest channel.</summary>
    internal static float Peak(Vector3 colour) => MathF.Max(colour.X, MathF.Max(colour.Y, colour.Z));
}
