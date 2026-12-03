# Atmosphere and flight-state data for falling-star

This note covers game build **2026.11.25.5949**. Decompiled paths are relative to `repos/ksa-game-assemblies/current/decomp/`. Content paths are relative to `repos/ksa-game-assemblies/current/Content/`.

Each statement carries a tag:
- **[V] VERIFIED** means it was read directly in the decompiled code or the content XML. Numbers marked "derived" were computed by a script that reproduces the game's own code, step by step, on the shipped XML.
- **[I] INFERENCE** means it is a reasoned conclusion or a design suggestion that the code does not state.

The scratch scripts that produced the derived numbers were `catalog.py` and `plasma.py`. They lived in a session scratchpad and are not shipped with the mod.

---

## 0. Summary

- **[V] One model drives every atmosphere.** Each one is a `PhysicalAtmosphere`: a piecewise-linear temperature profile, integrated hydrostatically against a single `AtmosphericMixture`.
- **[V] Each mixture carries three things:**
  - its composition, as mole fractions of `Substance`s;
  - a **frozen** property table covering 30–3000 K;
  - an **equilibrium shock-heated gas table**, indexed by ln h and ln p. It gives temperature, molar mass, γ, isentropic γ and chemical enthalpy up to h = 5e9 J/kg, which is roughly 100 km/s.
- **[V] The game never calls the equilibrium table** (`AtmosphericMixture.ComputeEquilibriumState`), but the method is public. It is the best plasma-physics data source available to falling-star.
- **[V] The air co-rotates rigidly with the body, and there is no wind model.** Air-relative velocity is `v_CCI − ω×r_CCI`, with ω along CCI +Z.
- **[V] There are 12 atmospheric bodies,** but only in the Sol-type systems. 10 gas species appear.
- **[V] There is no re-entry heating or glow model in the game.** Only skin-friction stagnation terms and a q-based `FxTemperature` exist.

---

## 1. How an atmosphere is built and evaluated

### 1.1 Loading chain [V]

1. The XML `<Atmosphere>` element is read into `AtmosphereReference` (`KSA/AtmosphereReference.cs` L8 `Visual`, L11 `Physical`).
2. `PhysicalAtmosphereReference` (`KSA/PhysicalAtmosphereReference.cs`) holds `SeaLevelPressure` (a `PressureReference`, default 101325 Pa), `<Mixture Ref=…>` and `<TemperatureProfile><Point Km= K=/>`.
3. `PhysicalAtmosphereReference.Create(CelestialTemplate body, AtmosphericMixture mixture)` (L29) computes `surfaceGravity = 6.6743E-11·Mass/R²`.
4. `AtmosphereLibrary` (`KSA/AtmosphereLibrary.cs`, static) does the building:
   - `Build` is registered post-load in `KSA/GameContentTags.cs` L94.
   - `Clear` is called from `KSA/ModLibrary.cs` L235.
   - Public API: `public static PhysicalAtmosphere? TryGet(KeyHash bodyHash)` (L15) and `public static PhysicalAtmosphere Rebuild(AstronomicalTemplate body)` (L99).
   - It logs a warning if γ falls outside [1.1, 1.6667].
5. The `Astronomical` constructor caches `_physicalAtmosphere = AtmosphereLibrary.TryGet(bodyTemplate.Hash)`.
   - Accessors: `public PhysicalAtmosphere? GetPhysicalAtmosphere()` (`KSA/Astronomical.cs` L413) and `public AtmosphereReference? GetAtmosphereReference()` (L408).
   - `RebuildPhysicalAtmosphere()` (L418) replaces the reference. Its only caller is the atmosphere debug UI (`KSA/AtmosphereRenderer.cs` L1852).

### 1.2 `PhysicalAtmosphere` (`KSA/PhysicalAtmosphere.cs`) [V]

```csharp
public sealed class PhysicalAtmosphere {
  public const double MIN_PRESSURE = 0.0001;   // L10
  public const double MIN_DENSITY  = 1E-09;    // L12
  public readonly AtmosphericMixture Mixture;  // L18
  public readonly double Height;               // L20, metres above MeanRadius
  public readonly double OxygenVolumeFraction; // L22, Mixture.FindMoleFraction("O2")
  public double SeaLevelPressure { get; }      // L40
  public double SeaLevelDensity  { get; }      // L42
  internal PhysicalAtmosphere(AtmosphericMixture, double radius, double surfaceGravity,
                              double seaLevelPressure, ReadOnlySpan<double> altitudes,
                              ReadOnlySpan<double> temperatures);            // L44
  public AtmosphericConditions ComputeConditionsAtAltitude(double altitude); // L91
  public double ComputePressureAtAltitude(double altitude);                  // L111
  public double ComputeDensityAtAltitude(double altitude);                   // L116
  public double ComputeTemperatureAtAltitude(double altitude);               // L121
  public double ComputeDynamicPressure(double3 position, double airspeed);   // L168: 0.5·ρ(|pos|−R)·v²
  public (double Min, double Max) FindGammaRange();                          // L173
}
public readonly record struct AtmosphericConditions(double Pressure, double Temperature, double Density);
```

**The model:**
- Geopotential altitude is `z = R·h/(R+h)`.
- Each layer has a linear lapse rate in z between profile points. Pressure follows `p = p_b·(T/T_b)^(−g0/(Rs·λ))`, or `p = p_b·exp(−g0·Δz/(Rs·T_b))` when λ = 0.
- g0 is surface gravity. Rs is the mixture's specific gas constant.
- Above the last profile point the lapse rate is 0, so the air is isothermal.
- Below z = 0 the code uses `min(λ0, 0)`.
- Density is `p/(Rs·T)`.

**What `Height` means:** it is the altitude where pressure drops below 1e-4 Pa **and** density below 1e-9 kg/m³, found by bisection (`FindBoundaryAltitude`).

**Costs and limits:**
- `ComputeConditionsAtAltitude` costs one `Array.BinarySearch` plus one `Pow` or `Exp`.
- It does **not** clamp at `Height`; it keeps extrapolating isothermally above it.
- The class is immutable after construction, so it is **thread-safe**.

### 1.3 `AtmosphericMixture` (`KSA/AtmosphericMixture.cs`) [V]

```csharp
public sealed class AtmosphericMixture {
  public required string Id;                              // L9  e.g. "EarthAtmosphere"
  public required string Name;                            // L11 e.g. "Air"
  public required AtmosphericComponent[] Components;      // L13 struct { Gas Gas; double MoleFraction; }
  public required double MolarMass;                       // L15 kg/mol = Σ x_i·Gas.MolarMass
  public required ThermalCondition[] FrozenConditions;    // L17
  public required EquilibriumGasTable EquilibriumConditions; // L19
  public double SpecificGasConstant => 8.31446261815324 / MolarMass;  // L21
  public double FindMoleFraction(KeyHash substanceHash);  // L23 compares component.Gas.Substance.Hash
  public double ComputeGamma(double T);                   // L37 frozen-table interpolation
  public double ComputeSpeedOfSound(double T);            // L43 sqrt(γ(T)·Rs·T)
  public double ComputeDynamicViscosity(double T);        // L48 T^0.7 power law outside table
  public double ComputePrandtlNumber(double T);           // L63
  public double ComputeEnthalpy(double T);                // L73 J/kg, 0 K reference
  public EquilibriumGasState ComputeEquilibriumState(double enthalpy, double pressure); // L79
}
```

**`FrozenConditions`:**
- Each row is a `ThermalCondition` (`KSA/ThermalCondition.cs`) with float fields `Temperature, HeatCapacityPerKgK, ThermalConductivityPerMK, Gamma, DynamicViscosity`, and `float? EnthalpyPerKg`.
- Every shipped mixture has 16 rows, geometrically spaced from 30 to 3000 K.
- `FindInterval` clamps the weight to [0, 1], so lookups outside 30–3000 K return the end values (viscosity is the exception).

**`EquilibriumGasTable`** (`KSA/EquilibriumGasTable.cs`):
- Fields: `float[] LnEnthalpy`, `float[] LnPressure`, `EquilibriumGasProperties[] Properties` (row-major), and `int Cols`.
- `Lookup` (L15) does a bilinear interpolation in (ln h, ln p) using `FixedReactionTable.FindSegment` (`KSA/FixedReactionTable.cs` L15). That function is a binary search that **clamps at both table ends**.
- `p ≤ 0` maps to the first column.

```csharp
public readonly record struct EquilibriumGasState(double Temperature, double Density, double Gamma,
    double IsentropicGamma, double ChemicalEnthalpy, double EffectiveGamma);
// Temperature, MolarMass, Gamma, IsentropicGamma, ChemicalEnthalpyPerKg: bilinear (float precision)
// Density        = pressure / (8.314·T/M)       uses the *unclamped* input pressure
// EffectiveGamma = h/(h − R·T/M), with h clamped to the table range
```

**Recovering molar mass and enthalpy:**
- The state does not return molar mass, but it can be recovered exactly: **`M_eq = Density·8.31446·Temperature / pressure`**.
- **[V, from data]** The equilibrium enthalpy axis uses the same 0 K reference as the frozen `EnthalpyPerKg`. For Air, the first equilibrium row is h = 29770 J/kg, which equals the frozen h at 30 K. So `ComputeEnthalpy(T∞) + v²/2` is a valid stagnation-enthalpy input.

