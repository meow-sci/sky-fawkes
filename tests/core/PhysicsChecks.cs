using System.Diagnostics;
using System.Numerics;
using SkyFawkes.Geometry;
using SkyFawkes.Gpu;
using SkyFawkes.Physics;
using SkyFawkes.TestSupport;

namespace SkyFawkes.CoreChecks;

/// <summary>
/// Checks for src/Core/Physics against docs/DESIGN.md section 4 and docs/research/entry-physics.md (sections 1.1,
/// 3.1, 3.2, 6, 7.5): mixture constants, the staircase shock gas, the acceptance looks, sweeps, robustness, the wall
/// lag, the look mapping and allocation-free evaluation.
/// </summary>
public static class PhysicsChecks
{
    public static void Run(CheckRunner checks)
    {
        MixtureConstants(checks);
        UnknownAndEmpty(checks);
        StaircaseAgainstCantera(checks);
        DesignLooks(checks);
        ResearchRows(checks);
        Sweeps(checks);
        Robustness(checks);
        WallLag(checks);
        Blackbodies(checks);
        LookMapping(checks);
        SparkRates(checks);
        AnimationSpeed(checks);
        LightFlickers(checks);
        Allocations(checks);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Mixture constants (research 1.1, atmosphere-data 3.1).

    private static void MixtureConstants(CheckRunner checks)
    {
        checks.Group("physics: Sutton-Graves constants");
        const double toSi = 1.5708e-3;
        foreach ((string formula, double k) in new[]
                 {
                     ("N2", 0.1112), ("O2", 0.1201), ("H2", 0.0395), ("He", 0.0797), ("Ne", 0.1474), ("Ar", 0.1495),
                     ("CO2", 0.1210), ("NH3", 0.0990), ("CH4", 0.0807), ("H2O", 0.1076), ("CO", 0.1130), ("SO2", 0.1392),
                     ("Kr", 0.1877), ("Xe", 0.2082),
                 })
        {
            AtmosphereModel pure = AtmosphereModel.Create(formula, [new(formula, 1.0)]);
            checks.Near(pure.SuttonGravesConstant, k * toSi, 0.002 * k * toSi, $"k_SG of pure {formula} (Table II / eq. 42)");
        }

        // Mixture rule against research 1.1, research compositions exactly, game compositions within 2 %.
        foreach ((string name, double k) in new[]
                 {
                     ("ResearchAir", 1.782e-4), ("ResearchMars", 1.902e-4), ("Huygens", 1.740e-4), ("ResearchJupiter", 6.85e-5),
                     ("ResearchVenus", 1.897e-4),
                 })
        {
            checks.Near(AtmosphereFixtures.Model(name).SuttonGravesConstant, k, 0.004 * k, $"k_SG of {name} (research 1.1)");
        }

        foreach ((string name, double k) in new[] { ("Earth", 1.782e-4), ("Mars", 1.902e-4), ("Titan", 1.740e-4), ("Jupiter", 6.85e-5) })
        {
            checks.Near(AtmosphereFixtures.Model(name).SuttonGravesConstant, k, 0.02 * k, $"k_SG of game {name} near research 1.1");
        }

        checks.Group("physics: molar mass, heat capacity, diameter");
        foreach ((string name, double grams) in new[]
                 {
                     ("Earth", 28.9663), ("Venus", 43.4517), ("Mars", 43.4868), ("Jupiter", 2.3141), ("Saturn", 2.1983),
                     ("Uranus", 2.3305), ("Neptune", 2.4095), ("Titan", 27.3109),
                 })
        {
            AtmosphereModel model = AtmosphereFixtures.Model(name);
            checks.Near(model.MolarMass * 1000.0, grams, 5.0e-4 * grams, $"{name} molar mass matches atmosphere-data 3.1");
            double sum = 0.0;
            foreach (double c in model.MassFractions)
            {
                sum += c;
            }

            checks.Near(sum, 1.0, 1.0e-9, $"{name} mass fractions sum to 1");
            checks.Check(model.UnknownFormulas.Count == 0, $"{name} has no unknown species");
        }

        checks.Near(AtmosphereFixtures.Model("ResearchAir").FrozenHeatCapacity, 1144.0, 12.0, "air frozen c_p about 1144 J/(kg K)");
        checks.Near(AtmosphereFixtures.Model("ResearchJupiter").FrozenHeatCapacity, 13800.0, 140.0, "H2-He frozen c_p about 13800 J/(kg K)");
        checks.Near(AtmosphereFixtures.Model("Earth").CollisionDiameter, 3.65e-10, 0.04 * 3.65e-10, "air collision diameter near 3.65e-10 m");

        AtmosphereModel scaled = AtmosphereModel.Create("scaled", [new("N2", 7 * 0.780793), new("O2", 7 * 0.209447), new("Ar", 7 * 0.009339), new("CO2", 7 * 0.000420)]);
        AtmosphereModel earth = AtmosphereFixtures.Model("Earth");
        checks.Near(scaled.MolarMass, earth.MolarMass, 1.0e-12, "mole fractions are normalised");
        checks.Near(scaled.Components[0].MoleFraction, 0.780793 / (0.780793 + 0.209447 + 0.009339 + 0.000420), 1.0e-9, "normalised fraction reported");

        AtmosphereModel duplicated = AtmosphereModel.Create("dup", [new("N2", 0.5), new("N2(g)", 0.28), new("o2", 0.22)]);
        checks.Check(duplicated.Components.Count == 2, "duplicate formulas merged, phase tag and case tolerated");
        checks.Near(duplicated.Components[0].MoleFraction, 0.78, 1.0e-9, "merged duplicate fraction");

        checks.Group("physics: afterglow tints");
        Vector3 air = earth.AfterglowTint;
        checks.Check(air.X == 1f && air.Y > air.Z && air.Y < 0.8f, $"air afterglow is orange {air}");
        Vector3 mars = AtmosphereFixtures.Model("Mars").AfterglowTint;
        checks.Check(mars.Z == 1f && mars.Z > mars.Y && mars.Y > mars.X, $"Mars afterglow is blue {mars}");
        Vector3 titan = AtmosphereFixtures.Model("Titan").AfterglowTint;
        checks.Check(titan.X >= 0.9f && titan.Z >= 0.75f && titan.Y < 0.6f, $"Titan afterglow is CN red-violet {titan}");
        Vector3 jupiter = AtmosphereFixtures.Model("Jupiter").AfterglowTint;
        checks.Check(jupiter.X == 1f && jupiter.Z > jupiter.Y && jupiter.Y < 0.6f, $"Jupiter afterglow is Balmer pink {jupiter}");
        Vector3 neon = AtmosphereModel.Create("neon", [new("Ne", 1.0)]).AfterglowTint;
        checks.Check(neon.X == 1f && neon.Y < 0.5f && neon.Z < 0.4f, $"neon afterglow is orange-red {neon}");
        Vector3 argon = AtmosphereModel.Create("argon", [new("Ar", 1.0)]).AfterglowTint;
        checks.Check(argon.Z == 1f && argon.X > argon.Y, $"argon afterglow is violet {argon}");
        foreach ((string name, GasComponent[] components) in AtmosphereFixtures.GameMixtures)
        {
            Vector3 t = AtmosphereModel.Create(name, components).AfterglowTint;
            checks.Check(MathF.Abs(MathF.Max(t.X, MathF.Max(t.Y, t.Z)) - 1f) < 1e-6f && MathF.Min(t.X, MathF.Min(t.Y, t.Z)) >= 0.2f,
                $"{name} afterglow max-normalised and softened {t}");
        }
    }

    private static void UnknownAndEmpty(CheckRunner checks)
    {
        checks.Group("physics: unknown species and empty mixtures");
        AtmosphereModel exotic = AtmosphereModel.Create("exotic", [new("N2O(g)", 0.6), new("C2H6", 0.3), new("SF6", 0.1)]);
        checks.Check(exotic.UnknownFormulas.Count == 3, "three formulas reported unknown");
        checks.Near(exotic.MolarMass * 1000.0, 0.6 * 44.013 + 0.3 * 30.070 + 0.1 * 146.05, 0.05, "molar mass parsed from formulas");
        checks.Check(exotic.SuttonGravesConstant > 0.04 * 1.5708e-3 && exotic.SuttonGravesConstant < 0.21 * 1.5708e-3, "fallback k_SG in range");
        EntryState fast = EntryModel.Evaluate(Stream(exotic, 9000, 1.0e-4, 220), exotic, exotic.Staircase, 1.0, 300);
        checks.Check(AllFinite(fast) && fast.ShockTemperature > 2500 && fast.ConvectiveHeatFlux > 0, $"unknown-species atmosphere evaluates (T_s {fast.ShockTemperature:F0} K)");
        checks.Check(fast.Brightness > 0.05 && fast.HasPlasma, $"unknown-species atmosphere glows at 9 km/s (B {fast.Brightness:F2})");

        AtmosphereModel grouped = AtmosphereModel.Create("grouped", [new("Ca(OH)2", 1.0)]);
        checks.Near(grouped.MolarMass * 1000.0, 74.09, 0.05, "parenthesised groups parsed");

        AtmosphereModel garbage = AtmosphereModel.Create("garbage", [new("??weird!!", 1.0), new("xyz", 1.0)]);
        checks.Check(!garbage.IsEmpty && garbage.MolarMass > 0.0, "unparseable formulas give a generic gas");
        checks.Check(AllFinite(EntryModel.Evaluate(Stream(garbage, 8000, 1e-4, 220), garbage, null!, 1.0, 300)), "generic gas evaluates finite");

        foreach ((string label, GasComponent[]? components) in new (string, GasComponent[]?)[]
                 {
                     ("empty", []), ("all zero", [new("N2", 0.0), new("O2", 0.0)]), ("negative", [new("N2", -1.0)]),
                     ("NaN", [new("N2", double.NaN), new("O2", double.PositiveInfinity)]), ("null formula", [new(null!, 1.0)]),
                     ("null list", null),
                 })
        {
            AtmosphereModel inert = AtmosphereModel.Create(label, components!);
            EntryState state = EntryModel.Evaluate(Stream(AtmosphereFixtures.Model("Earth"), 11000, 1e-3, 250), inert, inert.Staircase, 1.0, 300);
            PlasmaFrameParams frame = default;
            PlasmaLook look = PlasmaLookSolver.Solve(state, inert, Footprint(), Stream(AtmosphereFixtures.Model("Earth"), 11000, 1e-3, 250), 300, LookSettings.Default, ref frame);
            checks.Check(inert.IsEmpty && !state.HasPlasma && state.Brightness == 0 && AllFinite(state) && !look.Visible && FrameFinite(frame),
                $"{label} composition is inert");
        }
    }

    // ---------------------------------------------------------------------------------------------------------
    // Staircase shock gas against the Cantera numbers of research 3.1, 3.2 and 7.5.

    private static void StaircaseAgainstCantera(CheckRunner checks)
    {
        checks.Group("physics: staircase T_s against Cantera (research 3.1)");
        Table(checks, "ResearchAir", 1e-4, 0.10, 0.10,
            [(2000, 1902), (3000, 2727), (4000, 3722), (5000, 4917), (6000, 5472), (7000, 5938), (8000, 6468), (10000, 9556), (12000, 11447), (15000, 13494)]);
        // Mars: the research reports up to 25 % on single points; mean within 10 %, each within 15 %.
        Table(checks, "ResearchMars", 1e-3, 0.10, 0.15,
            [(3000, 2477), (4000, 2939), (5000, 3458), (6000, 5017), (7000, 6468), (8000, 7045), (10000, 8943), (12000, 12342)]);
        Table(checks, "Huygens", 1e-4, 0.10, 0.10, [(3000, 2897), (4000, 4402), (5000, 5066), (6000, 5513), (8000, 6322), (10000, 8399)]);
        Table(checks, "ResearchJupiter", 1e-4, 0.10, 0.10,
            [(10000, 2670), (15000, 3303), (20000, 4037), (25000, 8382), (30000, 11398), (40000, 14459), (50000, 17243)]);

        checks.Group("physics: shock anchors and density ratio (research 3.1, 3.2, 7.5)");
        // (case, atmosphere, Cantera or research T_s, research epsilon)
        foreach ((string name, string atmosphere, double ts, double epsilon) in new[]
                 {
                     ("earth-70km", "ResearchAir", 6128.0, 0.058), ("earth-60km-lunar", "ResearchAir", 10658.0, 0.065),
                     ("earth-2kms-30km", "ResearchAir", 1923.0, 0.166), ("earth-3kms-40km", "ResearchAir", 3085.0, 0.124),
                     ("mars-30km", "ResearchMars", 3913.0, 0.044), ("titan-huygens", "Huygens", 5349.0, 0.079),
                     ("jupiter-galileo-peak", "ResearchJupiter", 15745.0, 0.10),
                 })
        {
            FlightCase flight = AtmosphereFixtures.Flight(name);
            AtmosphereModel model = AtmosphereFixtures.Model(atmosphere);
            EntryState state = EntryModel.Evaluate(flight.Stream, model, model.Staircase, flight.NoseRadius, 0.0);
            checks.Near(state.ShockTemperature, ts, 0.10 * ts, $"{name} T_s within 10 % of Cantera");
            checks.Near(state.DensityRatio, epsilon, 0.10 * epsilon, $"{name} epsilon within 10 % of research");
            checks.Near(state.Standoff, 0.78 * state.DensityRatio * flight.NoseRadius, 1e-12, $"{name} standoff 0.78 eps R_n");
        }

        StaircaseShockGas gas = AtmosphereFixtures.Model("Earth").Staircase;
        checks.Check(gas.FrozenEnthalpy(0.0) == 0.0, "frozen enthalpy is zero at 0 K");
        checks.Near(gas.FrozenEnthalpy(1000.0), 1000.0 * AtmosphereFixtures.Model("Earth").FrozenHeatCapacity, 1e-6, "frozen enthalpy is c_p T");
        ShockGasState hot = gas.Equilibrium(5.0e7, 1.0e4);
        ShockGasState hotter = gas.Equilibrium(1.0e8, 1.0e4);
        checks.Check(hotter.Temperature > hot.Temperature && hot.Temperature > 0, "equilibrium temperature rises with enthalpy");
        ShockGasState lowP = gas.Equilibrium(5.0e7, 1.0e3);
        checks.Check(lowP.Temperature < hot.Temperature, "lower pressure gives a lower equilibrium temperature at the same enthalpy");
        checks.Check(gas.Equilibrium(0.0, 1e4) == default && gas.Equilibrium(double.NaN, 1e4) == default, "no enthalpy gives the empty state");
        checks.Check(gas.Equilibrium(5e7, double.NaN).Density == 0.0 && double.IsFinite(gas.Equilibrium(5e7, -5).Temperature), "bad pressure is harmless");
    }

    private static void Table(CheckRunner checks, string atmosphere, double density, double meanLimit, double pointLimit, (double V, double T)[] rows)
    {
        AtmosphereModel model = AtmosphereFixtures.Model(atmosphere);
        double sum = 0.0;
        foreach ((double v, double t) in rows)
        {
            EntryState state = EntryModel.Evaluate(Stream(model, v, density, 200.0), model, model.Staircase, 1.0, 0.0);
            double error = Math.Abs(state.ShockTemperature - t) / t;
            sum += error;
            checks.Check(error <= pointLimit, $"{atmosphere} at {v / 1000:G3} km/s: T_s {state.ShockTemperature:F0} K vs Cantera {t:F0} K ({error:P1})");
        }

        checks.Check(sum / rows.Length <= meanLimit, $"{atmosphere} mean T_s error {sum / rows.Length:P1} within {meanLimit:P0}");
    }

    // ---------------------------------------------------------------------------------------------------------
    // DESIGN 4.5 acceptance looks (game compositions).

    private static void DesignLooks(CheckRunner checks)
    {
        checks.Group("physics: DESIGN 4.5 expected looks");
        (EntryState peak, double peakWall, PlasmaLook peakLook, PlasmaFrameParams peakFrame) = Look("earth-70km");
        checks.Near(peak.Brightness, 0.4, 0.1, "Earth 7.5 km/s at 70 km: B about 0.4");
        checks.Check(IsPink(peak.Tint), $"Earth 70 km tint pink to orange-pink {peak.Tint}");
        checks.Near(peakWall, 1900.0, 0.08 * 1900.0, "Earth 70 km hull about 1900 K");
        checks.Check(peakLook.Visible, "Earth 70 km visible");

        (EntryState onset, _, PlasmaLook onsetLook, PlasmaFrameParams onsetFrame) = Look("earth-100km-onset");
        checks.Near(onset.Brightness, 0.01, 0.1, "Earth 100 km onset: B about 0.01");
        checks.Check(onset.Brightness < 0.05 && onset.Brightness > 0.0 && onsetLook.Visible, "onset is faint but present");
        checks.Check(onset.Rarefaction > 0.5 && onsetFrame.StreakContrast < peakFrame.StreakContrast && onsetFrame.Raggedness < peakFrame.Raggedness,
            "onset is diffuse (rarefied, low contrast)");

        (EntryState lunar, double lunarWall, _, PlasmaFrameParams lunarFrame) = Look("earth-60km-lunar");
        checks.Near(lunar.Brightness, 0.8, 0.1, "Earth 10.5 km/s at 60 km (lunar return): B about 0.8");
        checks.Check(lunar.Tint.Z == 1f && lunar.Tint.X >= 0.6f && lunar.Tint.Y >= 0.6f, $"lunar return lavender-white {lunar.Tint}");
        checks.Check(Peak(lunarFrame.ShockRadiance) > Peak(peakFrame.ShockRadiance) && lunarFrame.WakeLength > peakFrame.WakeLength,
            "lunar return brighter, longer wake than orbital entry");
        checks.Near(lunarWall, 2398.0, 0.08 * 2398.0, "lunar return hull about 2400 K");

        AtmosphereModel earth = AtmosphereFixtures.Model("Earth");
        bool dark = true;
        foreach (double density in new[] { 1e-8, 1e-6, 1e-4, 1e-3, 1e-2, 0.1, 0.4, 1.2 })
        {
            foreach (double rn in new[] { 0.1, 0.5, 1.0, 5.0 })
            {
                EntryState state = EntryModel.Evaluate(Stream(earth, 2000, density, 230), earth, earth.Staircase, rn, 300);
                dark &= !state.HasPlasma && state.Brightness == 0.0;
            }
        }

        checks.Check(dark, "Earth 2 km/s: no plasma at any altitude or size");
        (EntryState slow, double slowWall, PlasmaLook slowLook, PlasmaFrameParams slowFrame) = Look("earth-3kms-40km");
        checks.Check(!slow.HasPlasma && slow.Brightness == 0.0 && Peak(slowFrame.ShockRadiance) == 0f, "Earth 3 km/s at 40 km: no plasma");
        checks.Near(slowWall, 1541.0, 0.08 * 1541.0, "3 km/s at 40 km: hot-wall nose about 1540 K");
        checks.Check(slowLook.Visible && Peak(slowFrame.HullRadiance) > 0.02f && Peak(slowFrame.HullRadiance) < 0.5f && IsOrange(slowFrame.HullRadiance),
            $"3 km/s: dull-orange nose once the wall has heated {slowFrame.HullRadiance}");
        (_, _, PlasmaLook coldLook, PlasmaFrameParams coldFrame) = Look("earth-3kms-40km", wall: 300.0);
        checks.Check(!coldLook.Visible && Peak(coldFrame.HullRadiance) < 1e-6f, "3 km/s: nothing before the wall has heated");

        (EntryState mars, double marsWall, _, _) = Look("mars-30km");
        checks.Near(mars.Brightness, 0.4, 0.1, "Mars 5.5 km/s at 30 km: B about 0.4");
        checks.Check(mars.Tint.Z == 1f && mars.Tint.Y > mars.Tint.X && mars.Tint.X < 0.35f, $"Mars blue {mars.Tint}");
        checks.Near(marsWall, 2115.0, 0.08 * 2115.0, "Mars 30 km hull about 2115 K");

        (EntryState titan, _, _, _) = Look("titan-huygens");
        checks.Near(titan.Brightness, 0.8, 0.1, "Titan 5.1 km/s: B about 0.8");
        checks.Check(IsViolet(titan.Tint), $"Titan violet (CN) {titan.Tint}");

        (EntryState jupiterSlow, _, _, PlasmaFrameParams jupiterSlowFrame) = Look("jupiter-15kms");
        checks.Check(!jupiterSlow.HasPlasma && Peak(jupiterSlowFrame.ShockRadiance) == 0f, $"Jupiter 15 km/s dark (B {jupiterSlow.Brightness:F3})");
        foreach (string name in new[] { "jupiter-galileo-peak", "jupiter-galileo-190km" })
        {
            (EntryState fast, _, _, _) = Look(name);
            checks.Check(fast.Brightness >= 0.8, $"{name}: saturated (B {fast.Brightness:F2})");
            checks.Check(fast.Tint.Z == 1f && fast.Tint.X >= 0.4f && fast.Tint.Y >= 0.4f, $"{name}: magenta-white to blue-white {fast.Tint}");
        }

        AtmosphereModel jupiter = AtmosphereFixtures.Model("Jupiter");
        EntryState at40 = EntryModel.Evaluate(Stream(jupiter, 40000, 1e-4, 160), jupiter, jupiter.Staircase, 1.0, 300);
        checks.Check(at40.Brightness > 0.8, $"Jupiter bright at 40 km/s (B {at40.Brightness:F2})");
        EntryState at15 = EntryModel.Evaluate(Stream(jupiter, 15000, 1e-4, 160), jupiter, jupiter.Staircase, 1.0, 300);
        checks.Check(at15.Brightness == 0.0, "Jupiter dark at 15 km/s");
    }

    // ---------------------------------------------------------------------------------------------------------
    // Research 7.5 rows with the research compositions.

    private static void ResearchRows(CheckRunner checks)
    {
        checks.Group("physics: research 7.5 sanity rows");
        // name, atmosphere, V, rho, R_n, T_inf, B (NaN: none), hot-wall T_w (NaN: not given), hue check
        var rows = new (string Name, string Atmosphere, double V, double Rho, double Rn, double T, double B, double Wall, Func<Vector3, bool>? Hue)[]
        {
            ("Shuttle 70 km", "ResearchAir", 7500, 8.283e-5, 1.0, 220, 0.42, 1903, IsPink),
            ("Shuttle 85 km", "ResearchAir", 7500, 8.2e-6, 1.0, 189, 0.19, 1454, IsPink),
            ("Starship onset 100 km", "ResearchAir", 7400, 5.604e-7, 4.5, 195, 0.01, 853, IsPink),
            ("Starship Mach 13", "ResearchAir", 4300, 5.7e-4, 4.5, 260, 0.34, 1349, IsPink),
            ("Shuttle Mach 10", "ResearchAir", 3000, 1.027e-3, 1.0, 271, 0.0, 1337, null),
            ("Apollo 60 km", "ResearchAir", 10500, 3.097e-4, 4.69, 247, 0.80, 2398, t => t.Z == 1f && t.X > 0.6f && t.Y > 0.6f),
            ("Stardust 60 km", "ResearchAir", 12000, 3.097e-4, 0.23, 247, 0.72, 3800, t => t.Z == 1f && t.X > 0.5f && t.Y > 0.5f),
            ("Mars 30 km", "ResearchMars", 5500, 1.34e-3, 1.0, 183, 0.41, 2115, t => t.Z == 1f && t.Y > t.X && t.X < 0.35f),
            ("Mars 7 km/s", "ResearchMars", 7000, 2.0e-4, 0.66, 160, 0.74, 2100, t => t.Z == 1f && t.X < 0.6f),
            ("Pioneer Venus", "ResearchVenus", 10880, 3.26e-3, 0.363, 190, 0.95, 3800, t => t.Z == 1f && t.X > 0.5f && t.Y > 0.5f),
            ("Huygens", "Huygens", 5126, 2.96e-4, 1.35, 176.6, 0.86, 1576, IsViolet),
            ("Galileo peak", "ResearchJupiter", 38617, 5.56e-4, 0.222, 153.6, 1.00, 3800, t => t.Z == 1f && t.X > 0.35f),
            ("Galileo 190 km", "ResearchJupiter", 46951, 3.16e-5, 0.222, 165, 0.83, 3800, t => t.Z == 1f && t.X > 0.35f),
            ("Jupiter 15 km/s", "ResearchJupiter", 15000, 1e-4, 1.0, 160, 0.0, 2632, null),
            ("Uranus 25 km/s", "ResearchUranus", 25000, 1e-4, 0.5, 100, 0.59, 3800, t => t.X > 0.8f && t.Z > 0.8f && t.Y < 0.45f),
            ("2 km/s hop 30 km", "ResearchAir", 2000, 1.841e-2, 0.5, 227, 0.0, 1215, null),
            ("2 km/s hop 50 km", "ResearchAir", 2000, 1.027e-3, 0.5, 271, 0.0, 923, null),
            ("3 km/s 40 km", "ResearchAir", 3000, 3.996e-3, 0.5, 250, 0.0, 1541, null),
            ("1 km/s 20 km", "ResearchAir", 1000, 8.891e-2, 0.5, 217, 0.0, 600, null),
        };

        foreach (var row in rows)
        {
            AtmosphereModel model = AtmosphereFixtures.Model(row.Atmosphere);
            FreeStream stream = Stream(model, row.V, row.Rho, row.T);
            double wall = EntryModel.SteadyWallTemperature(stream, model, model.Staircase, row.Rn);
            EntryState state = EntryModel.Evaluate(stream, model, model.Staircase, row.Rn, wall);
            checks.Near(state.Brightness, row.B, 0.1, $"{row.Name}: B");
            // The research table mixes hot-wall and cold-wall equilibria; within 8 % of either is accepted.
            EntryState cold = EntryModel.Evaluate(stream, model, model.Staircase, row.Rn, 0.0);
            bool wallOk = Math.Abs(wall - row.Wall) <= 0.08 * row.Wall || Math.Abs(cold.WallEquilibriumTemperature - row.Wall) <= 0.08 * row.Wall;
            checks.Check(wallOk, $"{row.Name}: wall {wall:F0} K (cold-wall {cold.WallEquilibriumTemperature:F0} K) vs {row.Wall:F0} K within 8 %");
            if (row.Hue is not null)
            {
                checks.Check(row.Hue(state.Tint), $"{row.Name}: hue {state.Tint}");
            }
        }

        AtmosphereModel air = AtmosphereFixtures.Model("ResearchAir");
        FreeStream shuttle = Stream(air, 7500, 8.283e-5, 220);
        EntryState shuttleCold = EntryModel.Evaluate(shuttle, air, air.Staircase, 1.0, 0.0);
        checks.Near(shuttleCold.ConvectiveHeatFlux / 1e4, 68.4, 0.7, "Shuttle cold-wall heating 68.4 W/cm2");
        checks.Near(shuttleCold.WallEquilibriumTemperature, 1941, 10, "Shuttle cold-wall equilibrium 1941 K");
        checks.Near(shuttleCold.MeanFreePath / (8.0e-8 / 8.283e-5), 1.0, 0.06, "air mean free path about 8.0e-8/rho");
        EntryState apolloCold = EntryModel.Evaluate(Stream(air, 10500, 3.097e-4, 247), air, air.Staircase, 4.69, 0.0);
        checks.Near(apolloCold.ConvectiveHeatFlux / 1e4, 167.6, 1.7, "Apollo cold-wall heating 167.6 W/cm2");
        double galileo = EntryModel.Evaluate(Stream(AtmosphereFixtures.Model("ResearchJupiter"), 38617, 5.56e-4, 153.6),
            AtmosphereFixtures.Model("ResearchJupiter"), null!, 0.222, 0.0).ConvectiveHeatFlux / 1e4;
        checks.Near(galileo, 19742, 200, "Galileo cold-wall heating 19.7 kW/cm2");
    }

    // ---------------------------------------------------------------------------------------------------------

    private static void Sweeps(CheckRunner checks)
    {
        checks.Group("physics: monotonic sweeps (Earth)");
        AtmosphereModel earth = AtmosphereFixtures.Model("Earth");
        foreach (double density in new[] { 1e-7, 1e-6, 1e-5, 1e-4, 1e-3, 1e-2 })
        {
            double previous = -1.0;
            bool monotonic = true;
            for (double v = 1000; v <= 30000; v += 100)
            {
                double b = EntryModel.Evaluate(Stream(earth, v, density, 230), earth, earth.Staircase, 1.0, 300).Brightness;
                monotonic &= b >= previous - 1e-12;
                previous = b;
            }

            checks.Check(monotonic, $"B never falls with speed at rho {density:E0}");
        }

        foreach (double v in new[] { 4000.0, 5000, 6000, 7500, 9000, 11000, 15000, 25000 })
        {
            double previous = -1.0;
            bool monotonic = true;
            for (double log = -9.0; log <= 0.0; log += 0.05)
            {
                double b = EntryModel.Evaluate(Stream(earth, v, Math.Pow(10, log), 230), earth, earth.Staircase, 1.0, 300).Brightness;
                monotonic &= b >= previous - 1e-12;
                previous = b;
            }

            checks.Check(monotonic, $"B never falls with density at {v / 1000:G3} km/s");
        }

        checks.Group("physics: nothing at 2 km/s, gas giants dark below 20 km/s");
        foreach ((string name, GasComponent[] components) in AtmosphereFixtures.GameMixtures)
        {
            AtmosphereModel model = AtmosphereModel.Create(name, components);
            double brightest = 0.0;
            foreach (double density in new[] { 1e-9, 1e-7, 1e-5, 1e-3, 1e-1, 1.0, 10.0, 60.0 })
            {
                foreach (double rn in new[] { 0.1, 1.0, 10.0 })
                {
                    brightest = Math.Max(brightest, EntryModel.Evaluate(Stream(model, 2000, density, 200), model, model.Staircase, rn, 300).Brightness);
                }
            }

            checks.Check(brightest == 0.0, $"{name}: nothing visible at 2 km/s");
        }

        foreach (string name in new[] { "Jupiter", "Saturn", "Uranus", "Neptune" })
        {
            AtmosphereModel model = AtmosphereFixtures.Model(name);
            double brightest = 0.0;
            for (double v = 5000; v <= 20000; v += 1000)
            {
                brightest = Math.Max(brightest, EntryModel.Evaluate(Stream(model, v, 1e-4, 150), model, model.Staircase, 1.0, 300).Brightness);
            }

            checks.Check(brightest < 0.02, $"{name}: dark up to 20 km/s (max B {brightest:F3})");
            double bright = EntryModel.Evaluate(Stream(model, 40000, 1e-4, 150), model, model.Staircase, 1.0, 300).Brightness;
            checks.Check(bright > 0.8, $"{name}: bright at 40 km/s (B {bright:F2})");
        }
    }

    // ---------------------------------------------------------------------------------------------------------

    private static void Robustness(CheckRunner checks)
    {
        checks.Group("physics: extreme and invalid inputs");
        double[] bad = [0.0, -1.0, double.NaN, double.PositiveInfinity, double.NegativeInfinity, 1e-300, 1e300, double.MaxValue, double.Epsilon];
        double[] typical = [8.283e-5, 5.2, 220.0, 297.0, 7500.0];
        AtmosphereModel[] models =
        [
            AtmosphereFixtures.Model("Earth"), AtmosphereFixtures.Model("Jupiter"), AtmosphereFixtures.Model("Titan"),
            AtmosphereModel.Create("exotic", [new("N2O", 0.5), new("C3H8", 0.5)]),
        ];
        bool finite = true;
        int evaluations = 0;
        foreach (AtmosphereModel model in models)
        {
            for (int field = 0; field < 5; field++)
            {
                foreach (double value in bad)
                {
                    double[] v = (double[])typical.Clone();
                    v[field] = value;
                    finite &= Exercise(model, new FreeStream(v[0], v[1], v[2], v[3], v[4]), 1.0, 1500.0, ref evaluations);
                }
            }

            foreach (double value in bad)
            {
                finite &= Exercise(model, new FreeStream(value, value, value, value, value), value, value, ref evaluations);
                finite &= Exercise(model, new FreeStream(typical[0], typical[1], typical[2], typical[3], typical[4]), value, 1500.0, ref evaluations);
                finite &= Exercise(model, new FreeStream(typical[0], typical[1], typical[2], typical[3], typical[4]), 1.0, value, ref evaluations);
            }

            var random = new Random(1234);
            double[] pool = [.. bad, .. typical, 1e-3, 1.0, 100000.0, 3.0e5, 1e5];
            for (int i = 0; i < 1500; i++)
            {
                double Pick() => pool[random.Next(pool.Length)];
                finite &= Exercise(model, new FreeStream(Pick(), Pick(), Pick(), Pick(), Pick()), Pick(), Pick(), ref evaluations);
            }

            foreach (double speed in new[] { 50000.0, 100000.0, 300000.0 })
            {
                foreach (double density in new[] { 1e-9, 1e-4, 1.0, 100.0 })
                {
                    finite &= Exercise(model, Stream(model, speed, density, 200), 0.5, 3000.0, ref evaluations);
                }
            }
        }

        checks.Check(finite, $"{evaluations} evaluations with nonsense input: every output finite, no exception");

        AtmosphereModel earth = AtmosphereFixtures.Model("Earth");
        EntryState rest = EntryModel.Evaluate(Stream(earth, 0.0, 1.2, 288), earth, earth.Staircase, 1.0, 288);
        checks.Check(!rest.HasPlasma && rest.ConvectiveHeatFlux == 0.0, "a vehicle at rest: nothing");
        EntryState vacuum = EntryModel.Evaluate(new FreeStream(0, 0, 0, 0, 7800), earth, earth.Staircase, 1.0, 300);
        checks.Check(!vacuum.HasPlasma && vacuum.ConvectiveHeatFlux == 0.0, "vacuum: nothing");
        EntryState meteor = EntryModel.Evaluate(Stream(earth, 100000, 1e-6, 200), earth, earth.Staircase, 1.0, 300);
        checks.Check(AllFinite(meteor) && meteor.Brightness > 0.5, "100 km/s at 100 km: finite and bright");
        EntryState derived = EntryModel.Evaluate(new FreeStream(8.283e-5, double.NaN, double.NaN, double.NaN, 7500), earth, earth.Staircase, 1.0, 300);
        checks.Near(derived.Brightness, EntryModel.Evaluate(AtmosphereFixtures.Flight("earth-70km").Stream, earth, earth.Staircase, 1.0, 300).Brightness, 0.02,
            "missing pressure, temperature and speed of sound are derived");

        foreach (IShockGas broken in new IShockGas[] { new BrokenGas(double.NaN), new BrokenGas(-5.0), new BrokenGas(double.PositiveInfinity), new BrokenGas(0.0) })
        {
            EntryState state = EntryModel.Evaluate(AtmosphereFixtures.Flight("earth-70km").Stream, earth, broken, 1.0, 300);
            checks.Check(AllFinite(state), $"a shock gas returning {((BrokenGas)broken).Value} gives finite output");
        }

        checks.Check(AllFinite(EntryModel.Evaluate(AtmosphereFixtures.Flight("earth-70km").Stream, null!, null!, 1.0, 300)), "null atmosphere is harmless");
        checks.Check(EntryModel.SteadyWallTemperature(new FreeStream(double.NaN, 0, 0, 0, double.NaN), earth, null!, 1.0) == 0.0, "steady wall of nonsense is 0 K");
    }

    private static bool Exercise(AtmosphereModel model, FreeStream stream, double noseRadius, double wall, ref int evaluations)
    {
        evaluations++;
        EntryState state = EntryModel.Evaluate(stream, model, model.Staircase, noseRadius, wall);
        PlasmaFrameParams frame = default;
        PlasmaLook look = PlasmaLookSolver.Solve(state, model, Footprint(), stream, wall, new LookSettings((float)noseRadius, (float)wall, (float)noseRadius, (float)wall), ref frame);
        double steady = EntryModel.SteadyWallTemperature(stream, model, model.Staircase, noseRadius);
        return AllFinite(state) && FrameFinite(frame) && float.IsFinite(look.ScrollRate) && float.IsFinite(look.LightIntensity) &&
               Finite(look.LightColor) && double.IsFinite(steady) && double.IsFinite(PlasmaLookSolver.NoseRadius(Footprint((float)noseRadius, (float)wall)));
    }

    // ---------------------------------------------------------------------------------------------------------

    private static void WallLag(CheckRunner checks)
    {
        checks.Group("physics: wall thermal lag");
        double t = 300.0;
        for (int i = 0; i < 60 * 200; i++)
        {
            t = WallModel.Advance(t, 1900.0, 1.0 / 60.0);
        }

        checks.Near(t, 1900.0, 0.01, "heating converges to the equilibrium temperature");
        checks.Near(WallModel.Advance(300.0, 1900.0, WallModel.HeatingTimeConstant), 300.0 + 1600.0 * (1.0 - Math.Exp(-1.0)), 1e-9, "heating time constant 8 s");
        checks.Near(WallModel.Advance(1900.0, 300.0, WallModel.CoolingTimeConstant), 300.0 + 1600.0 * Math.Exp(-1.0), 1e-9, "cooling time constant 14 s");

        var random = new Random(42);
        bool neverOvershoots = true;
        double wall = 300.0;
        for (int i = 0; i < 20000; i++)
        {
            double target = random.NextDouble() * 4000.0;
            double dt = random.NextDouble() < 0.1 ? random.NextDouble() * 1000.0 : random.NextDouble() * 0.1;
            double next = WallModel.Advance(wall, target, dt);
            neverOvershoots &= target >= wall ? next >= wall - 1e-9 && next <= target + 1e-9 : next <= wall + 1e-9 && next >= target - 1e-9;
            wall = next;
        }

        checks.Check(neverOvershoots, "never overshoots for any step length");
        checks.Check(WallModel.Advance(1000.0, 2000.0, 0.0) == 1000.0 && WallModel.Advance(1000.0, 2000.0, -1.0) == 1000.0 &&
                     WallModel.Advance(1000.0, 2000.0, double.NaN) == 1000.0, "zero, negative or NaN steps change nothing");
        checks.Check(WallModel.Advance(1000.0, 2000.0, double.PositiveInfinity) == 2000.0, "an infinite step lands on the target");
        checks.Check(WallModel.Advance(1000.0, double.NaN, 1.0) == 1000.0 && WallModel.Advance(double.NaN, 2000.0, 1.0) >= 0.0, "non-finite temperatures are harmless");

        // The lagged wall fed back into the hot-wall heating settles at the steady equilibrium.
        AtmosphereModel earth = AtmosphereFixtures.Model("Earth");
        FlightCase flight = AtmosphereFixtures.Flight("earth-70km");
        double lagged = 220.0;
        for (int i = 0; i < 60 * 150; i++)
        {
            EntryState state = EntryModel.Evaluate(flight.Stream, earth, earth.Staircase, flight.NoseRadius, lagged);
            lagged = WallModel.Advance(lagged, state.WallEquilibriumTemperature, 1.0 / 60.0);
        }

        double steady = EntryModel.SteadyWallTemperature(flight.Stream, earth, earth.Staircase, flight.NoseRadius);
        checks.Near(lagged, steady, 0.002 * steady, "frame-by-frame lag converges to the steady hot-wall temperature");
        checks.Check(steady < EntryModel.Evaluate(flight.Stream, earth, earth.Staircase, flight.NoseRadius, 0.0).WallEquilibriumTemperature,
            "the hot wall settles below the cold-wall equilibrium");
    }

    private static void Blackbodies(CheckRunner checks)
    {
        checks.Group("physics: blackbody colour and hull radiance");
        checks.Check(Close(Blackbody.Color(1500), new Vector3(1f, 0.15f, 0f)), "1500 K table row");
        checks.Check(Close(Blackbody.Color(6500), new Vector3(1f, 0.94f, 0.99f)), "6500 K table row");
        checks.Check(Close(Blackbody.Color(20000), new Vector3(0.41f, 0.54f, 1f)), "20000 K table row");
        checks.Check(Close(Blackbody.Color(1650), new Vector3(1f, 0.18f, 0f)), "interpolated between rows");
        checks.Check(Close(Blackbody.Color(100), Blackbody.Color(800)) && Close(Blackbody.Color(1e9), Blackbody.Color(20000)), "held outside the table");
        checks.Check(Finite(Blackbody.Color(double.NaN)) && Finite(Blackbody.Color(double.NegativeInfinity)), "non-finite temperature gives a finite colour");
        checks.Near(Blackbody.SceneLuminance(1500), 0.06, 0.006, "hull luminance about 0.06 at 1500 K");
        checks.Near(Blackbody.Compress(Blackbody.SceneLuminance(1800)), 1.0, 0.1, "hull radiance about 1 at 1800 K");
        checks.Near(Blackbody.Compress(Blackbody.SceneLuminance(2400)), 3.4, 0.05, "hull radiance about 3.4 at 2400 K");
        checks.Check(Blackbody.SceneLuminance(0) == 0 && Blackbody.SceneLuminance(double.NaN) == 0 && Blackbody.Compress(double.NaN) == 0, "no radiance for nonsense");
        checks.Check(double.IsFinite(Blackbody.Compress(Blackbody.SceneLuminance(1e30))), "hull radiance finite at any temperature");
    }

    // ---------------------------------------------------------------------------------------------------------

    /// <summary>The advanced look settings (DESIGN 5.3): what each does to the frame, and that at 1 nothing moves.</summary>
    private static void AdvancedLook(CheckRunner checks, FlowFootprint footprint, FreeStream stream, Vector3 pink)
    {
        EntryState state = State(0.5, pink);
        (PlasmaLook own, PlasmaFrameParams frame) = Solve(state, footprint, stream, 2500, LookSettings.Default);
        (PlasmaLook ones, PlasmaFrameParams explicitOnes) = Solve(state, footprint, stream, 2500,
            new LookSettings(1f, 1f, 1f, 1f, 1f, 1f, 1f, 1f, 1f, 1f, 1f, 1f, 1f));
        checks.Check(own == ones && frame.ShockRadiance == explicitOnes.ShockRadiance && frame.WakeRadiance == explicitOnes.WakeRadiance
                     && frame.StreakContrast == explicitOnes.StreakContrast && frame.Standoff == explicitOnes.Standoff,
            "every advanced setting at 1 is the default look");
        checks.Check(frame.TrailBrightness == 1f && frame.ShockThickness == 1f && frame.SparkBrightness == 1f && frame.SparkLength == 1f && frame.SparkSize == 1f,
            "at the defaults the frame's look multipliers are 1");

        Vector3 luma = new(0.2126f, 0.7152f, 0.0722f);
        (PlasmaLook grey, PlasmaFrameParams greyFrame) = Solve(state, footprint, stream, 2500, LookSettings.Default with { Saturation = 0f });
        Vector3 s = greyFrame.ShockRadiance;
        checks.Check(MathF.Abs(s.X - s.Y) < 1e-4f * s.X && MathF.Abs(s.Y - s.Z) < 1e-4f * s.X
                     && MathF.Abs(Vector3.Dot(s, luma) - Vector3.Dot(frame.ShockRadiance, luma)) < 1e-4f * Vector3.Dot(frame.ShockRadiance, luma),
            "saturation 0: a grey shock layer at the same luminance");
        Vector3 w = greyFrame.WakeRadiance;
        checks.Check(MathF.Abs(w.X - w.Z) < 1e-4f * w.X && MathF.Abs(Vector3.Dot(w, luma) - Vector3.Dot(frame.WakeRadiance, luma)) < 1e-4f * w.X,
            "saturation 0: a grey wake at the same luminance");
        checks.Check(Close(grey.LightColor, Vector3.One) && grey.LightIntensity == own.LightIntensity,
            "saturation 0: a white light at the same level");
        (PlasmaLook vivid, PlasmaFrameParams vividFrame) = Solve(state, footprint, stream, 2500, LookSettings.Default with { Saturation = 2f });
        Vector3 v = vividFrame.ShockRadiance / Peak(vividFrame.ShockRadiance);
        Vector3 o = frame.ShockRadiance / Peak(frame.ShockRadiance);
        checks.Check(MathF.Min(v.Y, v.Z) < MathF.Min(o.Y, o.Z) && v.X == 1f && vivid.LightIntensity == own.LightIntensity
                     && v.X >= 0f && v.Y >= 0f && v.Z >= 0f,
            $"saturation 2: further from grey ({o} to {v}), no channel below 0, the light's level kept");
        checks.Check(Solve(state, footprint, stream, 2500, LookSettings.Default with { Saturation = 9f }).Frame.ShockRadiance
                     == Solve(state, footprint, stream, 2500, LookSettings.Default with { Saturation = 3f }).Frame.ShockRadiance
                     && Solve(state, footprint, stream, 2500, LookSettings.Default with { Saturation = float.NaN }).Frame.ShockRadiance == frame.ShockRadiance,
            "saturation is held to 0..3, and not finite it is 1");
        checks.Check(PlasmaLookSolver.Saturated(pink, 1f) == pink, "saturation 1 returns the colour as it is");

        (_, PlasmaFrameParams trail) = Solve(state, footprint, stream, 2500, LookSettings.Default with { TrailBrightness = 2.5f, ShockThickness = 1.5f });
        checks.Check(trail.TrailBrightness == 2.5f && trail.WakeRadiance == frame.WakeRadiance && trail.ShockThickness == 1.5f && trail.Standoff == frame.Standoff,
            "trail brightness and shock thickness go to the frame for the push builder; the wake colour and the standoff stay");
        checks.Check(Solve(state, footprint, stream, 2500, LookSettings.Default with { ShockThickness = 0.1f }).Frame.ShockThickness == 0.5f
                     && Solve(state, footprint, stream, 2500, LookSettings.Default with { ShockThickness = 7f }).Frame.ShockThickness == 2f,
            "shock thickness is held to 0.5..2");

        float contrast = frame.StreakContrast;
        checks.Check(Solve(state, footprint, stream, 2500, LookSettings.Default with { Streakiness = 0f }).Frame.StreakContrast == 0f
                     && MathF.Abs(Solve(state, footprint, stream, 2500, LookSettings.Default with { Streakiness = 0.5f }).Frame.StreakContrast - 0.5f * contrast) < 1e-6f
                     && Solve(state, footprint, stream, 2500, LookSettings.Default with { Streakiness = 2f }).Frame.StreakContrast == 1f
                     && MathF.Abs(Solve(state, footprint, stream, 2500, LookSettings.Default with { Streakiness = 1.5f }).Frame.StreakContrast - (contrast + 1f) / 2f) < 1e-6f,
            $"streakiness 0, 0.5, 1.5 and 2: no contrast, half the air's ({contrast:F3}), halfway to full, full");
        checks.Check(PlasmaLookSolver.Streaky(0.3f, 1f) == 0.3f && PlasmaLookSolver.Streaky(0.9f, 5f) == 1f && PlasmaLookSolver.Streaky(0.9f, float.NaN) == 0.9f,
            "streakiness 1 is the air's contrast; it is held to 0..2, and not finite it is 1");

        (PlasmaLook fast, _) = Solve(state, footprint, stream, 2500, LookSettings.Default with { FlowSpeed = 2f, LightStrength = 3f });
        checks.Check(fast.ScrollRate == own.ScrollRate * 2f && fast.LightIntensity == own.LightIntensity * 3f,
            "flow speed scales the streaming speed, light strength the light");
        (PlasmaLook still, _) = Solve(state, footprint, stream, 2500, LookSettings.Default with { FlowSpeed = 0f, LightStrength = 0f });
        (PlasmaLook capped, _) = Solve(state, footprint, stream, 2500, LookSettings.Default with { FlowSpeed = 9f, LightStrength = 25f });
        checks.Check(still.ScrollRate == 0f && still.LightIntensity == 0f && still.Visible
                     && capped.ScrollRate == own.ScrollRate * 4f && capped.LightIntensity == own.LightIntensity * 10f,
            "flow speed 0 stops the motion and light strength 0 the light, the plasma still drawn; held to 4 and 10");

        (_, PlasmaFrameParams sparks) = Solve(state, footprint, stream, 2500, LookSettings.Default with { SparkBrightness = 2f, SparkLength = 30f, SparkSize = float.NaN });
        checks.Check(sparks.SparkBrightness == 2f && sparks.SparkLength == 10f && sparks.SparkSize == 1f && sparks.SparkRate == frame.SparkRate,
            "the spark settings go to the frame, held to 0..10 (not finite: 1), and leave the spark rate alone");
    }

    private static void LookMapping(CheckRunner checks)
    {
        checks.Group("physics: look mapping (DESIGN 4.4)");
        FlowFootprint footprint = Footprint();
        FreeStream stream = AtmosphereFixtures.Flight("earth-70km").Stream;
        AtmosphereModel earth = AtmosphereFixtures.Model("Earth");
        Vector3 pink = new(1f, 0.22f, 0.32f);

        foreach ((double b, double expected) in new[] { (0.1, 0.757), (0.42, 4.24), (0.8, 9.18) })
        {
            (PlasmaLook look, PlasmaFrameParams frame) = Solve(State(b, pink), footprint, stream, 300, LookSettings.Default);
            checks.Near(Peak(frame.ShockRadiance), expected, 0.03 * expected, $"shock radiance magnitude at B {b}");
            checks.Near(Peak(frame.WakeRadiance), 16.0 / 12.0 * Peak(frame.ShockRadiance), 1e-4 * expected, $"wake radiance 16 B^1.2 at B {b}");
            checks.Near(look.LightIntensity, Peak(frame.ShockRadiance), 1e-6, $"light follows shock radiance at B {b}");
            checks.Check(Close(look.LightColor, pink) && Close(frame.ShockRadiance / Peak(frame.ShockRadiance), pink), $"shock and light take the tint at B {b}");
            checks.Near(look.ScrollRate, PlasmaLookSolver.ScrollRate((float)b), 1e-4, $"scroll rate follows ScrollRate at B {b}");
        }

        // The onset stays visible: just above the threshold the shock already draws about 0.02.
        checks.Near(Peak(Solve(State(0.012, pink), footprint, stream, 300, LookSettings.Default).Frame.ShockRadiance), 12 * Math.Pow(0.012, 1.2), 1e-4, "onset B 0.012 draws 0.059");
        checks.Near(Peak(Solve(State(0.005, pink), footprint, stream, 300, LookSettings.Default).Frame.ShockRadiance), 12 * Math.Pow(0.005, 1.2), 1e-4, "B 0.005 draws 0.021");
        checks.Check(Peak(Solve(State(0.003, pink), footprint, stream, 300, LookSettings.Default).Frame.ShockRadiance) == 0f, "nothing below the visibility threshold");
        float previousLevel = 0f;
        bool rising = true;
        for (double b = 0.0; b <= 1.0; b += 0.001)
        {
            float level = Peak(Solve(State(b, pink), footprint, stream, 300, LookSettings.Default).Frame.ShockRadiance);
            rising &= level >= previousLevel;
            previousLevel = level;
        }

        checks.Check(rising, "shock radiance never falls as B rises");

        (_, PlasmaFrameParams doubled) = Solve(State(0.42, pink), footprint, stream, 300, new LookSettings(2f, 1f, 1f));
        checks.Near(Peak(doubled.ShockRadiance), 2 * 4.24, 0.1, "intensity setting scales the shock radiance");

        // Wake colour lies between the shock tint and the afterglow; soot pulls it orange as the wall heats.
        (_, PlasmaFrameParams coolWake) = Solve(State(0.5, new Vector3(0.2f, 0.45f, 1f)), footprint, stream, 300, LookSettings.Default, earth);
        (_, PlasmaFrameParams hotWake) = Solve(State(0.5, new Vector3(0.2f, 0.45f, 1f)), footprint, stream, 3000, LookSettings.Default, earth);
        Vector3 cool = coolWake.WakeRadiance / Peak(coolWake.WakeRadiance);
        Vector3 hot = hotWake.WakeRadiance / Peak(hotWake.WakeRadiance);
        checks.Check(cool.X > 0.2f && cool.X <= 1f, $"wake mixes the blue shock with the orange air afterglow {cool}");
        checks.Check(hot.X / hot.Z > cool.X / cool.Z, "soot term turns the wake more orange on a hot wall");

        // Standoff floor, cap and the rule in between.
        float reference = footprint.BodyRadius;
        (_, PlasmaFrameParams thin) = Solve(State(0.4, pink, standoff: 1e-6, meanFreePath: 1e-9), footprint, stream, 300, LookSettings.Default);
        checks.Near(thin.Standoff, 0.07 * reference, 1e-6, "standoff floor 0.07 R_ref");
        (_, PlasmaFrameParams thick) = Solve(State(0.4, pink, standoff: 0.1, meanFreePath: 50.0), footprint, stream, 300, LookSettings.Default);
        checks.Near(thick.Standoff, 0.6 * reference, 1e-6, "standoff cap 0.6 R_ref");
        (_, PlasmaFrameParams middle) = Solve(State(0.4, pink, standoff: 0.1, meanFreePath: 0.01), footprint, stream, 300, LookSettings.Default);
        checks.Near(middle.Standoff, 2.5 * 0.1 + 3 * 0.01, 1e-6, "standoff 2.5 delta + 3 lambda");

        // Wake length rule.
        foreach ((double speed, double boost) in new[] { (7500.0, 1.0), (11500.0, 1.4), (20000.0, 1.8) })
        {
            foreach (float trail in new[] { 0f, 1f, 2.5f })
            {
                FreeStream fast = stream with { Speed = speed };
                (_, PlasmaFrameParams frame) = Solve(State(0.5, pink), footprint, fast, 300, new LookSettings(1f, trail, 1f));
                double expected = footprint.MajorRadius * footprint.WakeScale * (6 + 34 * 0.5) * boost * trail;
                checks.Near(frame.WakeLength, expected, 1e-4 * Math.Max(expected, 1), $"wake length at {speed / 1000} km/s, trail {trail}");
            }
        }

        // The trail setting stretches above 1 and cuts below it.
        (_, PlasmaFrameParams whole) = Solve(State(0.5, pink), footprint, stream, 300, new LookSettings(1f, 1f, 1f));
        foreach ((float trail, float cut) in new[] { (0f, 1f), (0.25f, 0.75f), (0.5f, 0.5f), (1f, 0f), (2.5f, 0f) })
        {
            (_, PlasmaFrameParams frame) = Solve(State(0.5, pink), footprint, stream, 300, new LookSettings(1f, trail, 1f));
            checks.Near(frame.TrailCut, cut, 1e-6, $"trail {trail} cuts {cut} of the trail off");
            checks.Near(frame.StreamerLength, whole.StreamerLength * trail, 1e-4 * Math.Max(whole.StreamerLength, 1), $"streamer length at trail {trail}");
            // What the shader lays the look out over: the length drawn over the share kept.
            if (trail > 0f)
            {
                double laidOut = frame.WakeLength / (1.0 - frame.TrailCut);
                checks.Near(laidOut, whole.WakeLength * Math.Max(trail, 1f), 1e-4 * whole.WakeLength, $"the look at trail {trail} is laid out over the length at {Math.Max(trail, 1f)}");
            }
        }

        // Contrast and raggedness.
        (_, PlasmaFrameParams dense) = Solve(State(0.5, pink, rarefaction: 0.0), footprint, stream with { Density = 1e-2 }, 300, LookSettings.Default);
        checks.Near(dense.StreakContrast, 0.9, 1e-5, "contrast 0.9 in dense flow");
        (_, PlasmaFrameParams rare) = Solve(State(0.5, pink, rarefaction: 1.0), footprint, stream with { Density = 1e-9 }, 300, LookSettings.Default);
        checks.Near(rare.StreakContrast, 0.45 * 0.3, 1e-5, "contrast 0.45 x 0.3 in thin rarefied flow");
        checks.Near(rare.Raggedness, 0.25, 1e-6, "raggedness 0.25 when rarefied");
        checks.Near(dense.Raggedness, 0.45, 1e-6, "raggedness 0.45 in continuum");
        bool limits = true;
        for (double log = -12; log <= 2; log += 0.25)
        {
            for (double r = 0; r <= 1.0; r += 0.1)
            {
                (_, PlasmaFrameParams frame) = Solve(State(0.5, pink, rarefaction: r), footprint, stream with { Density = Math.Pow(10, log) }, 300, LookSettings.Default);
                limits &= frame.StreakContrast >= 0.45f * 0.3f - 1e-6f && frame.StreakContrast <= 0.9f + 1e-6f &&
                          frame.Raggedness >= 0.25f - 1e-6f && frame.Raggedness <= 0.45f + 1e-6f && frame.TrailCut == 0f;
            }
        }

        checks.Check(limits, "contrast within 0.135..0.9, raggedness within 0.25..0.45, nothing cut off the trail at the default setting");

        AdvancedLook(checks, footprint, stream, pink);

        // Hull: hot-wall behaviour and the hull-glow setting.
        (PlasmaLook hullOnly, PlasmaFrameParams hullFrame) = Solve(State(0.0, pink), footprint, stream, 2400, LookSettings.Default);
        checks.Near(Peak(hullFrame.HullRadiance), 3.4, 0.05, "hull radiance 3.4 at 2400 K");
        checks.Check(hullOnly.Visible && hullOnly.LightIntensity == 0f && Peak(hullFrame.ShockRadiance) == 0f, "hull alone is visible, without light or shock");
        (_, PlasmaFrameParams halfGlow) = Solve(State(0.0, pink), footprint, stream, 2400, new LookSettings(1f, 1f, 0.5f));
        checks.Near(Peak(halfGlow.HullRadiance), 1.7, 0.03, "hull-glow setting scales the hull");
        (PlasmaLook coldHull, PlasmaFrameParams coldFrame) = Solve(State(0.0, pink), footprint, stream, 300, LookSettings.Default);
        checks.Check(!coldHull.Visible && Peak(coldFrame.HullRadiance) < 1e-9f, "an unheated wall does not glow");

        // Visibility threshold.
        checks.Check(!Solve(State(0.003, pink), footprint, stream, 300, LookSettings.Default).Look.Visible, "B 0.003 is not visible");
        checks.Check(Solve(State(0.005, pink), footprint, stream, 300, LookSettings.Default).Look.Visible, "B 0.005 is visible");
        checks.Check(!Solve(State(0.6, pink), footprint, stream, 300, new LookSettings(0f, 1f, 1f)).Look.Visible, "intensity 0 hides the plasma");

        // Geometry pass-through and caller-owned fields.
        var owned = new PlasmaFrameParams { FlowDirection = new Vector3(0, 0, 1), Phase = 12.5f, SheathLayers = 6, WakeTubes = 4, Seed = 77 };
        PlasmaLookSolver.Solve(State(0.5, pink), earth, footprint, stream, 300, LookSettings.Default, ref owned);
        checks.Check(owned.FlowDirection == new Vector3(0, 0, 1) && owned.Phase == 12.5f && owned.SheathLayers == 6 && owned.WakeTubes == 4 && owned.Seed == 77,
            "flow direction, phase, layers, tubes and seed left alone");
        checks.Check(owned.ReferenceRadius == footprint.BodyRadius && owned.FrontExtent == footprint.FrontExtent && owned.WakeMajor == footprint.MajorRadius &&
                     owned.WakeMinor == footprint.MinorRadius && owned.WakeAngle == footprint.MajorAngle && owned.WakeStation == footprint.WakeStation,
            "footprint geometry copied");

        // A slender body with a wide thin wing: 8 m2 of frontal area inside a 5.5 x 3 m bounding ellipse.
        var winged = new FlowFootprint(7f, 7f, 5.6f, 5.5f, 3f, 0f, 6.5f, 8f, 0.6f);
        checks.Near(winged.BodyRadius, Math.Sqrt(8 / Math.PI), 1e-5, "body radius is the frontal-area disc, not the span");
        checks.Near(winged.WakeScale, Math.Sqrt(8 / (Math.PI * 5.5 * 3)), 1e-5, "wake scale shrinks the bounding ellipse to the frontal area");
        var wingedFrame = new PlasmaFrameParams();
        PlasmaLookSolver.Solve(State(0.5, pink), earth, winged, stream, 300, LookSettings.Default, ref wingedFrame);
        checks.Near(wingedFrame.ReferenceRadius, winged.BodyRadius, 1e-6, "winged body: reference radius is the body radius");
        checks.Check(MathF.Abs(wingedFrame.WakeMajor - 5.5f * winged.WakeScale) < 1e-5f && MathF.Abs(wingedFrame.WakeMinor - 3f * winged.WakeScale) < 1e-5f,
            $"winged body: wake column {wingedFrame.WakeMajor:F2} x {wingedFrame.WakeMinor:F2} m keeps the proportions at the frontal area");
        checks.Near(PlasmaLookSolver.NoseRadius(winged), winged.BodyRadius * Math.Pow(1.5 * 0.6, 2.4), 1e-5, "winged body: nose radius from the body radius");
        checks.Check(new FlowFootprint(1f, 1f, 4f, 4f, 0.05f, 0f, 0f, 0.001f, 0.1f).BodyRadius == 1f, "body radius never drops below a quarter of the cross radius");
        checks.Check(new FlowFootprint(1f, 1f, 4f, 4f, 3f, 0f, 0f, 0.01f, 0.1f).WakeScale == 0.35f, "wake scale never drops below 0.35");
        checks.Check(new FlowFootprint(3f, 3f, 1.1f, 1f, 0.5f, 0f, 0f, 2f, 1f).WakeScale == 1f && new FlowFootprint(0f, 0f, 0f, 1e-3f, 1e-3f, 0f, 0f, 0f, 0f).BodyRadius == 0f,
            "a box fills more than its ellipse (scale 1); an empty footprint has no body radius");

        // Effective nose radius.
        checks.Near(PlasmaLookSolver.NoseRadius(Footprint(2f, 2f / 3f)), 2.0, 1e-4, "a sphere's nose radius is its radius");
        checks.Near(PlasmaLookSolver.NoseRadius(Footprint(2f, 0.95f)), 2.0 * Math.Pow(1.5 * 0.95, 2.4), 1e-4, "a blunt shield is about 2.3x its base radius");
        checks.Near(PlasmaLookSolver.NoseRadius(Footprint(2f, 1f)), 2.0 * Math.Pow(1.5, 2.4), 1e-4, "a flat face");
        checks.Near(PlasmaLookSolver.NoseRadius(Footprint(2f, 0.05f)), 0.16, 1e-5, "a pointed nose is clamped at 0.08 R");
        checks.Check(PlasmaLookSolver.NoseRadius(Footprint(float.NaN, 0.5f)) == 0.0 && PlasmaLookSolver.NoseRadius(default) == 0.0, "no cross radius, no nose");
    }

    // ---------------------------------------------------------------------------------------------------------

    private static void SparkRates(CheckRunner checks)
    {
        checks.Group("physics: debris streak rate (DESIGN 4.4)");
        AtmosphereModel earth = AtmosphereFixtures.Model("Earth");
        FreeStream dense = Stream(earth, 7500, 1e-2, 250);
        FreeStream thin = Stream(earth, 7500, 1e-7, 250);
        Vector3 pink = new(1f, 0.25f, 0.45f);

        checks.Check(PlasmaLookSolver.SparkRate(300, dense, 0.0, 1f) == 0f && PlasmaLookSolver.SparkRate(LookTuning.SparkWallOnsetTemperature, dense, 0.0, 1f) == 0f,
            "a cold wall, and one at the onset temperature, sheds nothing");
        checks.Check(PlasmaLookSolver.SparkRate(LookTuning.SparkWallFullTemperature, dense, 0.0, 1f) == 1f && PlasmaLookSolver.SparkRate(2400, dense, 0.0, 1f) == 1f,
            "a hot wall in dense continuum flow sheds at the full rate");
        checks.Check(PlasmaLookSolver.SparkRate(2400, dense, LookTuning.SparkRarefactionLimit, 1f) == 0f && PlasmaLookSolver.SparkRate(2400, dense, 1.0, 1f) == 0f,
            "rarefied flow sheds nothing");
        checks.Check(PlasmaLookSolver.SparkRate(2400, dense with { Density = 0.0 }, 0.0, 1f) == 0f && PlasmaLookSolver.SparkRate(2400, dense with { Speed = 0.0 }, 0.0, 1f) == 0f,
            "no dynamic pressure, no sparks");
        double q = 0.5 * thin.Density * thin.Speed * thin.Speed;
        checks.Check(PlasmaLookSolver.SparkRate(2400, thin, 0.0, 1f) < 0.01f, $"almost none at {q:F1} Pa of dynamic pressure");

        float mid = PlasmaLookSolver.SparkRate(1250, dense, 0.0, 1f);
        checks.Near(mid, 0.5, 1e-4, "half way between onset and full wall temperature: half the rate");
        checks.Near(PlasmaLookSolver.SparkRate(1250, dense, 0.0, 0.5f), 0.25, 1e-4, "the debris setting scales the rate");
        checks.Near(PlasmaLookSolver.SparkRate(1250, dense, 0.0, 2f), 1.0, 1e-4, "debris 2 doubles the rate");
        checks.Check(PlasmaLookSolver.SparkRate(2400, dense, 0.0, 0f) == 0f, "debris 0 turns sparks off");
        checks.Check(PlasmaLookSolver.SparkRate(2400, dense, 0.0, 1f) == 1f && PlasmaLookSolver.SparkRate(2400, dense, 0.0, 6.5f) == 6.5f
                     && PlasmaLookSolver.SparkRate(2400, dense, 0.0, 10f) == LookTuning.MaxSparkRate && PlasmaLookSolver.SparkRate(2400, dense, 0.0, 40f) == LookTuning.MaxSparkRate,
            "at full heating the rate is the debris setting: 1 at 1, more above it, at most 10");

        checks.Check(PlasmaLookSolver.SparkSlots(96, 1f) == 96 && PlasmaLookSolver.SparkSlots(96, 0.25f) == 96 && PlasmaLookSolver.SparkSlots(96, 0f) == 96,
            "up to a debris setting of 1 the quality's slot count is drawn");
        checks.Check(PlasmaLookSolver.SparkSlots(48, 2f) == 96 && PlasmaLookSolver.SparkSlots(96, 1.5f) == 144,
            "above 1 the slots grow with the setting");
        checks.Check(PlasmaLookSolver.SparkSlots(96, 10f) == 960 && PlasmaLookSolver.SparkSlots(192, 10f) == SparkEmitters.MaxCount * LookTuning.MaxSparkCopies
                     && PlasmaLookSolver.SparkSlots(96, float.NaN) == 96 && PlasmaLookSolver.SparkSlots(0, 5f) == 0,
            $"at most {SparkEmitters.MaxCount * LookTuning.MaxSparkCopies} (the most emitters a mesh has, {LookTuning.MaxSparkCopies} times); nonsense debris draws the quality's count, no slots stay none");
        checks.Check(PlasmaLookSolver.SparkInstances(96, 256) == 96 && PlasmaLookSolver.SparkInstances(96, 40) == 96 && PlasmaLookSolver.SparkInstances(960, 40) == 160
                     && PlasmaLookSolver.SparkInstances(960, 256) == 960 && PlasmaLookSolver.SparkInstances(96, 0) == 0 && PlasmaLookSolver.SparkInstances(0, 256) == 0,
            "instances: the slots, at most the emitters once per copy of the draw");
        bool seedsDiffer = true;
        foreach (int seed in new[] { 0, 9, 200, 255 })
        {
            var copies = new HashSet<int>();
            for (int copy = 0; copy < LookTuning.MaxSparkCopies; copy++) copies.Add(PlasmaLookSolver.SparkCopySeed(seed, copy));
            seedsDiffer &= copies.Count == LookTuning.MaxSparkCopies && PlasmaLookSolver.SparkCopySeed(seed, 0) == seed && copies.All(c => c is >= 0 and <= 255);
        }

        checks.Check(seedsDiffer, "every copy of the spark draw has its own 8-bit seed, the first the vehicle's");

        bool monotonic = true;
        float last = -1f;
        for (double wall = 300; wall <= 2600; wall += 25)
        {
            float rate = PlasmaLookSolver.SparkRate(wall, Stream(earth, 7500, 2e-5, 250), 0.0, 1f);
            monotonic &= rate >= last;
            last = rate;
        }

        last = -1f;
        for (double log = -8; log <= 0; log += 0.1)
        {
            float rate = PlasmaLookSolver.SparkRate(1500, Stream(earth, 7500, Math.Pow(10, log), 250), 0.0, 1f);
            monotonic &= rate >= last;
            last = rate;
        }

        last = 2f;
        for (double r = 0; r <= 1.0; r += 0.02)
        {
            float rate = PlasmaLookSolver.SparkRate(1500, dense, r, 1f);
            monotonic &= rate <= last;
            last = rate;
        }

        checks.Check(monotonic, "rises with wall temperature and density, falls with rarefaction");

        bool safe = true;
        double[] bad = [double.NaN, double.PositiveInfinity, double.NegativeInfinity, -1.0, 1e300];
        foreach (double value in bad)
        {
            foreach (float debris in new[] { float.NaN, float.PositiveInfinity, -1f, 1f, 25f })
            {
                float a = PlasmaLookSolver.SparkRate(value, dense, 0.0, debris);
                float b = PlasmaLookSolver.SparkRate(2000, new FreeStream(value, value, value, value, value), value, debris);
                float most = debris == 1f ? 1f : LookTuning.MaxSparkRate;
                safe &= a >= 0f && a <= most && b >= 0f && b <= most;
            }
        }

        checks.Check(safe && PlasmaLookSolver.SparkRate(2000, dense, 0.0, float.NaN) == 0f, "nonsense input gives a rate in 0..1 at debris 1 and in 0..10 above (NaN debris gives 0)");

        FlowFootprint footprint = Footprint();
        FreeStream stream = AtmosphereFixtures.Flight("earth-70km").Stream;
        (_, PlasmaFrameParams hot) = Solve(State(0.5, pink), footprint, stream, 2400, LookSettings.Default);
        checks.Check(hot.SparkRate > 0.5f && hot.SparkRate == PlasmaLookSolver.SparkRate(2400, stream, 0.05, 1f),
            $"Solve sets the rate of a hot entry ({hot.SparkRate:F2} at {0.5 * stream.Density * stream.Speed * stream.Speed:F0} Pa)");
        (_, PlasmaFrameParams cold) = Solve(State(0.5, pink), footprint, stream, 300, LookSettings.Default);
        checks.Check(cold.SparkRate == 0f, "Solve: a cold wall under a bright shock sheds nothing");
        (_, PlasmaFrameParams hullOnly) = Solve(State(0.0, pink), footprint, stream, 2400, LookSettings.Default);
        checks.Check(hullOnly.SparkRate == 0f, "Solve: no plasma drawn, no sparks (they take the shock and wake colours)");
        // As the glow goes out with the wall still hot, the sparks go with it: no step where the plasma stops being drawn.
        float full = PlasmaLookSolver.SparkRate(2400, stream, 0.05, 1f);
        float lastRate = 0f, largestStep = 0f;
        bool rising = true;
        for (int i = 0; i <= 100; i++)
        {
            double b = LookTuning.SparkFullBrightness * 1.2 * i / 100.0;
            (_, PlasmaFrameParams faint) = Solve(State(b, pink), footprint, stream, 2400, LookSettings.Default);
            rising &= faint.SparkRate >= lastRate - 1e-6f;
            largestStep = MathF.Max(largestStep, faint.SparkRate - lastRate);
            lastRate = faint.SparkRate;
        }

        (_, PlasmaFrameParams justDrawn) = Solve(State(LookTuning.VisibleBrightness * 1.5, pink), footprint, stream, 2400, LookSettings.Default);
        checks.Check(rising && largestStep < 0.03f * full && lastRate == full && justDrawn.SparkRate < 0.01f * full,
            $"Solve: the sparks come in with the plasma (rate {justDrawn.SparkRate:F4} just above the drawing line, full rate {full:F2} from B = {LookTuning.SparkFullBrightness}; largest step {largestStep:F4} per 0.0012 of B)");
        (_, PlasmaFrameParams off) = Solve(State(0.5, pink), footprint, stream, 2400, LookSettings.Default with { Debris = 0f });
        checks.Check(off.SparkRate == 0f, "Solve: debris 0 turns sparks off");
        var owned = new PlasmaFrameParams { SparkCount = 64 };
        PlasmaLookSolver.Solve(State(0.5, pink), earth, footprint, stream, 2400, LookSettings.Default, ref owned);
        checks.Check(owned.SparkCount == 64, "Solve leaves the spark count to the caller");
    }

    // ---------------------------------------------------------------------------------------------------------
    // The animation clock (DESIGN 2, Motion).

    private static void AnimationSpeed(CheckRunner checks)
    {
        checks.Group("physics: animation clock follows the simulation's speed, capped (DESIGN 2, Motion)");
        checks.Check(AnimationClock.SpeedFor(1.0, 1.0) == 1.0, "1x: real time");
        checks.Check(AnimationClock.SpeedFor(0.0, 1.0) == 0.0, "paused: stands still");
        checks.Check(AnimationClock.SpeedFor(0.25, 1.0) == 0.25 && AnimationClock.SpeedFor(0.5, 1.0) == 0.5, "slow motion: slower");
        checks.Check(AnimationClock.SpeedFor(4.0, 1.0) == 4.0 && AnimationClock.SpeedFor(10.0, 1.0) == 10.0, "4x and 10x: as fast");
        checks.Check(AnimationClock.SpeedFor(50.0, 1.0) == AnimationClock.MaxSpeed && AnimationClock.SpeedFor(1e7, 1.0) == AnimationClock.MaxSpeed,
            $"50x and 10 000 000x: held at {AnimationClock.MaxSpeed}x");
        checks.Check(AnimationClock.MaxSpeed == 10.0, "the cap is 10x");
        checks.Check(AnimationClock.SpeedFor(10.0, 0.5) == 5.0 && AnimationClock.SpeedFor(1.0, 0.8) == 0.8,
            "a simulation that falls behind slows the motion with it");
        checks.Check(AnimationClock.SpeedFor(40.0, 0.5) == AnimationClock.MaxSpeed, "the cap applies to the speed reached");
        checks.Check(AnimationClock.SpeedFor(4.0, double.NaN) == 4.0 && AnimationClock.SpeedFor(4.0, 3.0) == 4.0 && AnimationClock.SpeedFor(4.0, -1.0) == 0.0,
            "a share reached outside 0..1 is clamped, and a missing one counts as all of it");
        checks.Check(AnimationClock.SpeedFor(double.NaN, 1.0) == 0.0 && AnimationClock.SpeedFor(-2.0, 1.0) == 0.0
                     && AnimationClock.SpeedFor(double.PositiveInfinity, 1.0) == AnimationClock.MaxSpeed,
            "a speed that is not a number or negative stands still; an infinite one is held at the cap");

        // Frames of a quarter of a second, so that four of them make a second exactly.
        var clock = new AnimationClock();
        double total = 0.0;
        for (int i = 0; i < 3; i++) total += clock.Advance(0.25, 4.0, 1.0);
        checks.Check(clock.MeasuredRate == 0.0, "nothing is measured before a whole second has passed");
        total += clock.Advance(0.25, 4.0, 1.0);
        checks.Check(total == 4.0, "one real second at 4x moves the motion on by 4 s");
        checks.Check(clock.MeasuredRate == 4.0, "and the clock measures 4 animation seconds per real second");
        total = 0.0;
        for (int i = 0; i < 4; i++) total += clock.Advance(0.25, 100.0, 1.0);
        checks.Check(total == 10.0 && clock.MeasuredRate == 10.0, "a second at 100x moves it on by 10 s, and measures 10");
        checks.Check(clock.Advance(0.016, 0.0, 1.0) == 0.0 && clock.Speed == 0.0, "paused: a frame moves nothing");
        checks.Check(clock.Advance(double.NaN, 1.0, 1.0) == 0.0 && clock.Advance(-1.0, 1.0, 1.0) == 0.0,
            "a frame time that is not a number or negative moves nothing");
    }

    // ---------------------------------------------------------------------------------------------------------
    // The light's flicker (DESIGN 6, Lights).

    private static void LightFlickers(CheckRunner checks)
    {
        checks.Group("physics: light flicker (DESIGN 6, Lights)");
        const float max = LightFlicker.MaxDepth;
        const float tuned = LookTuning.LightFlickerDepth;
        const float step = 0.25f; // 131 072 points over the wrap: every term's cycles are far fewer
        int samples = (int)(LightFlicker.PhaseCycle / step);

        bool steady = true;
        foreach (float phase in new[] { 0f, 0.5f, 117.3f, 9000f, 32767.75f, float.NaN })
        {
            foreach (uint seed in new uint[] { 0, 7, 255, uint.MaxValue })
            {
                for (int light = 0; light < 2; light++)
                {
                    steady &= LightFlicker.Factor(phase, seed, light, 0f) == 1f && LightFlicker.Factor(phase, seed, light, -0.3f) == 1f
                              && LightFlicker.Factor(phase, seed, light, float.NaN) == 1f;
                }
            }
        }

        checks.Check(steady, "depth 0 (or negative, or not a number) gives exactly 1");

        // Mean, range and RMS over the whole wrap, at the deepest flicker and at the tuned one.
        double worstMean = 0.0, rmsTuned = double.MaxValue, rmsMax = double.MaxValue;
        float lowMax = float.MaxValue, highMax = float.MinValue, lowTuned = float.MaxValue, highTuned = float.MinValue;
        bool clamped = true;
        foreach (uint seed in new uint[] { 0, 1, 42, 200, 255 })
        {
            for (int light = 0; light < 2; light++)
            {
                double sumMax = 0.0, squaresMax = 0.0, sumTuned = 0.0, squaresTuned = 0.0;
                for (int i = 0; i < samples; i++)
                {
                    float phase = i * step;
                    float deep = LightFlicker.Factor(phase, seed, light, max);
                    float flicker = LightFlicker.Factor(phase, seed, light, tuned);
                    if ((i & 63) == 0) clamped &= LightFlicker.Factor(phase, seed, light, 5f) == deep;
                    sumMax += deep;
                    squaresMax += (deep - 1.0) * (deep - 1.0);
                    sumTuned += flicker;
                    squaresTuned += (flicker - 1.0) * (flicker - 1.0);
                    lowMax = MathF.Min(lowMax, deep);
                    highMax = MathF.Max(highMax, deep);
                    lowTuned = MathF.Min(lowTuned, flicker);
                    highTuned = MathF.Max(highTuned, flicker);
                }

                worstMean = Math.Max(worstMean, Math.Max(Math.Abs(sumMax / samples - 1.0), Math.Abs(sumTuned / samples - 1.0)));
                rmsMax = Math.Min(rmsMax, Math.Sqrt(squaresMax / samples));
                rmsTuned = Math.Min(rmsTuned, Math.Sqrt(squaresTuned / samples));
            }
        }

        checks.Check(worstMean < 1e-3, $"the mean over the phase's wrap is 1 (worst {worstMean:G3} off, 5 seeds x 2 lights, depth {tuned} and {max})");
        checks.Check(lowMax >= 1f - max && highMax <= 1f + max && lowMax > 0f,
            $"at the deepest flicker ({max}) the light stays within 1 +- {max} and above 0 ({lowMax:F3} to {highMax:F3})");
        checks.Check(lowTuned >= 1f - tuned && highTuned <= 1f + tuned,
            $"at the tuned depth ({tuned}) within 1 +- {tuned} ({lowTuned:F3} to {highTuned:F3})");
        checks.Check(clamped, $"a depth above {max} is drawn at {max}");
        checks.Check(rmsTuned > 0.05 && rmsMax > 0.05 * max / tuned,
            $"it varies: RMS {rmsTuned:F4} at the tuned depth, {rmsMax:F4} at {max} (least of 5 seeds x 2 lights)");

        // No step where the phase wraps: the jump from the last point before the wrap to 0 is no larger than the
        // largest between neighbours anywhere else.
        bool continuous = true;
        double worstJump = 0.0, worstNeighbour = 0.0;
        foreach (uint seed in new uint[] { 0, 42, 255 })
        {
            for (int light = 0; light < 2; light++)
            {
                double largest = 0.0;
                float last = LightFlicker.Factor(0f, seed, light, max);
                for (int i = 1; i < samples; i++)
                {
                    float next = LightFlicker.Factor(i * step, seed, light, max);
                    largest = Math.Max(largest, Math.Abs(next - last));
                    last = next;
                }

                double jump = Math.Abs(LightFlicker.Factor(0f, seed, light, max) - last);
                double atWrap = Math.Abs(LightFlicker.Factor((float)LightFlicker.PhaseCycle, seed, light, max) - LightFlicker.Factor(0f, seed, light, max));
                continuous &= jump <= largest + 1e-6 && atWrap < 1e-5;
                worstJump = Math.Max(worstJump, jump);
                worstNeighbour = Math.Max(worstNeighbour, largest);
            }
        }

        checks.Check(continuous,
            $"no step where the phase wraps (largest jump across it {worstJump:G3}, between neighbours {step} apart {worstNeighbour:G3})");

        bool same = true;
        for (int i = 0; i < 4096; i++)
        {
            float phase = i * 7.919f;
            same &= LightFlicker.Factor(phase, 99, 1, tuned) == LightFlicker.Factor(phase, 99, 1, tuned)
                    && LightFlicker.Factor(phase, 3, 0, max) == LightFlicker.Factor(phase, 3, 0, max);
        }

        checks.Check(same, "the same inputs give the same light");

        // Two lights of a vehicle, and the same light of two vehicles, do not pulse together, over the wrap or over a
        // minute of flight at peak heating, for any 8-bit seed. A vehicle's two lights share no frequency, so over the
        // wrap they are uncorrelated outright; two vehicles' terms can share one by chance, so they are only held apart.
        const float wrapStep = 1f; // 32 768 points: the fastest term makes about 5500 cycles
        int points = (int)(LightFlicker.PhaseCycle / wrapStep);
        int minute = (int)(60f * PlasmaLookSolver.ScrollRate(0.42f) / wrapStep);
        var shock = new float[points];
        var wake = new float[points];
        var previous = new float[points];
        double worstLights = 0.0, worstSeeds = 0.0, worstLightsMinute = 0.0, worstSeedsMinute = 0.0, meanLightsMinute = 0.0;
        for (uint seed = 0; seed < 256; seed++)
        {
            for (int i = 0; i < points; i++)
            {
                shock[i] = LightFlicker.Factor(i * wrapStep, seed, LightFlicker.ShockLight, max);
                wake[i] = LightFlicker.Factor(i * wrapStep, seed, LightFlicker.WakeLight, max);
            }

            worstLights = Math.Max(worstLights, Math.Abs(Correlation(shock, wake, points)));
            double lightsMinute = Math.Abs(Correlation(shock, wake, minute));
            worstLightsMinute = Math.Max(worstLightsMinute, lightsMinute);
            meanLightsMinute += lightsMinute / 256.0;
            if (seed > 0)
            {
                worstSeeds = Math.Max(worstSeeds, Math.Abs(Correlation(shock, previous, points)));
                worstSeedsMinute = Math.Max(worstSeedsMinute, Math.Abs(Correlation(shock, previous, minute)));
            }

            (shock, previous) = (previous, shock);
        }

        checks.Check(worstLights < 0.01, $"over the wrap a vehicle's shock and wake lights are uncorrelated (worst |r| {worstLights:F4} of 256 seeds)");
        checks.Check(worstLightsMinute < 0.6 && meanLightsMinute < 0.25,
            $"over a minute at peak heating ({minute} phase units) they differ (|r| {meanLightsMinute:F3} on average, at worst {worstLightsMinute:F3})");
        checks.Check(worstSeeds < 0.5 && worstSeedsMinute < 0.6,
            $"neighbouring seeds differ (worst |r| {worstSeeds:F3} over the wrap, {worstSeedsMinute:F3} over the minute)");

        // The depth follows the glow's turbulence: none at onset, the tuned depth once turbulent.
        checks.Check(LightFlicker.Depth(0f) == 0f && LightFlicker.Depth(LookTuning.TurbulenceOnsetBrightness) == 0f
                     && LightFlicker.Depth(float.NaN) == 0f && LightFlicker.Depth(-1f) == 0f,
            "a steady light at the onset of the glow (and for nonsense brightness)");
        checks.Check(LightFlicker.Depth(LookTuning.TurbulenceFullBrightness) == tuned && LightFlicker.Depth(1f) == tuned
                     && LightFlicker.Depth(5f) == tuned,
            $"the tuned depth ({tuned}) once the glow is turbulent");
        bool rising = true, matches = true;
        float lastDepth = 0f;
        for (int i = 0; i <= 200; i++)
        {
            float b = i / 200f;
            float depth = LightFlicker.Depth(b);
            rising &= depth >= lastDepth;
            lastDepth = depth;
            float turbulence = (PlasmaLookSolver.ScrollRate(b) - LookTuning.ScrollCalm - LookTuning.ScrollPerBrightness * b) / LookTuning.ScrollTurbulent;
            matches &= MathF.Abs(depth - tuned * turbulence) < 1e-5f;
        }

        checks.Check(rising && matches, "the depth rises with brightness on the scroll rate's turbulence");

        // A caller may give the jitter more of the swing (a light at a cabin's window): the default share is the
        // tuned one, the mean stays 1, the range stays within the depth, and more jitter changes faster.
        bool sameShare = true;
        double meanHalf = 0.0, stepTuned = 0.0, stepHalf = 0.0;
        float lowHalf = float.MaxValue, highHalf = float.MinValue;
        float lastTuned = LightFlicker.Factor(0f, 9, 2, max), lastHalf = LightFlicker.Factor(0f, 9, 2, max, 0.5f);
        for (int i = 0; i < samples; i++)
        {
            float phase = i * step;
            float half = LightFlicker.Factor(phase, 9, 2, max, 0.5f);
            float byDefault = LightFlicker.Factor(phase, 9, 2, max);
            sameShare &= byDefault == LightFlicker.Factor(phase, 9, 2, max, LookTuning.LightSurgeShare)
                         && byDefault == LightFlicker.Factor(phase, 9, 2, max, float.NaN);
            meanHalf += half / samples;
            lowHalf = MathF.Min(lowHalf, half);
            highHalf = MathF.Max(highHalf, half);
            // Neighbours half a phase unit apart: a frame at 30 frames a second at peak heating is about 2.
            if ((i & 1) == 0)
            {
                stepTuned += Math.Abs(byDefault - lastTuned);
                stepHalf += Math.Abs(half - lastHalf);
                lastTuned = byDefault;
                lastHalf = half;
            }
        }

        checks.Check(sameShare && Math.Abs(meanHalf - 1.0) < 1e-3 && lowHalf >= 1f - max && highHalf <= 1f + max && stepHalf > 1.2 * stepTuned,
            $"a given surge share: the default is the tuned one, mean {meanHalf:F4}, range {lowHalf:F3} to {highHalf:F3}; "
            + $"at half the swing changes {stepHalf / stepTuned:F2} times as fast");

        float sink = 0f;
        for (int i = 0; i < 1000; i++) sink += LightFlicker.Factor(i * 3.1f, (uint)i, i & 1, tuned);
        long before = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < 100000; i++) sink += LightFlicker.Factor(i * 3.1f, (uint)i, i & 1, tuned);
        TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        checks.Check(allocated == 0 && float.IsFinite(sink), $"100,000 flicker factors allocate nothing ({allocated} bytes)");
        Console.WriteLine($"     LightFlicker.Factor: {elapsed.TotalMilliseconds * 1.0e6 / 100000:F0} ns per call");
    }