### 1.4 How the tables were generated [V]

The source is `ThermoToolkit/generate_atmospheres.py`, `atmospheres.toml`, `equilibrium.py`, `saha.py` and `atomic_data.json`.

- `Core/Atmospheres.xml` (174,713 lines) is marked AUTOGENERATED.
- **Frozen table:** 30–3000 K in 16 rows. The viscosity exponent is 0.7.
- **Equilibrium table:**
  - Enthalpy runs up to `0.5·(1e5 m/s)²` = 5e9 J/kg.
  - Pressure starts at 1 Pa, with adjacent columns no more than ×2.2 apart. It ends at the deepest pressure plus `min(2·q_max, ρ·v²)`, where `max_dynamic_pressure = 10e6`.
  - The underlying solvers are CEA for 200–20000 K and Saha once molecules fall below 0.1%. Interpolation tolerance is 1%.
- `atomic_data.json` comes from NIST ASD (retrieved 2026-11-17). It has ionization energies and levels for **H, C, N, O, Ar, He, S**. That data is used **only at build time**; the runtime has no ionization or emission data.

---

## 2. Catalog of atmospheres

### 2.1 Which systems contain atmospheres [V]

The system files are `Core/*.xml` with ids from `mod.toml`.

| System file | System | Atmospheric bodies |
|---|---|---|
| `SolSystem.xml` | Sol | all 12 |
| `SolSystemDense.xml` | SolDense | all 12 |
| `SolSystemInterstellar.xml` | — | all 12 |
| `EarthSystem.xml` | SolLite | Earth only |
| `EarthOnly.xml` | Test | Earth only |
| `EarthOnlyInterstellar.xml` | — | Earth only |
| `TestContent.xml` | — | none |

Every atmospheric body is of class `AtmosphericBody` (`KSA/AtmosphericBody.cs`).

### 2.2 Body table

Source columns are verified from the XML. Height, ρ0, a0 and H0 are derived from the game's formulas. H0 = Rs·T0/g.

| Body | XML location | Parent | R (km) | Mass (kg) | g (m/s²) | ω (rad/s) | v_eq (m/s) | p0 | Mixture | Height (km) | ρ0 (kg/m³) | a0 (m/s) | H0 (km) |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| Venus | Astronomicals.xml L218 | Sol | 6051.8 | 4.8685e24 | 8.872 | −2.992e-7 (retrograde) | −1.81 | 92.1 bar | VenusAtmosphere | 140.91 | 65.46 | 411.4 | 15.86 |
| Earth | Astronomicals.xml L1729 | Sol | 6371.0 | 5.97219e24 | 9.820 | 7.292e-5 | 464.6 | 1 atm | EarthAtmosphere | 173.22 | 1.2251 | 340.3 | 8.42 |
| Mars | Astronomicals.xml L4100 | Sol | 3389.5 | 6.4171e23 | 3.728 | 7.088e-5 | 240.3 | 636 Pa | MarsAtmosphere | 136.51 | 0.01554 | 234.3 | 10.98 |
| Jupiter | Astronomicals.xml L4800 | Sol | 69911 | 1.89819e27 | 25.92 | 1.7585e-4 | **12,294** | 1 bar | JupiterAtmosphere | 663.14 | 0.1677 | 943.2 | 23.01 |
| Io | Astronomicals.xml L5362 | Jupiter | 1821.6 | 8.9319e22 | 1.797 | 4.110e-5 (locked) | 74.9 | 1.5e-4 Pa | IoAtmosphere | 20.75 | 8.9e-9 | 149.3 | 9.39 |
| Ganymede | Astronomicals.xml L5433 | Jupiter | 2634.1 | 1.4819e23 | 1.426 | 1.016e-5 (locked) | 26.8 | 2e-7 Pa | GanymedeAtmosphere | **0.000** | 7.0e-12 | 200.0 | 20.05 |
| Saturn | Astronomicals.xml L5527 | Sol | 58232 | 5.68317e26 | 11.19 | 1.638e-4 | **9,538** | 1 bar | SaturnAtmosphere | 949.06 | 0.1958 | 880.3 | 45.65 |
| Uranus | Astronomicals.xml L5676 | Sol | 25362 | 8.6813e25 | 9.008 | −1.012e-4 (retrograde) | −2,568 | 1 bar | UranusAtmosphere | 1964.33 | 0.3688 | 666.9 | 30.10 |
| Neptune | Astronomicals.xml L5768 | Sol | 24622 | 1.02409e26 | 11.27 | 1.083e-4 | 2,667.5 | 1 bar | NeptuneAtmosphere | 903.14 | 0.4025 | 639.4 | 22.04 |
| Triton | Astronomicals.xml L5827 | Neptune | 1353.4 | 2.1389e22 | 0.779 | 1.237e-5 (locked) | 16.75 | 1.4 Pa | TritonAtmosphere | 296.16 | 1.241e-4 | 125.7 | 14.48 |
| Pluto | Astronomicals.xml L5892 | Sol | 1188.3 | 1.3025e22 | 0.616 | 1.139e-5 (LockedTo Charon) | 13.5 | 1.15 Pa | PlutoAtmosphere | 621.23 | 9.67e-5 | 129.0 | 19.32 |
| Titan | SolSystemAstronomicals.xml L826 | Saturn | 2575.5 | 1.34553e23 | 1.354 | 4.560e-6 (locked) | 11.7 | 1.467 bar | TitanAtmosphere | 982.20 | 5.145 | 199.5 | 21.06 |

**Notes on the table:**
- ω is negative for retrograde rotators.
- `Celestial.ComputeAngularVelocity(RotationTemplate, orbitalPeriod)` (`KSA/Celestial.cs` L619) gives a tidally locked body ω = 2π/orbital period. `LockRotationTo` is at L638.
- Triton's orbit is retrograde (inclination 156.865°), but its spin ω is positive in its own CCI frame.

### 2.3 Temperature profiles [V]

Format is `km:K`. All profiles are verbatim from the XML.

| Body | Points | Profile |
|---|---|---|
| Venus | 25 | 0:735.3 5:697 10:658 15:621 20:581 25:537 30:497 35:453 40:418 45:383 50:350 55:300 60:263 65:243 70:230 75:214 80:197 85:183 90:169 100:161 110:158 120:159 130:167 140:176 150:194 |
| Earth | 26 | 0:288.15 11.019:216.65 20.063:216.65 32.162:228.65 47.35:270.65 51.413:270.65 71.802:214.65 86:186.87 91:186.87 95:188.42 100:195.08 105:208.84 110:240 115:300 120:360 130:469.27 140:559.63 150:634.39 160:696.29 180:790.07 200:854.56 250:941.33 300:976.01 400:995.83 500:999.24 1000:1000 |
| Mars | 17 | 0:214 5:209.5 10:205 20:186 30:174 40:162 50:153 60:146 70:140 80:135 90:130 100:128 110:130 120:140 130:160 150:190 200:210 |
| Jupiter | 15 | 0:166 20:128 35:109 50:114 70:135 100:155 150:165 200:158 300:180 350:210 400:370 500:545 600:670 800:875 1000:900 |
| Io | 1 | 0:130 (isothermal) |
| Ganymede | 1 | 0:110 (isothermal) |
| Saturn | 15 | 0:135 50:96 90:83 106:82 150:94 200:123 250:138 300:141 350:147 400:145 600:150 870:150 1000:200 1500:350 2000:400 |
| Uranus | 13 | 0:76 25:62 50:53 70:54 100:60 200:85 320:120 400:148 480:170 800:500 2000:600 3000:680 5000:800 |
| Neptune | 10 | 0:72 20:61 45:52 100:90 175:125 275:150 500:150 900:250 1500:480 2300:750 |
| Triton | 8 | 0:38 10:50 25:48 50:49 100:55 200:65 400:95 600:100 |
| Pluto | 10 | 0:40 4:42 10:78 20:100 25:106 50:103 100:95 200:78 300:70 1000:70 |
| Titan | 15 | 0:93.65 5:88 10:83 20:77 30:72.5 44:70.4 60:75 100:135 150:160 200:175 250:186 300:180 400:165 500:152 1000:170 |

### 2.4 Sampled freestream conditions (derived) [V]

Format is `alt km: p Pa / T K / ρ kg/m³`.