    /// <summary>Pearson correlation of the first <paramref name="count"/> points of two series.</summary>
    private static double Correlation(float[] a, float[] b, int count)
    {
        double meanA = 0.0, meanB = 0.0;
        for (int i = 0; i < count; i++)
        {
            meanA += a[i];
            meanB += b[i];
        }

        meanA /= count;
        meanB /= count;
        double ab = 0.0, aa = 0.0, bb = 0.0;
        for (int i = 0; i < count; i++)
        {
            double da = a[i] - meanA, db = b[i] - meanB;
            ab += da * db;
            aa += da * da;
            bb += db * db;
        }

        return aa > 0.0 && bb > 0.0 ? ab / Math.Sqrt(aa * bb) : 0.0;
    }

    // ---------------------------------------------------------------------------------------------------------

    private static void Allocations(CheckRunner checks)
    {
        checks.Group("physics: allocation-free per-frame path");
        AtmosphereModel[] models = [AtmosphereFixtures.Model("Earth"), AtmosphereFixtures.Model("Jupiter"), AtmosphereFixtures.Model("Titan")];
        FreeStream[] streams =
        [
            AtmosphereFixtures.Flight("earth-70km").Stream, AtmosphereFixtures.Flight("jupiter-galileo-peak").Stream,
            AtmosphereFixtures.Flight("titan-huygens").Stream, AtmosphereFixtures.Flight("earth-2kms-30km").Stream,
            new FreeStream(1e-3, 80, 270, 330, 600), new FreeStream(double.NaN, 0, 0, 0, 0),
        ];
        FlowFootprint footprint = Footprint();
        LookSettings settings = LookSettings.Default;
        PlasmaFrameParams frame = default;
        double sink = 0.0;
        void Loop(int count)
        {
            for (int i = 0; i < count; i++)
            {
                AtmosphereModel model = models[i % models.Length];
                FreeStream stream = streams[i % streams.Length];
                IShockGas gas = model.Staircase;
                EntryState state = EntryModel.Evaluate(stream, model, gas, 1.0 + (i & 3), 1200.0 + (i & 7) * 100.0);
                PlasmaLook look = PlasmaLookSolver.Solve(state, model, footprint, stream, 1500.0, settings, ref frame);
                sink += state.Brightness + look.ScrollRate;
            }
        }

        Loop(500);
        long before = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        Loop(10000);
        TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        checks.Check(allocated == 0, $"10,000 Evaluate + Solve calls allocate nothing ({allocated} bytes)");
        checks.Check(double.IsFinite(sink), "allocation loop produced finite results");
        Console.WriteLine($"     Evaluate + Solve: {elapsed.TotalMilliseconds * 1000.0 / 10000:F2} us per call (staircase gas)");
    }