| Body | 10 km | 30 km | 50 km | 80 km | 100 km |
|---|---|---|---|---|---|
| Venus | 4.74e6 / 658 / 37.6 | 9.55e5 / 497 / 10.0 | 1.05e5 / 350 / 1.57 | 436 / 197 / 1.16e-2 | 2.42 / 161 / 7.85e-5 |
| Earth | 2.65e4 / 223 / 0.413 | 1189 / 227 / 1.83e-2 | 79 / 271 / 1.02e-3 | 1.04 / 199 / 1.82e-5 | 3.1e-2 / 195 / 5.6e-7 |
| Mars | 251 / 205 / 6.4e-3 | 32 / 174 / 9.7e-4 | 3.1 / 153 / 1.05e-4 | 6.0e-2 / 135 / 2.3e-6 | 3.6e-3 / 128 / 1.5e-7 |
| Jupiter | 6.3e4 / 147 / 0.119 | 2.06e4 / 115 / 4.97e-2 | 5665 / 114 / 1.38e-2 | 1056 / 142 / 2.07e-3 | 400 / 155 / 7.2e-4 |
| Saturn | 7.98e4 / 127 / 0.166 | 4.86e4 / 112 / 0.115 | 2.75e4 / 96 / 7.6e-2 | 1.04e4 / 86 / 3.2e-2 | 5135 / 82 / 1.65e-2 |
| Uranus | 7.08e4 / 70 / 0.282 | 3.25e4 / 60 / 0.151 | 1.34e4 / 53 / 7.1e-2 | 3305 / 56 / 1.65e-2 | 1392 / 60 / 6.5e-3 |
| Neptune | 6.24e4 / 67 / 0.272 | 2.15e4 / 57 / 0.109 | 6509 / 56 / 3.4e-2 | 1462 / 76 / 5.6e-3 | 668 / 90 / 2.2e-3 |
| Titan | 8.87e4 / 83 / 3.51 | 2.86e4 / 73 / 1.29 | 8532 / 72 / 0.389 | 1859 / 105 / 5.8e-2 | 928 / 135 / 2.3e-2 |
| Triton | 0.77 / 50 / 5.2e-5 | 0.27 / 48 / 1.9e-5 | 9.8e-2 / 49 / 6.7e-6 | 2.4e-2 / 53 / 1.5e-6 | 1.0e-2 / 55 / 6.2e-7 |
| Pluto | 0.76 / 78 / 3.3e-5 | 0.50 / 105 / 1.6e-5 | 0.35 / 103 / 1.1e-5 | 0.20 / 98 / 6.8e-6 | 0.14 / 95 / 4.8e-6 |
| Io | 5.2e-5 / 130 / 3.1e-9 | above Height | | | |

### 2.5 Edge cases [V]

- **Ganymede:** `Height` = 0 because the surface pressure of 2e-7 Pa is already below 1e-4 Pa and density is below 1e-9. As a result:
  - `GetAtmosphereRadius()` = MeanRadius (`KSA/IParentBody.cs` L63).
  - `PhysicsEnvironment.Atmospheric*` is always 0.
  - `GetPhysicalAtmosphere()` is still **non-null**.
- **Io:** its 1.5e-4 Pa atmosphere has ρ ≈ 9e-9 kg/m³. Its dynamic pressure is negligible at any plausible speed (about 0.4 Pa at 10 km/s).
- **[I]** Treat both moons as "no plasma" in practice, but do not special-case them by name. Use thresholds on ρ and q instead.

---

## 3. Mixtures and gas species

### 3.1 Mixture compositions [V]

Source is `Core/Atmospheres.xml`. M is in g/mol and Rs in J/(kg·K). The γ range covers 30→3000 K. The equilibrium table is given as rows × columns.

| Mixture Id (line) | Name | Components (mole fraction) | M | Rs | γ frozen | Eq table | Eq p max (Pa) | Eq T max (K) | Eq M min |
|---|---|---|---|---|---|---|---|---|---|
| EarthAtmosphere (L8) | Air | N2 0.780793, O2 0.209447, Ar 0.009339, CO2 0.000420 | 28.9663 | 287.04 | 1.4015→1.2851 | 103×23 | 2.05e7 | 331,478 | 2.24 |
| VenusAtmosphere (L19513) | Venusian Atmosphere | CO2 0.964752, N2 0.034991, SO2 1.4996e-4, Ar 6.998e-5, H2O 1.999e-5, CO 1.700e-5 | 43.4517 | 191.35 | 1.4000→1.1568 | 93×24 | 4.23e7 | 302,077 | 2.19 |
| MarsAtmosphere (L37884) | Martian Atmosphere | CO2 0.952429, N2 0.025939, Ar 0.019429, O2 0.0016024, CO 6.009e-4 | 43.4868 | 191.20 | 1.4031→1.1586 | 100×23 | 2.0e7 | 300,573 | 2.21 |
| JupiterAtmosphere (L56826) | Jovian Atmosphere | H2 0.862, He 0.136, CH4 0.002 | 2.3141 | 3592.9 | 1.6651→1.3104 | 71×23 | 2.02e7 | 98,221 | 0.596 |
| SaturnAtmosphere (L70314) | Saturnian Atmosphere | H2 0.935468, He 0.060030, CH4 0.004502 | 2.1983 | 3782.2 | 1.6635→1.2947 | 68×23 | 2.01e7 | 92,378 | 0.552 |
| UranusAtmosphere (L83238) | Uranian Atmosphere | H2 0.8471, He 0.152, CH4 0.0009 | 2.3305 | 3567.7 | 1.6659→1.3144 | 72×23 | 2.02e7 | 99,223 | 0.604 |
| NeptuneAtmosphere (L96914) | Neptunian Atmosphere | H2 0.80885, He 0.19, CH4 0.00115 | 2.4095 | 3450.7 | 1.6657→1.3218 | 73×23 | 2.02e7 | 102,839 | 0.631 |
| TitanAtmosphere (L110778) | Titanian Atmosphere | N2 0.942481, CH4 0.056529, H2 9.905e-4 | 27.3109 | 304.44 | 1.3957→1.2539 | 106×23 | 2.03e7 | 337,443 | 2.16 |
| TritonAtmosphere (L130846) | Tritonian Atmosphere | N2 0.9976, CO 0.0017, CH4 0.0007 | 28.0050 | 296.89 | 1.3999→1.2891 | 104×21 | 3.55e6 | 340,822 | 2.22 |
| PlutoAtmosphere (L148874) | Plutonian Atmosphere | N2 0.995, CH4 0.0045, CO 0.0005 | 27.9595 | 297.38 | 1.3996→1.2864 | 104×20 | 2.13e6 | 336,936 | 2.22 |
| IoAtmosphere (L166070) | Ionian Atmosphere | SO2 1.0 | 64.0638 | 129.78 | 1.3333→1.1540 | 88×9 | **445** | 218,681 | 2.62 |
| GanymedeAtmosphere (L172896) | Ganymedean Exosphere | O2 1.0 | 31.9988 | 259.84 | 1.4000→1.2636 | 84×2 | **2.2** | 256,980 | 2.28 |

**[V] Table ranges:**
- Every table starts at p = 1 Pa, and its enthalpy axis ends at 5e9 J/kg.
- Io's and Ganymede's pressure axes stop at 445 Pa and 2.2 Pa. Stagnation pressures above those limits are clamped to the last column for T and M.

### 3.2 Gas species used by atmospheres [V]

Source is `Core/Volatiles.xml`, which is AUTOGENERATED from `ThermoToolkit/volatiles.toml`.

| Substance Id (Volatiles.xml line) | Gas molar mass (g/mol) | Default phase | UI `<Color>` | Atoms per molecule [I] | Used in |
|---|---|---|---|---|---|
| N2 (L358) | 28.0134 | Gas | #ADA8D8 | 2 N | Earth, Venus, Mars, Titan, Triton, Pluto |
| O2 (L485) | 31.9988 | Gas | #ECECEC | 2 O | Earth, Mars, Ganymede |
| Ar (L721) | 39.948 | Gas | #3CA05A | 1 Ar | Earth, Venus, Mars |
| CO2 (L1229) | 44.0095 | Gas | #7E878E | 1 C + 2 O | Earth, Venus, Mars |
| SO2 (L1338) | 64.0638 | Gas | #D9C24A | 1 S + 2 O | Venus, Io |
| H2O (L612) | 18.01528 | **Liquid** | #1F4E8F | 2 H + 1 O | Venus |
| CO (L1102) | 28.0101 | Gas | #6B8896 | 1 C + 1 O | Venus, Mars, Triton, Pluto |
| H2 (L102) | 2.01588 | Gas | #8FCFFF | 2 H | Jupiter, Saturn, Uranus, Neptune, Titan |
| He (L8) | 4.002602 | Gas | #FF9E7A | 1 He | Jupiter, Saturn, Uranus, Neptune |
| CH4 (L1447) | 16.04246 | Gas | #FF8A00 | 1 C + 4 H | Jupiter, Saturn, Uranus, Neptune, Titan, Triton, Pluto |

The elements present are H, He, C, N, O, Ar and S. These are exactly the elements that have ionization data in `ThermoToolkit/atomic_data.json`.

### 3.3 Runtime substance objects [V]

The relevant source files:
- `KSA/Substance.cs`: `Substance : SubstanceId`, with `Id`, `Hash`, `ShortName`, `FullName`, `Description`, `float4? UiColor`, `HydrogenMassFraction`, `DefaultPhaseName`, and the phases `Solid`, `Liquid`, `Gas`.
- `KSA/SubstancePhase.cs`: `Name` and `Substance`.
- `KSA/Gas.cs`: `float MolarMass` (kg/mol), `StorageTemperature`, `ThermalConditions`, `SpecificGasConstant`.
- `KSA/AtmosphericComponent.cs`: `Gas Gas` and `double MoleFraction`.

The gas-phase id is `Id + "(g)"` (for example `"N2(g)"`), and its hash is `KeyHash.Make(Id + "(g)")` (`KSA/SubstanceTemplate.cs`).

**Lookups:**
- `SubstanceLibrary.TryGetSubstance(KeyHash)` (L272)
- `TryGetGas(KeyHash)` (L309)
- `AllGases()` (L77)
- `GetSubstanceOrThrow(KeyHash, string)` (L323)

The runtime **has no chemical formula, element list, formation enthalpy, ionization energy or emission data**.

**How to identify a species robustly:**
- **[V]** Read `component.Gas.Substance.Id` (for example `"N2"`), or compare `component.Gas.Substance.Hash == KeyHash.Make("N2")`. Use `KeyHash.Make(ReadOnlySpan<char>)` (`KSA/KeyHash.cs` L15). This is exactly what `FindMoleFraction` does.
- Do **not** match on `Gas.Name`, on the `"(g)"` id, on `ShortName` (a display string), or on the mixture `Name` ("Air").
- **[I]** Keep a small table inside the mod that maps `Substance.Id` to element counts. Give unknown ids (for example from other mods' atmospheres) a generic fallback, and log them once.

### 3.4 What the equilibrium table predicts for plasma (derived, then interpreted)

**[V, derived]** I replicated `EquilibriumGasTable.Lookup` on the shipped XML using:
- h0 = h_frozen(200 K) + v²/2;
- a stagnation pressure fixed at **1e4 Pa** (Io and Ganymede are clamped to their last column).

Each cell shows `T_eq (K) / α`. α = M_atomic/M_eq − 1, clamped at ≥ 0. M_atomic = M0 / (atoms per molecule, mole-weighted).

| Mixture | 5 km/s | 7 km/s | 11 km/s | 15 km/s | 20 km/s | 30 km/s | 47 km/s |
|---|---|---|---|---|---|---|---|
| Earth (Air) | 5152 / 0 | 6169 / 0 | 10578 / 0.13 | 12955 / 0.55 | 21446 / 1.04 | 31168 / 1.92 | 53610 / 3.19 |
| Venus | 3326 / 0 | 6040 / 0 | 9571 / 0.11 | 12822 / 0.57 | 21022 / 1.06 | 31413 / 1.91 | 53268 / 3.20 |
| Mars | 3342 / 0 | 6075 / 0 | 9676 / 0.12 | 12893 / 0.58 | 21208 / 1.07 | 31669 / 1.92 | 53599 / 3.23 |
| Jupiter | 1223 / 0 | 2039 / 0 | 2821 / 0 | 3193 / 0 | 3773 / 0 | 10371 / 0.09 | 13469 / 0.56 |
| Saturn | 1146 / 0 | 1922 / 0 | 2763 / 0 | 3128 / 0 | 3584 / 0 | 9844 / 0.06 | 12974 / 0.48 |
| Uranus | 1236 / 0 | 2062 / 0 | 2832 / 0 | 3207 / 0 | 3833 / 0 | 10465 / 0.10 | 13581 / 0.57 |
| Neptune | 1280 / 0 | 2117 / 0 | 2864 / 0 | 3247 / 0 | 4091 / 0 | 10715 / 0.12 | 13858 / 0.62 |
| Titan | 4995 / 0 | 5978 / 0 | 9516 / 0.06 | 12227 / 0.41 | 16868 / 0.97 | 28609 / 1.75 | 51459 / 2.89 |
| Triton | 5522 / 0 | 6225 / 0 | 10020 / 0.08 | 12553 / 0.48 | 20044 / 1.01 | 29729 / 1.89 | 52307 / 3.14 |
| Pluto | 5498 / 0 | 6210 / 0 | 9989 / 0.08 | 12527 / 0.48 | 19861 / 1.01 | 29636 / 1.88 | 52246 / 3.12 |
| Io (p≤445) | 3039 / 0 | 6409 / 0.03 | 10274 / 0.52 | 15137 / 1.05 | 22258 / 1.54 | 34035 / 2.59 | 54669 / 4.21 |
| Ganymede (p≤2.2) | 2381 / 0 | 6018 / 0.01 | 7920 / 0.37 | 9275 / 0.90 | 17376 / 1.23 | 26485 / 2.09 | 40972 / 3.45 |

For Earth, M_eq at 1e4 Pa is 27.4 at 3 km/s, 22.6 at 5 km/s, 18.2 at 7 km/s, 14.7 at 9 km/s and 12.9 at 11 km/s. That traces O2 dissociating first and then N2. Lower pressure gives lower T_eq at the same h. For example, Earth at 11 km/s gives 9512 K at 1e3 Pa against 10566 K at 1e4 Pa.

**[I] Interpretation:**
- **What α means.** If a gas is fully dissociated and has n_e free electrons per nucleus, then M_eq ≈ M_atomic/(1+n_e). So α approximates free electrons per heavy particle, which is a good **ionization or brightness driver**. Values above 1 mean multiple ionization.
- **Where the energy goes.** `ChemicalEnthalpy/h0` levels off around **0.65–0.75** in every mixture above about 9 km/s. In other words, the table says about 70% of the stagnation energy goes into dissociation and ionization, which is why T_eq rises much more slowly than v².
- **Gas giants differ sharply.** H2 dissociation absorbs the energy, so T_eq stays at or below about 4 kK until roughly 25 km/s. After that it jumps, as hydrogen ionizes, to about 10 kK at 30 km/s and about 13–19 kK at 47–60 km/s.
- **Why that matters for gameplay.** Jupiter's equator moves at 12.3 km/s. A prograde equatorial entry at about 60 km/s inertial therefore meets the air at about 48 km/s, while a retrograde entry meets it at about 72 km/s.
- **Design consequence.** Driving brightness from v³ or q alone would make giant-planet entries look like Earth entries. Driving it from equilibrium T and α makes them dim and orange-red up to about 25 km/s, and then very bright. This is physically plausible; Galileo's probe saw hydrogen-Balmer-dominated emission.

---

## 4. Per-vehicle data: member chains

`v` is a `KSA.Vehicle` (`KSA/Vehicle.cs`, 7953 lines; `class Vehicle : Astronomical`). Every member below is public.

### 4.1 Chains [V]

| Quantity | Member chain | Type, units, frame | Source |
|---|---|---|---|
| Parent body (orbit) | `v.Parent` (= `v.Orbit.Parent`, `Orbit => Patch.Orbit`) | `IParentBody` | Vehicle.cs L436–438 |
| Parent body (physics) | `v.PhysicsEnvironment.ClosestParent` | `IParentBody` | PhysicsEnvironment.cs L43 |
| Atmosphere | `body.GetPhysicalAtmosphere()` | `PhysicalAtmosphere?` | IParentBody.cs L59, Astronomical.cs L413 |
| Mixture | `atm.Mixture` | `AtmosphericMixture` | PhysicalAtmosphere.cs L18 |
| Atmosphere top | `atm.Height` (m above MeanRadius); `body.GetAtmosphereRadius()` (m from centre) | double | PhysicalAtmosphere.cs L20; IParentBody.cs L63 |
| Freestream ρ, p, T, a | `v.PhysicsEnvironment.AtmosphericDensity` / `.AtmosphericPressure` / `.AtmosphericTemperature` / `.SpeedOfSound` | **float**, SI | Vehicle.cs L636 (`ref readonly PhysicsEnvironment PhysicsEnvironment`); filled in PhysicsEnvironment.cs L85–108 |
| Physics-radius and atmosphere flags | `v.PhysicsEnvironment.InPhysicsRadius`, `.AtmosphereRadius`, `.PhysicsRadius` | bool / `Radius` | PhysicsEnvironment.cs L43–50 |
| Conditions (pure, double) | `atm.ComputeConditionsAtAltitude(alt)` → `(Pressure, Temperature, Density)`; `atm.Mixture.ComputeSpeedOfSound(T)` | double SI | PhysicalAtmosphere.cs L91; AtmosphericMixture.cs L43 |
| Barometric altitude | `v.GetBarometricAltitude()` = \|PositionCci\| − Parent.MeanRadius | m | Vehicle.cs L4259 |
| Radar altitude | `v.GetRadarAltitude()` | m | Vehicle.cs L4264 |
| Position and velocity (inertial) | `v.GetPositionCci()`, `v.GetVelocityCci()`; `v.Orbit.StateVectors.PositionCci/VelocityCci` | double3, CCI | Vehicle.cs L2892, L2840; Orbit.cs L1162 |
| **Air-relative velocity** | `v.GetSurfaceVelocityCci()` = `Orbit.StateVectors.VelocityCci − Cross(Orbit.Parent.GetAngularVelocityCci(), PositionCci)` | double3 m/s, CCI | Vehicle.cs L3202 |
| Airspeed | `v.GetSurfaceSpeed()` | m/s | Vehicle.cs L3208 |
| Dynamic pressure | `v.ComputeDynamicPressure()` = `Parent.GetPhysicalAtmosphere()?.ComputeDynamicPressure(GetPositionEcl() − Parent.GetPositionEcl(), GetSurfaceSpeed()) ?? 0` | Pa | Vehicle.cs L3213 |
| Air velocity in Body frame (bubbled vehicles) | `v.GetPhysicsStates().ComputeAirVelocityBody()` | float3 m/s, Body. This is the vehicle's velocity **through** the air; the airflow is its negation | Vehicle.cs L1190; PhysicsStates.cs L219/L225 |
| Cci→Cce rotation | `body.GetCci2Cce()` (and the inverse `GetCce2Cci`) | doubleQuat | Celestial.cs L520/L526 |
| Ccf↔Cci | `body.GetCcf2Cci()` / `GetCci2Ccf()` (no-argument forms use current time) | doubleQuat | Celestial.cs L544/L550 |
| Orientation | `v.Body2Cce` (== `Body2Ego` == `Asmb2Ego` == `Asmb2Cce`) | doubleQuat | Vehicle.cs L569–595 |
| Angular rate | `v.BodyRates` | double3 rad/s, Body | Vehicle.cs L604 |
| Ego position (CoM) | `camera.GetPositionEgo(v)` | double3 m | Camera.cs L254 |
| Asmb→Ego matrix | `v.GetMatrixAsmb2Ego(camera)` / `GetMatrixAsmb2Ego(double3 bodyPosEgo)` | double4x4 | Vehicle.cs L1539/L1545 |
| Size | `v.BoundingSphereRadiusBody` (float m, == `MeanRadius`), `v.BoundingBoxHalfExtentsAsmb` (float3), `v.CenterOfMassAsmb`, `v.MassToGeometryAsmb` | | Vehicle.cs L620–658 |
| Loads | `v.StructuralLoad.PeakDynamicPressure` / `.MaxDynamicPressure` (200000) / `.DynamicPressureFraction`; `v.AccelerationBody` (m/s², /9.80665 for g) | | Vehicle.cs L640, L666; PhysicsBubble.cs L1225, L2681 |
| Situation | `v.Situation` (`Situation` enum: Maneuvering=0, Freefall=1, Rolling, Landed, Sailing, Floating, Dragging, Bottomed); `.IsOnRails()` (bit 1), `.HasAnyContact()` | | Vehicle.cs L642; SituationEx.cs L18, L64 |

**Supporting facts:**
- **[V]** `Body` and `Asmb` share orientation. Body's origin is the centre of mass: `PosAsmbToBody` subtracts `CenterOfMassAsmb`.
- **[V]** Ego is camera-centred, with axes aligned to CCE and Ecl. Therefore `x_Cce.Transform(v.Body2Cce.Inverse())` maps an Ego/CCE vector into Asmb/Body axes.
- **[V]** The game uses this same chain for exhaust plumes (`AddVolumetricExhaustInstances`, Vehicle.cs L6778):
  ```csharp
  float3 airVelocity = float3.Pack(GetSurfaceVelocityCci().Transform(Parent.GetCci2Cce()));   // Ego axes
  double altitude = (GetPositionEcl() - Parent.GetPositionEcl()).Length() - Parent.MeanRadius;
  airDensity = (float)physicalAtmosphere.ComputeDensityAtAltitude(altitude);
  ```
- **[V] No Mach field exists.** Compute it as `GetSurfaceSpeed() / SpeedOfSound`, and guard against SpeedOfSound == 0 above `Height`.
- **[V] How the game itself uses Mach and γ.** The aerodynamics code (`PhysicsStates.ComputeDerivatives`, L995) builds `LocalInclinationLaw(Mach = speed/SpeedOfSound, γ = mixture.ComputeGamma(T))`. That law clamps Mach to ≥ 1.3 and γ to [1.1, 1.6667].
  - Its Rayleigh-pitot stagnation coefficient is `private static ComputeStagnationPressureCoefficient(mach, gamma)` (`KSA.Aero/LocalInclinationLaw.cs` L298). It is reproducible:
    `Cp0 = 2/(γM²)·( [ (γ+1)²M² / (4γM² − 2(γ−1)) ]^(γ/(γ−1)) · (1 − γ + 2γM²)/(γ+1) − 1 )`.
  - `SkinFrictionLaw` (`KSA.Aero/SkinFrictionLaw.cs` L26) uses a recovery temperature `T·(1 + r·(γ−1)/2·M²)`. There is no heat-flux output anywhere in the game.

### 4.2 Thread safety and frame ordering [V]

The main-thread order is in `KSA/Program.cs`. `OnFrame` (L2610ff) calls `PrepareFrame` (L2511) and then proceeds as follows:

1. `Universe.ApplyOrbitSolvers()`, then **`Universe.ApplyVehicleSolvers()`** (L2537).
   - This is where worker results are copied into the `Vehicle` fields via `Vehicle.UpdateFromTaskResultsUnsynchronized` (Vehicle.cs L2711). The copied fields are `_environment`, `_props`, `_kinematicStates`, `Body2Cce`, `_structuralLoad` and `_kinematicMeasurements`.
   - Then `_lastSimStep = _nextSimStep` and `CurrentSystem.UpdatePerFrameData()` run (Universe.cs ~L2061ff). The latter recomputes the cached `_positionEcl` and `_velocityEcl` (Vehicle.cs L2915).
2. `ApplyInputEvents`, then `RefreshVehiclesInFrame()` (L2560).
3. `_lastPlayerTime` and `_lastPlayerDeltaTime` are set. Then pause and auto-warp are handled, followed by `GetJobSimStep`.
4. `Universe.ExecuteNextVehicleSolvers` (Universe.cs L2277) **starts the next step on worker threads**. Those workers write only to their own `VehicleUpdateState` objects.
5. Back in `OnFrame`:
   - `OnDrawUiFrame` (L2639). StarMap's `[StarMapBeforeGui]` runs just before it.
   - `OnFrameCelestials` (L2696).
   - `OnPreRender` (L2699/L2748), which runs the game's exhaust, trail and particle loops over `VehiclesInFrame`.
   - `Render`.
   - `PostRender` (L2707), which **clears `VehiclesInFrame`** at L2744.
6. StarMap's `[StarMapAfterOnFrame]` runs after `OnFrame`.

**Consequences:**
- **[V]** From `ApplyVehicleSolvers` to the next frame's `ApplyVehicleSolvers`, every `Vehicle` field listed in 4.1 is **stable and safe to read on the main thread**. Workers only read them, through their `ReadOnlyVehicle` snapshots.
- **[V]** `PhysicalAtmosphere`, `AtmosphericMixture` and `EquilibriumGasTable` are immutable, so they are safe from any thread.
- **[V]** In `[StarMapAfterOnFrame]`, `Program.VehiclesInFrame` is **empty**. Use `Universe.CurrentSystem.All.OfType<Vehicle>()` there, or sample in `[StarMapBeforeGui]`.
- **[I]** Do not read `Vehicle` members from your own worker threads. Snapshot the values into a struct on the main thread, then hand the struct off.
- **[I]** GPU submission has to happen inside the render path. That means a Harmony hook near `Program.OnPreRender` or a renderer hook, which is outside this note's scope. The sampled data is equally valid there.

### 4.3 Cache validity [V]

- `PhysicsEnvironment` values were computed by the worker at the last physics substep of the **displayed** sim step, via `RecomputePositionalEnvironmentValues` (PhysicsStates.cs L560). They are float precision, and their altitude is measured from `MeanRadius`, not from the terrain.
- `PhysicsEnvironment` is refreshed once per frame. Cache your sample per frame; do not carry it across frames.
- The `PhysicalAtmosphere` reference per body is stable for the session. The debug UI's `RebuildPhysicalAtmosphere()` is the only exception, so re-fetch it each frame (it is a single field read).
- `AtmosphericMixture` objects are built once per content load. Cache any derived per-mixture summary by `mixture.Id`, or with a `ConditionalWeakTable<AtmosphericMixture, …>`.

### 4.4 On rails, time warp and fallbacks [V]

- **A vehicle inside an atmosphere is never on rails.** `FreefallNeedsFullPhysics` (PhysicsBubble.cs L1352) and the coast-rail check (L1424) refuse rails whenever `|r| ≤ AtmosphereRadius + BoundingSphereRadiusBody`. The rail-step limiter (L1741) also cuts rail steps short at the next crossing of that radius. So for any vehicle where plasma matters, `PhysicsEnvironment` and `KinematicStates` come from full physics.
- **On-rails freefall elsewhere.** `UpdateFromAnalytic` (PhysicsStates.cs L881) ends in `SetClosestParent`, followed by a recompute of the environment, so `PhysicsEnvironment` stays consistent.
- **Outside `PhysicsRadius`** (= MeanRadius + Height + 1 m for an `AtmosphericBody`; AtmosphericBody.cs L20), `ResetPositionalEnvironmentValues` (PhysicsEnvironment.cs L178) zeroes **only pressure and density**. **Temperature and SpeedOfSound keep stale values.** Gate on `AtmosphericDensity > 0` or `alt < atm.Height`, never on temperature.
- **Inside `PhysicsRadius` but above `Height`,** all four values are set to 0 (L101–107).
- The game's own "in atmosphere" test is `PhysicsEnvironment.AtmosphericDensity > 0f` (Vehicle.cs L1652; GaugeCanvas.cs L261). The plume code uses `alt < Height && density > 1e-9`.
- **Brief disagreement between parents.** `Vehicle.Parent` (from the orbit or patch) and `PhysicsEnvironment.ClosestParent` can disagree briefly around SOI transitions (`CheckSoiTransitions`, PhysicsStates.cs L748). **[I]** Use `v.Parent` consistently for the atmosphere, altitude and air velocity, because the Orbit-based getters use it. Trust the `PhysicsEnvironment` floats only when `ReferenceEquals(env.ClosestParent, v.Parent)`; otherwise fall back to the pure model.
- **The always-valid fallback chain.** These work for any vehicle, at any situation and warp, because they only need `Orbit.StateVectors`, which is always published:
  - `v.GetSurfaceVelocityCci()`;
  - `v.GetBarometricAltitude()`;
  - `atm.ComputeConditionsAtAltitude(max(alt, 0))`.
  - Landed or contact vehicles have airspeed ≈ 0.
- **[V] Peak and filtered values reset every step.** `StructuralLoad.PeakDynamicPressure` and `PeakGLoad` are reset in `VehicleUpdateState.PrepareFromWorker` (VehicleUpdateState.cs L345). `PeakDynamicPressure` is `max(0.5·max(ρ_atm, ρ_ocean if immersed)·|v_surf|²)` over the step's substeps (PhysicsBubble.cs L2681). It includes ocean density, so **do not use it for plasma**.
- **[I] Time warp.** I did not check whether the game blocks high warp inside an atmosphere. Either way, the per-frame sample stays valid; only the effect's evolution rate has to follow sim time (see section 7).

---

## 5. Enumerating, culling and tracking vehicles

### 5.1 Enumeration [V]

- `Program.VehiclesInFrame` (`public static ReadOnlySpan<Vehicle>`, Program.cs L547) is a `FrameSpan<Vehicle>`.
  - `RefreshVehiclesInFrame()` (L657) fills it from `Universe.CurrentSystem.All` (all `Vehicle`s in the current system).
  - It is filled in `PrepareFrame` (L2560) and cleared in `PostRender` (L2744) and on renderer rebuild (L2820).
  - It is **not culled**. It includes `KittenEva` (an EVA kitten, `class KittenEva : Vehicle`, KittenEva.cs L13) and debris (`v.IsDebris`, Vehicle.cs L468).
- The alternative is `Universe.CurrentSystem.All.OfType<Vehicle>()`, a `LookupCollection<Astronomical>.TypeFilter<Vehicle>` ref-struct enumerator (LookupCollection.cs L234; CelestialSystem.cs L69).
- `Program.ControlledVehicle` (L587) is the player's vehicle. The game's own per-viewport `UpdateRenderData` loop (around Program.cs L4800) skips `KittenEva`.

### 5.2 Culling [V]

- `camera.IsSphereOutsideFrustum(double3 positionEgo, double radius)` (Camera.cs L555) tests against float frustum planes in Ego space. `IsPointOutsideFrustum` is at L526.
- `v.IsLargeEnoughToRender(Camera)` (Vehicle.cs L4923) returns `camera.GetObjectDiameterPixels(2·MeanRadius, |posEgo|) ≥ 1`. `GetObjectDiameterPixels(double objectDiameter, double distance)` is at Camera.cs L794.
- Cameras come from `Program.GetMainCamera()` (L718), `GetRenderCamera()` (L728) and `GetCamera()` (L733). There is one per viewport, via `ViewportRegistry.Views[i].GetCamera()`.
- **[I]** For plasma, inflate the culling radius to cover the wake: for example `R + k·R·f(Mach)`. Also apply a pixel-size LOD, so that distant entries show only as a point glow.

### 5.3 Identity and lifetime [V]

- **Identity:** `v.Id` is the vessel name (a string) and `v.Hash` is its `KeyHash`. `CelestialSystem.Rename` (CelestialSystem.cs L127) deregisters the vehicle, calls `SetName` and re-registers it, so **Id and Hash change on rename**. Key per-vehicle FX state by **object reference**.
- **End of life:** `Vehicle.Dispose(bool endMission)` (Vehicle.cs L4989) sets `IsDisposed = true` (L799) and deregisters the vehicle from `CurrentSystem`.
  - Docking disposes the absorbed vehicle (`otherVehicle.Dispose()`, Vehicle.cs L2077).
  - Staging or decoupling creates **new** `Vehicle` objects, and debris is marked through `MarkAsDebris()` (Vehicle.cs L1184, L2012; PartFailure.cs L226).
- **[I]** Use a `ConditionalWeakTable<Vehicle, PlasmaFxState>`, or a `Dictionary<Vehicle, …>` swept every frame for `IsDisposed` or vehicles not seen this frame. Reset everything when the `Universe.CurrentSystem` reference changes (load or new game).
- **[I]** Newly separated debris starts with zero history. Seed its FX state from the parent's state, or ramp it in over 0.1–0.3 s, to avoid pops.

---

## 6. Rotation of the air and wind

**[V] The air co-rotates with the body as a rigid body. There is no wind model.**
- `IParentBody.GetAngularVelocityCci()` is `(0, 0, GetAngularVelocity())`. The spin axis is CCI +Z. `Celestial.GetAngularVelocity()` is at Celestial.cs L193.
- `Vehicle.GetSurfaceVelocityCci()` (L3202) computes `v_air = v_CCI − ω × r_CCI`.
- `PhysicsStates.ComputeSurfaceVelocityBub` (L152/L158) subtracts `Cross(ω, r)` only when `BubbleOrigin.BubFrame == BubbleFrame.Cci`. In the `Ccf` bubble frame the velocity is already relative to the surface.
- The aerodynamics code (`ComputeDerivatives`, PhysicsStates.cs L995) uses the same co-rotating air velocity for drag, chutes, `ComputeAerodynamicLoads` and Mach.
- **Searches for wind found nothing atmospheric.** The only hits are `SpaceWeather` solar wind (`Sheath.cs` and `SheathPressure.cs`, which model coronal mass ejections) and `Vehicle.HandleWindSound` (L7242). The latter is audio driven by `ComputeDynamicPressure() > 1` and `GetSurfaceSpeed()`.

**Implications:**
- Retrograde rotators (Venus, Uranus) have negative ω.
- Air-relative and inertial speed differ by up to **12.3 km/s at Jupiter's equator**, 9.5 km/s at Saturn's, 2.6–2.7 km/s at Uranus and Neptune, and 0.46 km/s at Earth's.
- Always use the surface velocity, never `GetVelocityCci()` or `GetInertialSpeed()`.

---

## 7. Clocks

| Clock | API | Behaviour |
|---|---|---|
| Simulation time | `Universe.GetElapsedSeconds()` (Universe.cs L2534) = `GetElapsedTime().Seconds()`, which is `_lastSimStep.NextTime` (L2540) | Universe time of the displayed state. Stops when paused, runs faster under warp. The value is large, so take a modulo in double before casting to float. |
| Sim dt of displayed state | `Universe.GetLastSimStep().DeltaTime` (L2522; `SimStep` has `PreviousTime`, `NextTime`, `DeltaTime`) | `dtPlayer · achievedSpeedFraction · simSpeed`, clamped to `max(_maxStepSimSeconds, dtPlayer)` and step limits (`GetJobSimStep`, L2766). It is **0 when paused**, because a solver step still runs every frame with speed 0. |
| Sim speed | `Universe.GetSimulationSpeed()` (L2452); `Universe.IsPaused()` (L1938, speed == 0); `Universe.GetAchivedSpeedFraction()` (L2457) | The editor forces speed to 0. |
| Wall clock | `Program.GetPlayerTime()` (L5828), `Program.GetPlayerDeltaTime()` (L5833) | Real time; keeps running while paused. Shader camera time is `(float)_lastPlayerTime` (Program.cs L3280). |
| Frame counter | `Program.FrameNumber` (L316) | |

**Precedent [V]:** the exhaust code uses `simulationDeltaTime = frameDeltaTime · Universe.GetSimulationSpeed()` and `Universe.GetElapsedSeconds()` (Vehicle.cs L6780–6792).

**Recommendation [I]:**
- Advance physically meaningful state (heat-up and cool-down of the glow, trail age, ablation sparks) by `GetLastSimStep().DeltaTime`. It is the exact amount the displayed state advanced, and it freezes on pause.
- Clamp the per-frame step, for example to ≤ 0.25 s, or use exponential smoothing with `1 − exp(−dt/τ)`, so that 1000× warp does not explode the integrators.
- Drive purely cosmetic shimmer or noise from `GetPlayerTime()`, so the effect still looks alive while paused. Alternatively, freeze it on pause for a "photo mode" feel; that is a design choice.

---

## 8. Visual atmosphere data usable for tinting

### 8.1 Access chain [V]

```csharp
AtmosphereReference? ar = body.GetAtmosphereReference();   // IParentBody.cs L57, Astronomical.cs L408
VisualAtmosphereReference vis = ar.Visual;                  // AtmosphereReference.cs L8
double3 rayleigh = vis.RayleighScattering.Coefficients.Get();  // m^-1 (XML km^-1 / 1000; ScatteringCoefficientsReference.cs L34, L74)
double  rayleighH = (double)vis.RayleighScattering.ScaleHeight; // DistanceReference
double3 mie = vis.MieScattering.Coefficients.Get();
// vis.MieScattering.PhaseFunctionAsymmetry (Vector3Reference, default 0.8)
// vis.MieScattering.AbsorptionMultiplier (DoubleReference, default 1.1111)
// vis.Ozone.Coefficients, .Altitude, .Extent
// vis.StartHeight, vis.Height (computed)
float4 bodyColor = ((AtmosphericBody)body).GetColor();     // BodyTemplate.ColorRgb (CelestialTemplate.cs L14, default Gray)
float3 T = atmBody.GetAtmosphereTransmittance(float3 planetPosition, float cosZenith); // AtmosphericBody.cs L30
AuroraReference? aur = body.BodyTemplate.GetAurora();       // AstronomicalTemplate.cs L82 (Magnetosphere.Aurora ?? Aurora)
float4 sun = Universe.SunlightColor;                         // Universe.cs L130
```

**About `GetAtmosphereTransmittance`:**
- It returns `float3.One` when the atmosphere is hidden in settings.
- The game uses it for planet occlusion lighting (Program.cs L3446; StaticCelestialDistanceRendering.cs L393).
- **[I]** Use it to redden sunlight on the plasma sheath at low sun angles.

The GPU-side copy is `KSA.Atmosphere.Rendering.ShaderStructs/AtmosphereData.cs` (256 bytes), filled in `KSA/AtmosphereRenderer.cs` around L524 and L1268.

### 8.2 Values per body [V]

Coefficients are XML values in km⁻¹. Visual height is derived.

| Body | Rayleigh RGB (scale height) | Mie (scale height, g, absorption) | Ozone RGB (altitude, extent) | StartHeight | Visual height | `<Color>` |
|---|---|---|---|---|---|---|
| Venus | 0.014695, 0.011939, 0.002602 (25 km) | 0.020785 (22 km, g 0.30/0.20/0.10, 1.111) | 0.004765, 0.006118, 0.010824 (0, 100 km) | 0 | 297.5 km | 1, 0.87, 0.68 |
| Earth | 0.0058, 0.0135, 0.0331 (8 km) | 0.003464 (1.8 km, 0.75, 1.1111) | 4.77e-4, 1.154e-3, 5.0e-5 (20, 10 km) | 0 | 101.7 km | 0.11, 0.31, 0.415 |
| Mars | 0.0070576, 0.0058947, 0.0039298 (11 km) | 0.0023094 (6 km, 0.63/0.70/0.73, **7**) | — | −8.2 km | 114.6 km | 1, 0.27, 0 |
| Jupiter | 1.8e-4, 1.8e-4, 1.1e-4 (650 km) | 4e-4 (100 km, 0.1, default) | — | 0 | 4872 km | 1, 0.69, 0.36 |
| Io | 1.75e-7, 4.08e-7, 1e-6 (9 km) | 1e-9 (9 km, 0) | 1e-11 | 0 | 20.7 km | none |
| Ganymede | 1.75e-7, 4.08e-7, 1e-6 (100 km) | 1e-9 (100 km, 0) | 1e-11 | 0 | 230 km | none |
| Saturn | 4.235e-4, 5.553e-4, 7.059e-4 (60 km) | 8.66e-4 (30 km, 0.1, 1.111) | 0 | 0 | 531.7 km | 1, 0.82, 0.57 |
| Uranus | 0.0070864, 0.0123798, 0.0175879 (32 km) | 0.001732 (32 km, 0.1, 6.111) | 1.83e-4, 9.1e-5, 4.56e-4 (0, 200 km) | 0 | 386.5 km | 0.69, 1, 0.87 |
| Neptune | 0.0036078, 0.0054118, 0.0219176 (32 km) | 0.001732 (32 km, 0.1, 6.111) | 0.00146, 8.75e-4, 0.00105 (0, 300 km) | 0 | 393.5 km | 0.38, 0.54, 0.96 |
| Triton | 5.2e-7, 1.24e-6, 3.1e-6 (14.5 km) | 1.5e-4, 2.7e-4, 4.2e-4 (11 km, 0.57/0.65/0.71, 1.0101) | 1e-11 | 0 | 91.8 km | none |
| Pluto | 4.7e-7, 1.1e-6, 2.7e-6 (45 km) | 2e-4, 4.3e-4, 9.9e-4 (50 km, 0.65, 1.18) | 1e-11 | 0 | 460 km | 0.95, 0.78, 0.64 |
| Titan | 0.10978, 0.10787, 0.18901 (40 km) | 6.74e-5, 2.70e-4, 1.474e-3 (45 km, 0, **100**) | ~1e-11 (300, 20 km) | 0 | 578.1 km | none |

**Aurora colours `<Green>` / `<Red>` [V]:**
- Earth uses the defaults: (0.3, 1, 0.15) and (1, 0.15, 0.25).
- Jupiter: (1, 0.8, 0.85) for both.
- Io (body-level `<Aurora>`): (1, 0.35, 0.08) and (1, 0, 0.07).
- Ganymede: (1, 0.06, 0.07) and (1, 0, 0.07).
- Saturn: (1, 0.12, 0.5) and (0.6, 0.35, 1).
- Uranus and Neptune: (1, 0.75, 0.85) for both.

**[V] Caveat:** visual heights do **not** match physical `Height`. Earth is 101.7 km visual against 173.2 km physical; Jupiter is 4872 km against 663 km. Physical heights come from the profile plus the thresholds. Visual heights come from where scattering decays to 1e-10.

**[I] Tinting advice:**
- `Substance.UiColor` (per-gas UI colours, section 3.2) and body `<Color>` are art-directed, not spectral. They are useful as a per-planet "signature" hint, but they are not plasma emission colours.
- A mod-side emission palette keyed by dominant species gives better physics. For example:
  - N2/O2 air: violet-blue N2⁺ first-negative bands, with red-orange O and N lines at high T.
  - CO2 (Venus, Mars): violet CN, and green-orange C2 Swan bands.
  - N2/CH4 (Titan): strong violet CN.
  - H2/He giants: pink-red Hα, then near-white once ionized.
  - SO2 (Io): yellow-white.
- Then modulate that palette by equilibrium T (black-body, for the hot gas and heat-shield glow) and α (line emission).
- Use the Rayleigh RGB vector, normalized, as a cheap ambient "sky colour" for scattered light around the sheath at low altitude.

---

## 9. Surprises and gotchas

1. **[V]** A full equilibrium plasma table exists for every atmosphere (revision 5914) but is **unused** by the game. `ComputeEquilibriumState` is public.
2. **[V]** `ResetPositionalEnvironmentValues` leaves `AtmosphericTemperature` and `SpeedOfSound` **stale** outside `PhysicsRadius`.
3. **[V]** Ganymede has a mixture and a non-null `PhysicalAtmosphere`, but its `Height` is 0. Io's atmosphere is effectively vacuum.
4. **[V]** Venus and Uranus have negative ω. Jupiter's and Saturn's equatorial surface speeds (12.3 and 9.5 km/s) are a large fraction of entry speed.
5. **[V]** `Program.VehiclesInFrame` is empty after `PostRender`, so it is empty in StarMap's `AfterOnFrame` hook.
6. **[V]** `Vehicle.Parent` (orbit) and `PhysicsEnvironment.ClosestParent` can differ transiently.
7. **[V]** `StructuralLoad.PeakDynamicPressure` includes ocean density when immersed, and it resets every step.
8. **[V]** The game stores no formula or element data for substances at runtime. Element bookkeeping has to live in the mod.
9. **[V]** `PhysicsEnvironment` atmospheric fields are `float`. Pressures as low as 1e-4 Pa are fine in float, but use the `double` API when you need the equilibrium lookup's exact inputs.
10. **[V]** The old skill references are stale. The thermal table is now `FrozenConditions` with six columns (including viscosity and enthalpy). `ComputeDerivatives` gained a `PartTree?` parameter, and there is an aero-mesh path (`ComputeAerodynamicLoads`).
11. **[V]** Only the Sol-type systems have atmospheres beyond Earth. The SolLite and Test systems contain Earth only.
12. **[V]** Above `Height`, `ComputeConditionsAtAltitude` still returns small, non-zero, isothermally extrapolated values. Gate on `Height` yourself.

---

## Recommended data path for falling-star

### A. Per-mixture cached summary (built once per mixture; key it by `mixture.Id` or by object)

```csharp
// [I] illustrative
sealed class MixtureSummary
{
    public string Id = "", Name = "";
    public double MolarMass;        // kg/mol  (mixture.MolarMass)
    public double Rs;               // J/(kg·K) (mixture.SpecificGasConstant)
    public double AtomsPerMolecule; // Σ x_i·atoms_i      (mod-side element table)
    public double MolarMassAtomic;  // MolarMass / AtomsPerMolecule
    public double MaxTablePressure; // exp(EquilibriumConditions.LnPressure[^1])
    // element atom fractions (sum = 1) — drive the emission palette
    public float H, He, C, N, O, Ar, S;
    public (string Species, double X)[] Components = [];
    public Dominant Signature;      // Air, CO2, N2CH4, H2He, SO2, O2, Unknown
}

static readonly Dictionary<string, (int H,int He,int C,int N,int O,int Ar,int S)> Elements = new() {
    ["N2"]=(0,0,0,2,0,0,0), ["O2"]=(0,0,0,0,2,0,0), ["Ar"]=(0,0,0,0,0,1,0), ["CO2"]=(0,0,1,0,2,0,0),
    ["SO2"]=(0,0,0,0,2,0,1), ["H2O"]=(2,0,0,0,1,0,0), ["CO"]=(0,0,1,0,1,0,0), ["H2"]=(2,0,0,0,0,0,0),
    ["He"]=(0,1,0,0,0,0,0), ["CH4"]=(4,0,1,0,0,0,0) };

static MixtureSummary Build(AtmosphericMixture m)
{
    var s = new MixtureSummary { Id = m.Id, Name = m.Name, MolarMass = m.MolarMass, Rs = m.SpecificGasConstant };
    double atoms = 0; var e = new double[7];
    foreach (ref readonly var c in m.Components.AsSpan())
    {
        string id = c.Gas.Substance.Id;                         // robust: Substance.Id, not Gas id "N2(g)"
        if (!Elements.TryGetValue(id, out var el)) { el = (0,0,0,0,0,0,0); /* log once; treat as 2-atom */ atoms += 2*c.MoleFraction; continue; }
        int n = el.H+el.He+el.C+el.N+el.O+el.Ar+el.S;
        atoms += n*c.MoleFraction;
        e[0]+=el.H*c.MoleFraction; e[1]+=el.He*c.MoleFraction; e[2]+=el.C*c.MoleFraction; e[3]+=el.N*c.MoleFraction;
        e[4]+=el.O*c.MoleFraction; e[5]+=el.Ar*c.MoleFraction; e[6]+=el.S*c.MoleFraction;
    }
    s.AtomsPerMolecule = atoms; s.MolarMassAtomic = m.MolarMass / atoms;
    // normalize e[] → s.H … s.S; pick Signature from the largest fractions
    s.MaxTablePressure = Math.Exp(m.EquilibriumConditions.LnPressure[^1]);
    return s;
}
```

### B. Per-frame sample struct

```csharp
// [I] illustrative — all SI, float for GPU friendliness
public struct PlasmaSample
{
    public bool   Active;            // in atmosphere and above thresholds
    public float  Altitude;          // m above MeanRadius
    public float  Density, Pressure, Temperature, SpeedOfSound; // freestream
    public float  Airspeed, Mach, DynamicPressure;             // |v_air|, v/a, ½ρv²
    public float3 FlowDirAsmb;       // unit vector of air motion *relative to the vehicle*, Asmb axes (= −v_air)
    public float3 FlowDirEgo;        // same in Ego/CCE axes (for world-space trails)
    public float  StagnationEnthalpy;    // J/kg, h(T∞)+v²/2
    public float  StagnationPressure;    // Pa
    public float  EquilibriumTemperature;// K (shock layer)
    public float  ParticleMultiplier;    // M0/M_eq  (1 = cold, >AtomsPerMolecule ⇒ ionizing)
    public float  IonizationProxy;       // max(M_atomic/M_eq − 1, 0)
    public float  ChemicalFraction;      // ChemicalEnthalpy / h0
    public float  HeatingProxy;          // sqrt(ρ)·v³ (Sutton–Graves shape, arbitrary units)
    public MixtureSummary Mixture;
}
```

### C. Sampling recipe (main thread, once per frame, after `ApplyVehicleSolvers`; for example in `[StarMapBeforeGui]` or a pre-render hook)

```csharp
// [I] illustrative; every API used here is [V] (sections 1, 4–7)
static bool Sample(Vehicle v, out PlasmaSample s)
{
    s = default;
    if (v.IsDisposed || v.Situation.HasAnyContact()) return false;

    ref readonly PhysicsEnvironment env = ref v.PhysicsEnvironment;
    IParentBody body = v.Parent;                              // same body GetSurfaceVelocityCci/GetBarometricAltitude use
    bool envValid = ReferenceEquals(env.ClosestParent, body); // false briefly around SOI transitions
    PhysicalAtmosphere? atm = body.GetPhysicalAtmosphere();
    if (atm is null || atm.Height <= 0) return false;         // Ganymede has Height == 0

    double alt = v.GetBarometricAltitude();                   // |r_cci| − MeanRadius
    if (alt >= atm.Height) return false;                      // never trust T/a outside (stale-value quirk)

    // Freestream: use the published physics values when valid, else the pure model (double)
    double rho, p, T, a;
    if (envValid && env.AtmosphericDensity > 0f) { rho = env.AtmosphericDensity; p = env.AtmosphericPressure; T = env.AtmosphericTemperature; a = env.SpeedOfSound; }
    else { var c = atm.ComputeConditionsAtAltitude(Math.Max(alt, 0)); rho = c.Density; p = c.Pressure; T = c.Temperature; a = atm.Mixture.ComputeSpeedOfSound(T); }

    // Air-relative velocity (co-rotating air, no wind)
    double3 vAirCci = v.GetSurfaceVelocityCci();
    double  V = vAirCci.Length();
    if (V < 1.0) return false;
    double3 vAirEgo  = vAirCci.Transform(body.GetCci2Cce());        // Ego axes == CCE axes
    double3 vAirAsmb = vAirEgo.Transform(v.Body2Cce.Inverse());     // Asmb/Body axes

    AtmosphericMixture mix = atm.Mixture;
    double q  = 0.5 * rho * V * V;
    double M  = V / Math.Max(a, 1e-3);
    double g  = mix.ComputeGamma(T);

    // Stagnation state (shock layer, equilibrium)
    double h0 = mix.ComputeEnthalpy(T) + 0.5 * V * V;               // 0 K reference matches table
    double p0 = p + q * StagnationCp(Math.Max(M, 1.0), g);          // replicate LocalInclinationLaw.cs L298 (private), ≈ p + ρV² hypersonic
    EquilibriumGasState eq = mix.ComputeEquilibriumState(h0, p0);
    double Meq = eq.Density * 8.31446261815324 * eq.Temperature / p0; // kg/mol

    var sum = MixtureCache.Get(mix);
    s = new PlasmaSample {
        Active = true, Altitude = (float)alt, Density = (float)rho, Pressure = (float)p, Temperature = (float)T,
        SpeedOfSound = (float)a, Airspeed = (float)V, Mach = (float)M, DynamicPressure = (float)q,
        FlowDirAsmb = float3.Pack(-vAirAsmb / V), FlowDirEgo = float3.Pack(-vAirEgo / V),
        StagnationEnthalpy = (float)h0, StagnationPressure = (float)p0, EquilibriumTemperature = (float)eq.Temperature,
        ParticleMultiplier = (float)(mix.MolarMass / Meq),
        IonizationProxy = (float)Math.Max(sum.MolarMassAtomic / Meq - 1.0, 0.0),
        ChemicalFraction = (float)(eq.ChemicalEnthalpy / h0),
        HeatingProxy = (float)(Math.Sqrt(rho) * V * V * V),
        Mixture = sum,
    };
    return M > 3 || s.EquilibriumTemperature > 1500;   // tune thresholds
}

// Rayleigh-pitot stagnation Cp, copied from KSA.Aero/LocalInclinationLaw.cs L298 (private there)
static double StagnationCp(double mach, double gamma)
{
    gamma = Math.Clamp(gamma, 1.1, 1.6666666);
    double m2 = mach * mach;
    double r = Math.Pow((gamma + 1) * (gamma + 1) * m2 / (4 * gamma * m2 - 2 * (gamma - 1)), gamma / (gamma - 1))
               * (1 - gamma + 2 * gamma * m2) / (gamma + 1);
    return 2.0 / (gamma * m2) * (r - 1.0);
}
// MixtureCache.Get(mix): Dictionary<string, MixtureSummary> keyed by mix.Id, filled lazily with Build(mix).
```

**Enumeration and culling (per viewport):**
- Loop over `Program.VehiclesInFrame` (or `CurrentSystem.All.OfType<Vehicle>()` after `PostRender`).
- Compute `posEgo = camera.GetPositionEgo(v)`, and skip the vehicle if `camera.IsSphereOutsideFrustum(posEgo, R_fx)` or if its pixel size is below 1.
- Place the effect with `v.GetMatrixAsmb2Ego(posEgo)` and `FlowDirAsmb`.
- Keep per-vehicle FX state in a `ConditionalWeakTable<Vehicle, …>`.

**Time:** integrate glow heat-up and cool-down and trail ageing with `Universe.GetLastSimStep().DeltaTime`, clamped. Drive shimmer with `Program.GetPlayerTime()`.

### D. Thread-safety notes

- Call `Sample` only on the main thread, between `ApplyVehicleSolvers` (early in `PrepareFrame`) and the end of the frame. In that window, every `Vehicle` field used above is stable, because worker jobs run concurrently but write only to their own `VehicleUpdateState` objects.
- `PhysicalAtmosphere`, `AtmosphericMixture` (including `ComputeEquilibriumState`) and `EquilibriumGasTable` are immutable and allocation-free, so they can be called from any thread. If the mod moves the stagnation-state math to its own job, pass a `PlasmaSample` snapshot plus the `AtmosphericMixture` reference. Never pass the `Vehicle`.
- Cost per vehicle per frame is about two binary searches (the profile and frozen tables), one 2-D binary search with a bilinear lookup, and a few `Pow`/`Sqrt` calls. That is negligible for dozens of vehicles.
- Re-fetch `body.GetPhysicalAtmosphere()` every frame rather than caching it, because the debug rebuild can replace it. Cache only the `MixtureSummary`, by mixture `Id`. Clear all caches when `Universe.CurrentSystem` changes.