    // ---------------------------------------------------------------------------------------------------------
    // Helpers.

    private static FreeStream Stream(AtmosphereModel model, double speed, double density, double temperature)
    {
        double r = model.SpecificGasConstant;
        return new FreeStream(density, density * r * temperature, temperature, Math.Sqrt(model.ColdGamma * r * temperature), speed);
    }

    private static (EntryState State, double Wall, PlasmaLook Look, PlasmaFrameParams Frame) Look(string name, double? wall = null)
    {
        FlightCase flight = AtmosphereFixtures.Flight(name);
        AtmosphereModel model = AtmosphereFixtures.Model(flight.Atmosphere);
        FreeStream stream = flight.Stream;
        double steady = EntryModel.SteadyWallTemperature(stream, model, model.Staircase, flight.NoseRadius);
        double used = wall ?? steady;
        EntryState state = EntryModel.Evaluate(stream, model, model.Staircase, flight.NoseRadius, used);
        PlasmaFrameParams frame = default;
        PlasmaLook look = PlasmaLookSolver.Solve(state, model, Footprint(), stream, used, LookSettings.Default, ref frame);
        return (state, steady, look, frame);
    }

    private static (PlasmaLook Look, PlasmaFrameParams Frame) Solve(EntryState state, FlowFootprint footprint, FreeStream stream, double wall, LookSettings settings, AtmosphereModel? atmosphere = null)
    {
        PlasmaFrameParams frame = default;
        PlasmaLook look = PlasmaLookSolver.Solve(state, atmosphere ?? AtmosphereFixtures.Model("Earth"), footprint, stream, wall, settings, ref frame);
        return (look, frame);
    }

    private static EntryState State(double brightness, Vector3 tint, double standoff = 0.05, double meanFreePath = 1e-3, double rarefaction = 0.05) =>
        new(25, 6000, 0.06, 5000, -7, tint, -9, brightness, 6e5, 1900, standoff, meanFreePath, rarefaction, brightness > 0);

    private static FlowFootprint Footprint(float cross = 2.05f, float bluntness = 0.9f) =>
        new(1.2f, 2.6f, cross, 2.05f, 1.9f, 0.3f, -0.4f, 13.2f, bluntness);

    private static bool IsPink(Vector3 t) => t.X == 1f && t.Z > t.Y && t.Y < 0.5f && t.Z < 0.7f;

    private static bool IsViolet(Vector3 t) => t.Z == 1f && t.X > t.Y && t.X < 0.6f && t.Y < 0.3f;

    private static bool IsOrange(Vector3 c) => c.X > 0f && c.Y / c.X > 0.05f && c.Y / c.X < 0.4f && c.Z / c.X < 0.05f;

    private static float Peak(Vector3 v) => MathF.Max(v.X, MathF.Max(v.Y, v.Z));

    private static bool Close(Vector3 a, Vector3 b) => Vector3.Distance(a, b) < 0.011f;

    private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static bool AllFinite(in EntryState s) =>
        double.IsFinite(s.Mach) && double.IsFinite(s.ShockTemperature) && double.IsFinite(s.DensityRatio) && double.IsFinite(s.PostShockPressure) &&
        double.IsFinite(s.EmissionLog10) && Finite(s.Tint) && double.IsFinite(s.LuminosityLog) && double.IsFinite(s.Brightness) &&
        double.IsFinite(s.ConvectiveHeatFlux) && double.IsFinite(s.WallEquilibriumTemperature) && double.IsFinite(s.Standoff) &&
        double.IsFinite(s.MeanFreePath) && double.IsFinite(s.Rarefaction) && s.Brightness is >= 0 and <= 1 && s.DensityRatio is >= 0 and <= 1 &&
        s.Rarefaction is >= 0 and <= 1 && s.ConvectiveHeatFlux >= 0 && s.WallEquilibriumTemperature >= 0;

    private static bool FrameFinite(in PlasmaFrameParams f) =>
        float.IsFinite(f.ReferenceRadius) && float.IsFinite(f.FrontExtent) && float.IsFinite(f.Standoff) && float.IsFinite(f.StreamerLength) &&
        float.IsFinite(f.WakeMajor) && float.IsFinite(f.WakeMinor) && float.IsFinite(f.WakeAngle) && float.IsFinite(f.WakeStation) &&
        float.IsFinite(f.WakeLength) && Finite(f.ShockRadiance) && Finite(f.WakeRadiance) && Finite(f.HullRadiance) &&
        float.IsFinite(f.Raggedness) && float.IsFinite(f.StreakContrast) && f.TrailCut is >= 0f and <= 1f &&
        f.Standoff >= 0 && f.WakeLength >= 0 && f.StreamerLength >= 0 && f.SparkRate >= 0f && f.SparkRate <= LookTuning.MaxSparkRate;

    /// <summary>A shock gas that returns the same (possibly nonsensical) value for everything.</summary>
    private sealed class BrokenGas(double value) : IShockGas
    {
        public double Value => value;

        public double FrozenEnthalpy(double temperature) => value;

        public ShockGasState Equilibrium(double enthalpy, double pressure) => new(value, value);
    }
}
