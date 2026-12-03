# Entry plasma physics for falling-star: a real-time model

This document covers when entry plasma appears, how bright it is, what shape it takes and what colour it is, for any atmosphere, computed from gas composition and state. It is written for the falling-star KSA mod. The budget is a few dozen flops per vehicle per frame, with all heavy work done once per atmosphere at load time.

Units are SI unless stated: ρ in kg/m³, V in m/s, R_n in m, q in W/m² (W/cm² = 1e4 W/m²), T in K, p in Pa (atm = 101325 Pa), M̄ in kg/mol.

**ESTIMATE** marks anything I could not verify against a source, including my own calibration constants. "Computed" means I calculated it myself in this study, using Cantera 3.2 with NASA-9 thermodynamic data from NASA CEA `thermo.inp` (https://github.com/nasa/cea), or the CIE 1931 2° 1-nm colour-matching functions from CVRL (http://cvrl.ucl.ac.uk/). The scratch scripts behind this document are described in §9.

---

## 0. The answer in one page

Plasma visibility is **not** a heating threshold. At 3 km/s and 40 km a 0.5 m nose sees about 43 W/cm², yet there is no plasma glow. The gas behind the shock reaches only about 3,200 K, and the Boltzmann factor for the first visible emitter, the N₂ first-positive bands at θ = 85,800 K, is exp(−85,800/3,200) ≈ 2e-12. Visibility is governed by:

1. **The equilibrium shock-layer temperature T_s.** This sets the Boltzmann excitation exp(−θ/T_s) of each emitter and which molecules have survived dissociation.
2. **The emitting column.** This is the number of particles per m² through the shock layer. Because Δ ≈ 0.78·ε·R_n and n₂ = n∞/ε, the column is n₂·Δ ≈ 0.78·ρ∞·R_n/M̄ (mol/m²) and **ε cancels**.
3. **Composition.** This sets which emitters exist and their colour.

Recommended pipeline:

- **Load time, per atmosphere (about 10 ms).** For a grid of V × log₁₀ρ, solve the "staircase" energy balance for T_s (§3.1). Evaluate the species emission sum S and its RGB tint (§5). Store {T_s, ε, log₁₀S, r, g, b} in a small 2D table. Also compute the Sutton–Graves constant k_SG from the mass fractions (§1.1).
- **Per frame, per vehicle (about 40 flops plus one bilinear fetch):**

```
q_c   = k_SG * sqrt(ρ/R_n) * V^3 * max(0, 1 - c_p,w*T_w/(V²/2 + c_p*T∞))   [W/m²]  (hot-wall form)
{T_s, ε, log10S, rgb} = bilerp(table, V, log10 ρ)
L     = log10(ρ*R_n/M̄) + log10S
B     = saturate((L + 12.5) / 7.5)          // plasma brightness 0..1 (calibration ESTIMATE)
Δ     = 0.78 * ε * R_n                       // shock standoff [m]
Kn    = λ/R_n,  λ = M̄ / (√2·π·d²·N_A·ρ)      // crispness of the shock
T_w  += (T_w,eq - T_w) * dt/τ_w,  T_w,eq = (q_c/(ε_w σ))^¼, clamped   // hull incandescence
```

Sanity results are in §7.5. They reproduce:

| Case | Result |
|---|---|
| Starship onset | about 100 km |
| Shuttle 70 km | pink, B ≈ 0.4 |
| Apollo | lavender-white, B ≈ 0.8 |
| Mars 5.5 km/s | blue, B ≈ 0.4 |
| Huygens | violet (CN), B ≈ 0.85 |
| Galileo | blue-white, saturated |
| 2 km/s anywhere | no plasma |
| 3 km/s at 40 km | no plasma, but an orange-hot nose |

---

## 1. Convective heating

### 1.1 Sutton–Graves (NASA TR R-376, 1971)

Source: Sutton & Graves, *A General Stagnation-Point Convective-Heating Equation for Arbitrary Gas Mixtures*, NASA TR R-376. https://ntrs.nasa.gov/citations/19720003329. I verified it from the scanned PDF by OCR and visual checks of pp. 14–15 and Table II.

**Defining equation (eq. 33):**

```
q_w = K · sqrt(p_s / R_n) · (h_s − h_w)
```

Units for this equation are q_w in MW/m², p_s (stagnation pressure) in atm, R_n in m, h in MJ/kg, and K in kg/(s·m^1.5·atm^0.5).

**SI working form.** Substitute p_s ≈ ρV² and h_s ≈ V²/2, and assume a cold wall:

```
q_c [W/m²] = k · sqrt(ρ/R_n) · V³ ,   k = K / (2·sqrt(101325)) = K × 1.5708e-3   [kg^0.5/m]
```

**Table II base-gas K values** (verified), with my SI conversion:

| Gas | K (kg s⁻¹ m⁻¹·⁵ atm⁻⁰·⁵) | k SI (kg^0.5/m) |
|---|---|---|
| N₂ | 0.1112 | 1.747e-4 |
| O₂ | 0.1201 | 1.887e-4 |
| H₂ | 0.0395 | 6.20e-5 |
| He | 0.0797 | 1.252e-4 |
| Ne | 0.1474 | 2.315e-4 |
| Ar | 0.1495 | 2.348e-4 |
| CO₂ | 0.1210 | 1.901e-4 |
| NH₃ | 0.0990 | 1.555e-4 |
| CH₄ | 0.0807 | 1.268e-4 |
| Air (0.232 O₂ / 0.768 N₂ by mass) | 0.1113 | 1.748e-4 |
| 0.6714 CO₂ / 0.3286 Ar (mass) | 0.1262 | 1.982e-4 |
| Jupiter-like (0.352 H₂ / 0.423 He / 0.176 Ne / 0.024 CH₄ / 0.025 NH₃, mass) | 0.0662 | 1.040e-4 |

Commonly quoted SI values are k = 1.7415e-4 for Earth and k = 1.9027e-4 for Mars.

**Mixture rule (eq. 44, verified).** c_i are **mass** fractions:

```
1/K_mix² = Σ c_i / K_i²
```

Mixtures computed with this rule (mole fractions converted to mass):

| Atmosphere | K | k SI | Note |
|---|---|---|---|
| Mars (95.3% CO₂, 2.7% N₂, 1.6% Ar mole) | 0.1211 | 1.902e-4 | Matches the literature value 1.9027e-4 |
| Venus (96.5% CO₂, 3.5% N₂) | 0.1207 | 1.897e-4 | |
| Titan (96.99% N₂, 2.3% CH₄, 0.71% Ar) | 0.1108 | 1.740e-4 | |
| Jupiter (86.4% H₂, 13.6% He) | 0.0436 | 6.85e-5 | |
| Uranus (82.5% H₂, 15.2% He, 2.3% CH₄) | 0.0466 | 7.31e-5 | |
| Earth air (78.08 / 20.95 / 0.93 Ar, mole) | 0.1134 | 1.782e-4 | 1.9% above the tabulated 0.1113; the rule is approximate at about ±2% |

**Fallback for gases not in Table II (eq. 37 and eq. 42, verified on p. 14–15).** The paper's analytic expression, for wall Prandtl number 0.69, is:

```
K = 0.1106 · ( Σ c_i / (M_i · γ_i) )^(-1/2)
γ_i = 1 / ( σ_i² · (ε_i/k_B)^0.15 )
```

Here M_i is in g/mol, σ_i is the Lennard-Jones collision diameter in Å, and ε_i/k_B is the Lennard-Jones well depth in K.

This reproduces Table II to within about ±8%:

| Gas | eq. 42 | Table II |
|---|---|---|
| N₂ | 0.1119 | 0.1112 |
| O₂ | 0.1271 | 0.1201 |
| He | 0.0729 | 0.0797 |
| Ne | 0.1356 | 0.1474 |
| Ar | 0.1404 | 0.1495 |
| CH₄ | 0.0810 | 0.0807 |

For gases outside Table II, eq. 42 gives:

| Gas | σ (Å), ε/k (K) | K |
|---|---|---|
| H₂O | 2.641, 809.1 | 0.1076 |
| CO | 3.690, 91.7 | 0.1130 |
| SO₂ | 4.112, 335.4 | 0.1392 |
| Kr | 3.655, 178.9 | 0.1877 |
| Xe | 4.047, 231.0 | 0.2082 |

The Lennard-Jones parameters for these five gases are Svehla (NASA TR R-132) values recalled from memory, **ESTIMATE** (±5%).

**Simplest universal fallback.** If no Lennard-Jones data exist, use K ≈ 0.11·sqrt(M_i/28) with M_i in g/mol, clamped to 0.04–0.21. This is **ESTIMATE**. It captures the dominant √M trend in the table.

**Stated validity:** h_s 2.3–116.2 MJ/kg (V ≈ 2.1–15 km/s); p_s 1e-3 to 100 atm; T_w 300 or 1111 K.

**Hot-wall correction.** Keep the (h_s − h_w) factor. It matters below about 3 km/s. Use h_w ≈ c_p·T_w with c_p = (Σ x_i c_p,i)/M̄:

- Air: c_p ≈ 1,144 J/(kg·K), using c_p/R = 4.0 for diatomics and 2.5 for atoms.
- H₂–He: c_p ≈ 13,800 J/(kg·K).

```
q = q_c · max(0, 1 − c_p·T_w / (V²/2 + c_p·T∞))
```

### 1.2 Alternative closed forms

These are for cross-checks only, and are Earth-only.

- **Detra–Kemp–Riddell:** q = 1.1035e8/sqrt(R_n) · (ρ/1.225)^0.5 · (V/7950)^3.15 W/m². Source: Hayabusa2 analysis, arXiv:2611.16291 (https://arxiv.org/abs/2611.16291).
- **Chapman:** q = k·sqrt(ρ/R_n)·V³ with k = 1.63e-4; some authors use 1.83e-4 (arXiv:2107.13513, https://arxiv.org/abs/2107.13513).

Sutton–Graves is the only one of these with a composition rule, so use it.

### 1.3 Heating distribution over the body

**Hemisphere (Lees laminar distribution).** I evaluated Lees' formula numerically for M∞ ≫ 1:

| θ from stagnation | 10° | 30° | 50° | 60° | 70° |
|---|---|---|---|---|---|
| q/q₀ | 0.982 | 0.813 | 0.516 | 0.345 | 0.182 |

This is well fitted by q/q₀ ≈ cos^1.5 θ, with the fitted exponent ranging 1.2–1.6.

The formula I used is from Anderson, *Hypersonic and High-Temperature Gas Dynamics*, recalled from memory. The exact form is **ESTIMATE**:

```
q/q₀ = 2θ sinθ [(1 − 1/γM²)cos²θ + 1/γM²] / sqrt(D)
D = (1 − 1/γM²)(θ² − θ sin4θ/2 + (1 − cos4θ)/8) + (4/γM²)(θ² − θ sin2θ + (1 − cos2θ)/2)
```

Stoney's NACA review reports that Lees' method agrees with hemisphere data (https://ntrs.nasa.gov/citations/19980228467).

**Real-time recipe (ESTIMATE):**

```
q(θ) = q₀ · max(cosθ, 0)^1.5 + q_lee,   q_lee ≈ 0.02 q₀
```

Here θ is the angle between the local surface normal and −V̂.

For flat or slab faces at angle of attack, such as a Starship belly or a Shuttle underside, use an effective radius R_eff ≈ the radius of curvature of the windward face. Shuttle used about 1 m at the nose. For Starship, use about half the body diameter (4.5 m) for the belly, **ESTIMATE**.

---

## 2. Radiative heating

Radiative heating is reported here because the mod may want a hull-heat number. It is **not** the visual brightness driver. Shock-layer radiative energy is mostly VUV (atomic N/O lines, CO 4+) or IR (CO₂ at 4.3 µm), not visible light. Visual brightness uses the emission model in §5 and §7.

### 2.1 Earth: Tauber–Sutton (1991)

Source: Tauber & Sutton, J. Spacecraft Rockets 28(1), 1991, https://ntrs.nasa.gov/citations/19910048758. The coefficients below are verified as tabulated in the Hayabusa2 paper, arXiv:2611.16291, Appendix I.

```
q_r [W/cm²] = C · R_n^a · ρ^1.22 · f(V),   C = 4.736e4,   a = min(1.072e6 · V^-1.88 · ρ^-0.325, 1)
```

Here V is in m/s inside the formula for a, ρ is in kg/m³, and R_n is in m.

f(V), with V in km/s:

| V | 9.0 | 9.25 | 9.5 | 9.75 | 10.0 | 10.25 | 10.5 | 10.75 | 11.0 | 11.5 | 12.0 | 12.5 | 13.0 | 13.5 | 14.0 | 14.5 | 15.0 | 15.5 | 16.0 |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| f | 1.5 | 4.3 | 9.7 | 19.5 | 35 | 55 | 81 | 115 | 151 | 238 | 359 | 495 | 660 | 850 | 1065 | 1313 | 1550 | 1780 | 2040 |

f = 0 below 9 km/s. The stated validity is 10–16 km/s and R_n = 0.3–3 m.

### 2.2 Mars

**Tauber–Sutton Mars (ESTIMATE, recalled from memory and not verified):**

```
q_r [W/cm²] = 2.35e4 · R_n^0.526 · ρ^1.19 · f(V)
```

| V (km/s) | 6.0 | 6.5 | 7.0 | 7.5 | 8.0 | 8.5 | 9.0 |
|---|---|---|---|---|---|---|---|
| f | 0.2 | 1.0 | 1.95 | 3.42 | 5.1 | 7.1 | 9.3 |

This is superseded by West & Brandis 2020 (https://ntrs.nasa.gov/citations/20200003079; abstract only, ±25%). Modern analyses show that Mars entry radiation below 7 km/s is dominated by **CO₂ mid-IR bands at 4.3 µm and 2.7 µm**, which are invisible (MSL: https://ntrs.nasa.gov/citations/20190001792). In EAST shock-tube tests the visible spectrum shows CN violet at 359/388/422 nm and C₂ Swan at 474 nm, while CO 4+ dominates the VUV (Cruden et al., https://ntrs.nasa.gov/citations/20120016001).

### 2.3 Venus (verified)

Source: Tauber, Palmer & Prabhu, https://ntrs.nasa.gov/citations/20120001655.

```
q_r = 8.497e-63 · V^18  · ρ^1.2 · R_n^0.49   W/m²   (10,028 ≤ V ≤ 12,000 m/s)
q_r = 2.195e-22 · V^7.9 · ρ^1.2 · R_n^0.49   W/m²   (V < 10,028 m/s)
```

The Pioneer Venus large probe peak was 2,449 W/cm² at 10,880 m/s, ρ = 3.26e-3 kg/m³, 85.77 km, R_n = 0.363 m.

The emitters listed are CN violet and red, CO 4+, and C₂ Swan. Atomic emission is about 90% of the radiation at peak.

**Radiative cooling correction** (Tauber–Wakefield, quoted in the same paper):

```
q_r / q_r,adiabatic = 1/(1 + 3 Γ^0.7),   Γ = 2 q_r,adiabatic / (½ ρ V³)
```

Use this whenever Γ exceeds about 0.01.

### 2.4 Titan: Huygens (verified)

Source: Johnston et al., https://ntrs.nasa.gov/citations/20080008445.

| Item | Value |
|---|---|
| Composition N₂/CH₄/Ar | 0.9699/0.0230/0.0071 |
| R_n | 1.25 m physical, 1.35 m equivalent |
| Peak heating, t = 185 s | V = 5,489 m/s, ρ = 1.83e-4 kg/m³ |
| Peak heating, t = 189 s | V = 5,126 m/s, ρ = 2.96e-4 kg/m³, T∞ = 176.6 K |
| Peak heating, t = 193 s | V = 4,705 m/s, ρ = 3.79e-4 kg/m³ |
| Convective heating (uncoupled) | about 44 W/cm² (my Sutton–Graves estimate: 34.7 W/cm²) |
| Radiative heating, Boltzmann | 72–83 W/cm², **dominated by CN violet** |

Shock-tube data show the CN(B) population about 10× below Boltzmann, so the real radiation may be about 10× lower. **Titan is a CN-violet world:** radiation is comparable to convection even at 5 km/s.

### 2.5 Giant planets

**Galileo** (Erb, West & Johnston, https://ntrs.nasa.gov/citations/20200003199). Entry was 47.4 km/s with R_n = 0.222 m, a 44.86° sphere-cone, and 86.4% H₂ / 13.6% He by mole. Peak heating was about 30 kW/cm² and the heat load about 300 kJ/cm².

Reconstructed trajectory:

| Altitude (km) | 190 | 170 | 150 | 140 | 130 | 120 (peak, t = 53.2 s) | 110 | 100 | 90 | 80 |
|---|---|---|---|---|---|---|---|---|---|---|
| V (m/s) | 46,951 | 46,256 | 44,813 | 43,531 | 41,591 | 38,617 | 34,296 | 28,440 | 21,342 | 13,544 |
| ρ (kg/m³) | 3.16e-5 | 7.03e-5 | 1.49e-4 | 2.27e-4 | 3.49e-4 | 5.56e-4 | 8.36e-4 | 1.23e-3 | 1.85e-3 | 3.06e-3 |

My Sutton–Graves estimate at peak is 19.7 kW/cm² convective.

**H₂–He shock tube** (Cruden & Bogdanoff, https://ntrs.nasa.gov/citations/20160003113). For 89:11 H₂:He at 13–66 Pa, **no radiation was detected below 25 km/s**. Above that, Lyman-α and Balmer lines appear: Hα 656.28, Hβ 486.14, Hγ 434.05, Hδ 410.17 nm. Measured radiation was up to 8× below Boltzmann predictions.

**Uranus** entry is 21.9–23.1 km/s with peak heating of 2.5–3.5 kW/cm², almost all convective; radiative heating is about zero. **Neptune** entry is about 28 km/s with 4.4–9.6 kW/cm². CH₄ may make radiation comparable to convection there. Sources: https://ntrs.nasa.gov/citations/20170009841, arXiv:1708.00235 (https://arxiv.org/abs/1708.00235).

### 2.6 When radiation dominates

| Atmosphere | Radiative share | Status |
|---|---|---|
| Earth | About 10% for Stardust (12.8 km/s, R = 0.23 m); about 50% for a CEV-size capsule at lunar return (NESC, https://ntrs.nasa.gov/citations/20090014204). Rough rule: q_r ≈ q_c near 11–12 km/s for R_n of 1–5 m. | Rule is ESTIMATE |
| Mars | Visible-band radiation is small below 7 km/s | |
| Venus | Dominates above about 10 km/s | |
| Titan | Comparable at 5 km/s, with large uncertainty | |
| H₂–He giants | Negligible below 25 km/s; significant at Galileo speeds | |

---

## 3. Shock-layer state

### 3.1 Equilibrium post-shock temperature: the "staircase" model (computed, validated)

**Concept.** Behind a strong normal shock, nearly all of the kinetic energy becomes enthalpy:

```
h₂ ≈ ½V² + h∞
```

That enthalpy is split between thermal energy c_p·T and chemical sinks: dissociation, then ionization. Each sink switches on over a narrow band around a pressure-dependent "half-reaction" temperature T_½.

Energy per mole of the *initial* mixture:

```
e     = M̄·V²/2 + c_p0·T∞                                   [J/mol]
h(T)  = c_p0·T + Σ_k α_k(T,p) · (E_k + Δc_p,k·T)
α_k   = 1 / (1 + exp(−(T − T_½,k)/(0.10·T_½,k)))
1/T_½,k(p) = 1/T_½,k(1 atm) − b_k · ln(p_atm),   p_atm = ρV²/101325
Solve h(T_s) = e for T_s by bisection (about 30–40 iterations).
```

**Sink data** (computed with Cantera and NASA-9). E is the energy per parent molecule. The c_p values are per particle in units of R, with internal modes frozen at the high-T limit: diatomic 4.0, CO₂ 6.5, H₂ 4.0, CH₄ 8, NH₃ 7, H₂O 6, SO₂ 7, atoms 2.5, and products N₂ or CO 4.5. Ionization adds +2.5R per ion, for the electron.

| Parent | Step | E (eV) | T_½ at 1 atm (K) | b (K⁻¹) | Δ particles |
|---|---|---|---|---|---|
| O₂ | → 2O | 5.17 | 3,873 | 1.62e-5 | +1 |
| N₂ | → 2N | 9.80 | 7,123 | 8.36e-6 | +1 |
| H₂ | → 2H | 4.52 | 3,821 | 1.80e-5 | +1 |
| CO₂ | → CO + O | 5.51 | 3,059 | 1.53e-5 | +1 |
| CO₂ | then CO → C + O | 11.16 | 7,146 | 7.43e-6 | +1 |
| CO | → C + O | 11.16 | 7,146 | 7.43e-6 | +1 |
| CH₄ | → C + 2H₂ | 8.20 | 1,414 | 4.12e-5 | +2 |
| CH₄ | then → C + 4H | 9.04 | 3,821 | 1.80e-5 | +2 |
| NH₃ | → ½N₂ + 1.5H₂ | 0.48 | 427 | 1.55e-4 | +1 |
| NH₃ | then H₂ → H | 6.78 | 3,821 | 1.80e-5 | +1.5 |
| NH₃ | then N₂ → N | 4.90 | 7,123 | 8.36e-6 | +0.5 |
| H₂O | → 2H + O | 9.61 | 3,346 | 1.62e-5 | +2 |
| SO₂ | → S + 2O | 11.11 | 3,441 | 1.43e-5 | +2 |

Ionization:

| Atom | E (eV) | T_½ at 1 atm (K) | b (K⁻¹) |
|---|---|---|---|
| N | 14.53 | 14,745 | 5.12e-6 |
| O | 13.62 | 15,336 | 5.14e-6 |
| H | 13.60 | 15,309 | 5.24e-6 |
| C | 11.26 | 13,036 | 6.38e-6 |
| He | 24.59 | 22,545 | 2.99e-6 |
| Ar | 15.76 | 14,512 | 4.65e-6 |
| Ne | 21.56 | 18,840 | 3.42e-6 |
| S | 10.36 | 12,183 | 6.67e-6 |
| Kr | 14.00 | 13,251 | ≈ 5e-6 (ESTIMATE) |
| Xe | 12.13 | 11,864 | ≈ 6e-6 (ESTIMATE) |
| Na | 5.14 | 7,222 | ≈ 1e-5 (ESTIMATE) |

**Fallback for an unknown molecule (ESTIMATE):**

- Atomization energy E from bond energies.
- T_½(1 atm) ≈ E[eV] × 700 K for diatomics. Polyatomics with weak first bonds dissociate lower; the table shows CH₄ and NH₃ as extreme cases.
- b ≈ 1.5e-5 K⁻¹.

**Accuracy against a full Cantera equilibrium normal-shock solution** (ρ from 1e-6 to 1e-2 kg/m³, V from 1.5 to 50 km/s):

| Atmosphere | Mean \|error\| |
|---|---|
| Air | 3.7% |
| Mars | 7.9% |
| Titan | 5.5% |
| Jupiter | 3.2% |
| Venus | 7.7% |
| Uranus | 1.8% |

The worst errors are at V ≤ 2 km/s, where the model runs up to 25% low. That is harmless, because nothing glows there.

**Anchor points from Cantera:**

| Case | T_s |
|---|---|
| Air, 70 km, 7.5 km/s | 6,128 K (Huber's NASA TR R-163 chart agrees; https://ntrs.nasa.gov/citations/19640014678) |
| Air, 60 km, 10.5 km/s | 10,658 K |
| Air, 12 km/s | 11,300–12,200 K |

Air at ρ = 1e-4 kg/m³:

| V (km/s) | 2 | 3 | 4 | 5 | 6 | 7 | 8 | 10 | 12 | 15 |
|---|---|---|---|---|---|---|---|---|---|---|
| T₂ (K) | 1,902 | 2,727 | 3,722 | 4,917 | 5,472 | 5,938 | 6,468 | 9,556 | 11,447 | 13,494 |

Mars at ρ = 1e-3 kg/m³:

| V (km/s) | 3 | 4 | 5 | 6 | 7 | 8 | 10 | 12 |
|---|---|---|---|---|---|---|---|---|
| T₂ (K) | 2,477 | 2,939 | 3,458 | 5,017 | 6,468 | 7,045 | 8,943 | 12,342 |

The Mars curve shows plateaus at the CO₂ and CO dissociation steps.

Titan at ρ = 1e-4 kg/m³:

| V (km/s) | 3 | 4 | 5 | 6 | 8 | 10 |
|---|---|---|---|---|---|---|
| T₂ (K) | 2,897 | 4,402 | 5,066 | 5,513 | 6,322 | 8,399 |

Jupiter at ρ = 1e-4 kg/m³:

| V (km/s) | 10 | 15 | 20 | 25 | 30 | 40 | 50 |
|---|---|---|---|---|---|---|---|
| T₂ (K) | 2,670 | 3,303 | 4,037 | 8,382 | 11,398 | 14,459 | 17,243 |

The jump at 20–25 km/s is H₂ dissociation completing, followed by the start of ionization.

**Cost.** The direct per-frame solve is about 30 iterations × (8–12 sinks) ≈ 300 exp() calls, which is a few µs. That is acceptable for one vehicle, but the load-time table in §7 is better.

### 3.2 Density ratio ε = ρ∞/ρ₂ (computed, validated)

```
ν  = 1 + Σ_s x_s Σ_k Δn_k α_k  +  Σ_s x_s Σ_atoms n_a α_ion,a     (particles per initial particle)
c  = ν · R · T_s / (M̄ · V²)
ε  = (1 − sqrt(1 − 4c)) / 2
```

This comes from p₂ ≈ ρV²(1−ε) and ρ₂ = p₂M̄/(νRT_s).

Mean error against Cantera:

| Atmosphere | Mean error | Max error |
|---|---|---|
| Air | 3.9% | |
| Mars | 8.1% | 25% |
| Titan | 5.4% | |
| Jupiter | 2.9% | |
| Venus | 10% | |
| Uranus | 1.7% | |

Typical values:

| Atmosphere / speed | ε |
|---|---|
| Air, 2 km/s | 0.16 |
| Air, 3 km/s | 0.10–0.12 |
| Air, 4–5 km/s | 0.08–0.09 |
| Air, 7–15 km/s | 0.055–0.065 |
| Mars and Venus | 0.04–0.07 |
| H₂–He | 0.07–0.12 |

### 3.3 Standoff and shock shape

**Sphere standoff, real-gas form (recommended):**

```
Δ / R_n ≈ 0.78 · ε
```

This is from Hornung (Caltech) and the equivalent Δ/D ≈ 0.41ε correlation (Sandia report, https://www.osti.gov/biblio/2003391). Typical values are Δ/R_n ≈ 0.045 for Shuttle at 70 km and 0.08 for Galileo.

**Billig (1967) perfect-gas correlations, γ = 1.4** (verified as quoted in arXiv:2609.17593 and arXiv:2410.18827):

```
Sphere:   Δ/R = 0.143·exp(3.24/M²),   R_c/R = 1.143·exp(0.54/(M−1)^1.2)
Cylinder: Δ/R = 0.386·exp(4.67/M²),   R_c/R = 1.386·exp(1.80/(M−1)^0.75)
Shock:    x = R + Δ − R_c·cot²μ·[sqrt(1 + (y·tanμ/R_c)²) − 1],   μ = asin(1/M)
```

At high Mach number Billig gives Δ/R → 0.143. That is about 2–3 times too thick for real dissociating gas.

**Real-time shape (ESTIMATE, a hybrid):** use the Billig hyperbola with Δ = 0.78·ε·R_n and R_c = (R_n + Δ)·exp(0.54/(M−1)^1.2). The visible glow only matters within about 1–2 R_n of the nose. The far shock is invisible.

**Brightness along the shock (ESTIMATE).** The local post-shock state depends on the normal velocity component V_n = V·cos β. To first order, sample the emission table at V·cosθ at three angles (0°, 45°, 70°) and interpolate. The emission falls off much faster than heating, because exp(−θ/T) is steep.

### 3.4 Wake and trail (mostly ESTIMATE)

- **Near wake.** The flow expands around the shoulder, recompresses at a "neck" about 1–2 diameters downstream, and continues as a turbulent wake. The classic analysis is Lees & Hromas (DTIC AD0600632, https://apps.dtic.mil/sti/citations/AD0600632). Wake radius growth ∝ x^(1/3) for a turbulent hypersonic wake is **ESTIMATE**; I did not verify it.
- **Recommended real-time trail.** Use emission ∝ B·exp(−x/(V·τ_w)) with τ_w ≈ 0.05–0.2 s, and wake radius r(x) = r_b·(1 + (x/(2D))^(1/3)). Both are **ESTIMATE**.
- **Persistent train (verified, Hayabusa2, arXiv:2611.16291).** A chemiluminescent train lit up 0.5–0.9 s after passage, peaked at 1.1–1.9 s, and decayed with τ = 0.9–3 s. No co-moving wake was detected, so the light was surface- and shock-dominated.
  - Stardust: "a wake train was visible to the eye" (https://ntrs.nasa.gov/citations/20090014204).
  - Use the train only above about 10 km/s at high altitude (ρ < 1e-4 kg/m³), **ESTIMATE**.

### 3.5 Rarefaction (Knudsen)

```
λ = M̄ / (√2 · π · d² · N_A · ρ)   [m]
```

The effective collision diameter for air is d ≈ 3.65e-10 m (US Standard Atmosphere 1976, https://ntrs.nasa.gov/citations/19770003812). For air this gives λ ≈ 8.0e-8/ρ m: 6.6e-8 m at sea level and about 0.14 m at 100 km. For other gases, use the mole-weighted Lennard-Jones σ as d.

Regimes, with Kn = λ/R_n:

| Kn | Regime |
|---|---|
| < 0.01 | Continuum: thin, crisp shock |
| 0.01–1 | Transitional: thick, merged, diffuse glow |
| > 10 | Free-molecular: no shock |

The TFAWS Starship analysis puts the rarefied-to-continuum switch near Kn ≈ 1e-3 on vehicle length, and finds rarefied glow red-dominated (https://tfaws.nasa.gov/wp-content/uploads/TFAWS2025-AERO-VI-04_NEQAIR-In-Flight-Concept_Briant.pdf).

**Visual mapping (ESTIMATE):**

- Shock edge blur width ≈ Δ + 3λ.
- Crispness = Δ/(Δ + 3λ).
- Optional collision-limited emission factor 1/(1 + 10·Kn) for Kn > 0.1.

---

## 4. Visibility onset and flight regimes

### 4.1 Observations

| Vehicle / event | Speed | Visible plasma | Colour reported | Source |
|---|---|---|---|---|
| Space Shuttle | 7.5 km/s; peak heating and blackout near 70 km | From about 4 min after entry interface (122 km); "Looks like a blast furnace" (Columbia). White-hot plume from Mach 22 to Mach 15 (T. Jones) | "intense, orange-pink glow"; STS-41G "hot pink-orange"; STS-132 orange | https://airandspace.si.edu/air-and-space-quarterly/issue-9/astronaut-jones-interview |
| Starship IFT-3/5 | about 7.4–8 km/s | Orange glow on fins and belly at about 100 km, becoming plasma within seconds; imagery to about 75–77 km; "purple-blue hue is gone" by Mach 13 (15,395 km/h) | Red when rarefied and dim; NEQAIR spectrum strong at 400–450 and 600–720 nm with a green trough; "purple hue may be due to saturated pixel color distortion" | TFAWS 2025 Briant (URL above); Space.com IFT-3 coverage; Aerospace America, Apr 2024 |
| Stardust SRC | 12.8 km/s | Bright point source and wake train. Post-shock peak about 23,000 K (nonequilibrium), relaxing to about 11,000 K. Fully dissociated, >10% ionized; N and O lines dominate | "bluish early in the entry and then becoming orange-red" (the heat-shield blackbody dominates the visible) | https://ntrs.nasa.gov/citations/20090014204 |
| Hayabusa2 SRC | about 12 km/s, 80–49 km | Light is surface-dominated. Luminous efficiency τ(400–680 nm) ≈ 0.2%. Heat-shield colour temperature 2,720 → 3,080 K | CN violet, CH 431, C₂ Swan (T_rot ≈ 9,200 K), N₂⁺ 391.4 (4× weaker than CN), Balmer lines, Na D, O I 533/616 | arXiv:2611.16291 |
| Meteors | 11–72 km/s | Begin heights mostly 90–115 km; faster meteors start higher | Metal lines (Na, Mg, Fe, Ca) | arXiv:1908.01565, arXiv:2312.00897 |
| Huygens, Titan | about 6 km/s | Not observed. Models give CN-violet-dominated radiation | Violet (model) | NTRS 20080008445 |
| Galileo, Jupiter | 47.4 km/s | Not observed. Radiation significant | H Balmer and continuum (model) | NTRS 20200003199 |

### 4.2 Practical onset rules

These come out of the model in §7. Use them to sanity-check an implementation.

- **Earth:**
  - Plasma glow needs T_s above about 4,000 K, which means V above about 4 km/s, and ρ·R_n above about 1e-7 kg/m².
  - Onset at orbital speed is near 100 km (Starship, R_n about 4.5 m).
  - Glow fades out around Mach 10–13 at 50–55 km.
  - 2–3 km/s **never** produces shock-layer plasma, at any altitude.
- **Mars:** CO₂ dissociates easily, so the CO+O and CO Ångström blue glow begins near 4.5–5 km/s. This is **ESTIMATE**.
- **Titan:** CN violet appears from about 4 km/s, because carbon from CH₄ is available at low T.
- **H₂–He giants:** nothing below about 20 km/s. The Balmer glow switches on at 22–25 km/s, matching the shock-tube onset (§2.5).

### 4.3 Low-speed effects that are not plasma

- **Hull incandescence** (§6). At 3 km/s and 40 km, the stagnation region reaches about 1,400–1,550 K in radiative equilibrium. That is a dull-orange nose with no plasma.
- **Vapor cones / Prandtl–Glauert condensation.** These appear in transonic flight at M ≈ 0.85–1.2 in humid lower atmosphere. Local expansion drops the temperature below the dew point. They were seen on Shuttle ascents 25–33 s after liftoff. They are white, last milliseconds to seconds, and attach as a cone or disk at the expansion regions (https://en.wikipedia.org/wiki/Vapor_cone).
  - **Trigger (ESTIMATE):** 0.85 < M < 1.15, ρ > 0.3 kg/m³, and the atmosphere contains a condensable species (H₂O, NH₃, CH₄ at Titan T) near saturation.
  - These are not plasma, so drive them from a separate system.

---

## 5. Colour by composition

### 5.1 Physics

In an optically thin, collisionally excited layer, each emitter m contributes intensity:

```
I_m ∝ (column) · x_m · gate_m(T_s, p) · η_m · exp(−θ_m / T_s)
```

| Symbol | Meaning |
|---|---|
| x_m | Mole fraction of the parent species |
| gate_m | Fraction of the parent in the emitting form: molecule surviving (1−α)², intermediate α₁(1−α₂)², or atom α |
| θ_m | Upper-state excitation energy divided by k_B. **Verified from NIST** (table below) |
| η_m | Relative visual efficiency: Einstein A × branching into 380–750 nm × eye response, relative to N₂ bands = 1. **All η are ESTIMATE**, chosen so that the dominant emitter in each atmosphere matches the literature in §2 and §4 |

The perceived colour is the intensity-weighted sum of per-emitter tints. Above about 9,000 K, a growing line forest plus free-bound continuum whitens the spectrum. Model this by blending toward the blackbody colour of T_s with weight f_c = saturate((T_s − 9,000)/7,000). This blend is **ESTIMATE**; it is motivated by Stardust "bluish" and Galileo continuum.

### 5.2 Excitation temperatures (verified)

| Emitter | Upper level | E_up (eV) | θ = E/k (K) | Source |
|---|---|---|---|---|
| N₂ 1+ (B³Π_g → A) | T_e 59,619 cm⁻¹ | 7.39 | 85,800 | NIST WebBook N₂ (https://webbook.nist.gov/cgi/cbook.cgi?ID=C7727379&Mask=1000) |
| N₂ 2+ (C³Π_u → B) | T_e 89,137 cm⁻¹ | 11.05 | 128,000 | Same |
| C₂ Swan (d³Π_g → a) | T_e 20,022 cm⁻¹ | 2.48 | 28,800 | NIST WebBook C₂ (https://webbook.nist.gov/cgi/cbook.cgi?ID=C12070154&Mask=1000) |
| CN violet (B²Σ⁺ → X) | 0–0 band head 388.3 nm | 3.19 | 37,000 | Band head wavelength |
| H Balmer (n=3) | Hα 656.28 | 12.09 | 140,300 | NIST ASD |
| O I 777.19 | 3p ⁵P | 10.74 | 124,600 | NIST ASD |
| N I 746.83 | 3p ⁴S° | 12.00 | 139,200 | NIST ASD |
| He I 587.56 | 3d ³D | 23.07 | 267,700 | NIST ASD |
| Ar I 811.53 | 4p | 13.08 | 151,700 | NIST ASD |
| Ar II 487.99 | ion (15.76) + 19.68 | 35.4 | 411,000 | NIST ASD |
| Ne I 640.22 | 3p | 18.56 | 215,400 | NIST ASD |
| Kr I 587.09 | 5p | 12.14 | 140,900 | NIST ASD |
| Xe I 467.12 (visible) / 823.16 (IR) | | 10.97 / 9.82 | 127,300 / 114,000 | NIST ASD |
| Na D 589.0 | 3p | 2.10 | 24,400 | NIST ASD |
| Mg I b 518.36 | 4s ³S | 5.11 | 59,300 | NIST ASD |
| C I 247.86 (UV) | | 7.68 | 89,100 | NIST ASD |
| K I 766.5 | 4p | 1.62 | 18,800 | ESTIMATE (memory) |
| Li I 670.8 | 2p | 1.85 | 21,400 | ESTIMATE (memory) |
| Ca I 422.7 | 4p | 2.93 | 34,000 | ESTIMATE (memory) |

NIST ASD: https://physics.nist.gov/PhysRefData/ASD/lines_form.html. Line lists: https://physics.nist.gov/PhysRefData/Handbook/Tables/<element>table2.htm.

### 5.3 Computed spectral tints (CIE 1931 → linear sRGB)

These were computed from line and band lists, with relative strengths per the NIST Handbook. Band shapes are **ESTIMATE**. Results are gamut-mapped by adding white and normalized so max = 1. Y_eff is the photopic luminance per unit emitted weight; low values mean the emitter is dim to the eye.

| Emitter (main visible features, nm) | Linear sRGB | Y_eff |
|---|---|---|
| N₂ 1+ (580–780 red-orange bands) | (1, .077, 0) | .22 |
| N₂ 2+ (337, 358, 380 violet/UV) | (.25, 0, 1) | ≈0 |
| N₂⁺ 1− (391.4, 427.8) | (.21, 0, 1) | .005 |
| **Air composite** (1+ ×1, 1− ×2, 2+ ×1) | (1, .031, .148), #ff316b, rose/pink | |
| O I (777, 845 + weak visible) | (1, .36, .30) | .03 |
| N I (742–747, 821, 868; mostly IR) | Deep red, very dim | ≈0 |
| H Balmer (656, 486, 434, 410) | (.90, .03, 1), magenta | .085 |
| He I (588, 668, 707, 502, 447, 389) | (1, .27, .35), pink-salmon | .32 |
| Ar I (697–812 red + 415–434 blue) | (.25, 0, 1), violet | .003 |
| Ar II (434–488) | (0, .12, 1), blue | .094 |
| Ne I (585–725) | (1, .24, 0), orange-red | .17 |
| Kr I (587, 557, 760) | (1, .40, 1), pink-lilac | .30 |
| Kr II / Xe I visible | (0, .05, 1), blue | |
| Xe II (542, 484, 529–534, 598, 605) | (.49, 1, 0), green | .63 |
| CN violet (388, 421, 359) | (.23, 0, 1), violet | .002 |
| CN red (A–X, 650–915) | (1, 0, .08) | |
| C₂ Swan (474, 516, 564) | (0, 1, .59), green-cyan | .53 |
| CH (431, 389) | (.24, 0, 1) | |
| CO Ångström (451, 483, 520, 561) | (0, .54, 1), sky blue | .33 |
| CO₂⁺ FDB (288–434) | (.24, 0, 1) | |
| CO + O chemiluminescent continuum (peak about 410) | (0, .23, 1), blue | .10 |
| NO + O air afterglow | (1, .55, .17), yellow-orange | |
| OH (306 UV) + Hα | (1, .13, .49) | |
| NH (336) + NH₂ α (570–690) | (1, .15, 0) | |
| S₂ B–X (290–520) | (.13, 0, 1) | |
| Na D | (1, .25, 0), orange-yellow | .77 |
| K I | (1, 0, .09), deep red | |
| Mg I b | (0, 1, .42), green | .67 |
| Ca | (.26, 0, 1) | |
| Fe blend | (0, .46, 1) | |
| Li | (1, 0, .09) | |

Band sources:

- Hayabusa2 paper (CN, N₂⁺, CH, C₂).
- CO Ångström and CO₂⁺ FDB: arXiv:2406.14105.
- Atomic lines: NIST.
- NO+O afterglow: modelled as a Gaussian at 640 nm. The real look is more yellow-green, so consider re-centring at 580 nm (**ESTIMATE**).

**Render tints.** Pure computed tints are extremely saturated, because they are narrow lines. Observers and cameras report softer colours: "orange-pink" for Shuttle, and Starship's purple is attributed to pixel saturation. I recommend rendering with tints mixed about 30% toward white. The softened values in §5.4 do this and are **ESTIMATE**.

### 5.4 Data model (one row per emission mode)

```csharp
struct EmissionMode {
  string parent;     // species name in the atmosphere composition
  float  theta;      // K, upper-level energy / k
  float  eta;        // relative visual efficiency (N2 bands = 1)
  Gate   gate;       // Mol=(1-α1)², Atom=α1, Mid=α1(1-α2)², Atom2=α2, Any=1
  Vector3 tint;      // linear sRGB, max-normalized, softened
}
// Synergy emitters, which need atoms from two parents:
//   CN : η=2.0, θ=37,000 K, weight = η · C_free · N_src · e^{-θ/T} · S_CN(T)
//   C2 : η=0.1, θ=28,800 K, weight = η · C_free² · e^{-θ/T} · S_C2(T)
//   C_free = x_CH4·α1(CH4) + x_CO2·α2(CO2) + x_CO·α1(CO)
//   N_src  = 2·x_N2 + x_NH3
//   S(T) = molecular survival = 1/(1+exp(−(D/k)(1/T − 1/T_surv)))
//     CN: D/k = 89,600 K (D0 7.7 eV), T_surv ≈ 6,500 K
//     C2: D/k = 72,000 K (D0 6.2 eV), T_surv ≈ 5,500 K     (T_surv are ESTIMATE)
```

**Emission table.** θ values are verified (§5.2). η, gates and softened tints are **ESTIMATE**.

| Parent | Mode | θ (K) | η | Gate | Render tint (lin) | Hex |
|---|---|---|---|---|---|---|
| N₂ | N₂ bands (1+ ≫ 1−, 2+) | 85,800 | 1.0 | Mol | (1.00, .22, .32) | #ff8199 |
| N₂ | N I lines + continuum | 139,000 | 3.0 | Atom | (.62, .70, 1.00) | #cedaff |
| O₂ | O I lines (777) | 124,600 | 0.3 | Atom | (1.00, .36, .30) | #ffa295 |
| O₂ | O⁺ continuum | 160,000 | 2.0 | Atom | (.60, .70, 1.00) | #cbdaff |
| CO₂ | CO + O continuum / CO Ångström | 60,000 | 0.3 | Mid | (.20, .45, 1.00) | #7cb3ff |
| CO₂ | C/O lines + continuum | 125,100 | 3.0 | Atom2 | (.70, .80, 1.00) | #dae7ff |
| CO | CO Ångström | 125,100 | 0.5 | Mol | (.25, .60, 1.00) | #89cbff |
| CO | C/O lines + continuum | 140,000 | 3.0 | Atom | (.70, .80, 1.00) | #dae7ff |
| H₂ | H Balmer | 140,300 | 2.0 | Atom | (.95, .25, 1.00) | #f989ff |
| CH₄ | CH 431 | 33,400 | 0.5 | Mid | (.35, .20, 1.00) | #a07cff |
| CH₄ | H Balmer | 140,300 | 4.0 | Atom2 | (.95, .25, 1.00) | #f989ff |
| NH₃ | NH₂ α bands | 40,000 | 0.3 | Any | (1.00, .35, .10) | #ffa059 |
| NH₃ | Balmer + N | 140,300 | 3.0 | Atom2 | (.95, .35, .90) | #f9a0f3 |
| H₂O | OH + Hα | 90,000 | 0.5 | Any | (1.00, .30, .55) | #ff95c4 |
| H₂O | Balmer + O | 140,300 | 3.0 | Atom | (.90, .50, 1.00) | #f3bcff |
| SO₂ | S₂/SO bands | 70,000 | 0.5 | Any | (.30, .25, 1.00) | #9589ff |
| SO₂ | S/O lines + continuum | 130,000 | 3.0 | Atom | (.60, .80, 1.00) | #cbe7ff |
| Ar | Ar I | 151,800 | 1.0 | Any | (.44, .25, 1.00) | #b189ff |
| Ar | Ar II | 410,000 | 1.0 | Any | (.25, .34, 1.00) | #899eff |
| He | He I | 267,700 | 1.0 | Any | (1.00, .45, .50) | #ffb3bc |
| Ne | Ne I | 215,300 | 1.0 | Any | (1.00, .30, .08) | #ff9550 |
| Kr | Kr I | 140,900 | 1.0 | Any | (.85, .65, 1.00) | #edd3ff |
| Xe | Xe I | 127,300 | 1.0 | Any | (.30, .35, 1.00) | #95a0ff |
| (C + N) | CN violet | 37,000 | 2.0 | Synergy | (.40, .15, 1.00) | #aa6cff |
| (C + C) | C₂ Swan | 28,800 | 0.1 | Synergy | (.20, 1.00, .65) | #7cffd3 |
| Unknown | Fallback | 130,000 | 1.0 | Any | (.80, .80, 1.00) | #e7e7ff |

Here α₁ and α₂ are the logistic progress of the parent's first and second dissociation steps from §3.1. For the emission gates, use the equilibrium-tail form α = 1/(1 + exp(−(E/2k)(1/T_½ − 1/T))), which has the correct Arrhenius tail. The squared survival factors suppress molecular bands quickly once dissociation passes about 50%.

**Ablation and contaminant add-ons (optional; ESTIMATE weights):**

- Na D: θ 24,400 K, orange.
- K: 18,800 K, deep red.
- Mg b: 59,300 K, green.
- Fe: about 40,000 K, blue-white.
- Carbon-phenolic or PICA heat shields add CN and C₂ even in air; Hayabusa2 showed CN violet and C₂ Swan.

Use a per-part "ablator" flag, adding x_eff ≈ 0.01 C and 0.005 N to the local mixture while T_w > 2,000 K.

### 5.5 Expected look by world (model output, then literature)

| World / speed | Dominant visible emitters | Expected hue | Confidence |
|---|---|---|---|
| Earth, 4–8 km/s | N₂ 1+ (red-orange) + N₂⁺ 1− / N₂ 2+ (violet) | Pink-rose to orange-pink; the red/orange hull adds orange later | High: Shuttle, Starship |
| Earth, > 10 km/s | N, O lines + continuum | Lavender-white to blue-white, then orange-red heat shield | High: Stardust |
| Mars / Venus, < 7 km/s | CO + O chemiluminescence, CO Ångström, CN violet | Blue to violet-blue | ESTIMATE |
| Mars / Venus, > 9 km/s | C/O atomic lines + continuum (about 90% atomic), CN, C₂ | Cyan-white to blue-white with a faint green tinge | Medium: PV emitter list |
| Titan, 4–7 km/s | CN violet (C from CH₄, N from N₂) | Deep violet / indigo | Medium: models |
| Jupiter / Saturn, > 25 km/s | H Balmer + He I + continuum | Magenta-pink, whitening to blue-white at > 35 km/s | Medium |
| Jupiter / Saturn, < 20 km/s | None | No plasma, despite heating of kW/cm² | High: shock tube |
| Uranus / Neptune (with CH₄) | C₂ Swan + CH below 23 km/s; Balmer above 25 km/s | Green-cyan (comet-like C₂) changing to pink-magenta | ESTIMATE. Real stratospheric CH₄ is ≪ 1e-3, so the real glow is faint |
| Ar-rich / noble | Ar I violet; Ne orange (neon-sign); He pink; Kr lilac; Xe blue | Like the discharge tube of the same gas | High for hue, low for onset |

---

## 6. Wall temperature and incandescence

**Radiative equilibrium with a hot-wall correction:**

```
ε_w σ T_w⁴ = q_c · max(0, 1 − c_p T_w / (V²/2 + c_p T∞))      (solve by 8–10 Newton or bisection steps, or iterate once per frame)
```

Use ε_w ≈ 0.85, with σ = 5.670e-8 W/(m²·K⁴).

**Clamps:**

- T_w ≤ T_s.
- T_w ≤ about 3,800 K, the carbon/ablator surface limit (**ESTIMATE**). Stardust's radiative-equilibrium wall was 3,775 K, or about 3,000 K with ablation (NESC). The Hayabusa2 heat shield was 2,720–3,080 K.

**Thermal lag:**

```
dT_w/dt = (T_w,eq − T_w)/τ_w
```

τ_w ≈ 5–30 s for tiles and ablators, 1–5 s for thin metal (**ESTIMATE**). Thermal lag is what stops a short 2 km/s hop from glowing.

**Material reference points:**

- Shuttle RCC reached about 1,538 °C (2,800 °F).
- Shuttle tiles were rated below about 1,260 °C (2,300 °F) (https://ntrs.nasa.gov/citations/19810005656).
- A Starship broadcast quoted about 1,400 °C.
- The Draper point is 798 K, where dull red first becomes visible.
- Glow intensity scales as σT⁴, or more steeply in the visible: about T^10–T^12 near 1,000–2,000 K, **ESTIMATE**. Map visible brightness ∝ saturate((T_w − 750)/1,500)^2.

**Blackbody colour** (computed, linear sRGB, max = 1):

| T (K) | 800 | 1000 | 1200 | 1500 | 1800 | 2000 | 2500 | 3000 | 4000 | 5000 | 6500 | 8000 | 10000 | 15000 | 20000 |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| r | 1 | 1 | 1 | 1 | 1 | 1 | 1 | 1 | 1 | 1 | 1 | .77 | .61 | .46 | .41 |
| g | 0 | .028 | .078 | .15 | .21 | .26 | .37 | .48 | .65 | .79 | .94 | .80 | .70 | .58 | .54 |
| b | .02 | 0 | 0 | 0 | 0 | .008 | .07 | .15 | .38 | .63 | .99 | 1 | 1 | 1 | 1 |

**Distribution over the hull:** T_w(θ) = T_w0 · (cos^1.5 θ)^¼ ≈ T_w0 · cos^0.375 θ, using §1.3.

Hot-wall sanity values (R_n in brackets):

| Case | q_cold | T_w (hot-wall) | T_w (cold-wall formula) |
|---|---|---|---|
| Shuttle, 70 km, 7.5 km/s [1 m] | 68.4 W/cm² | 1,903 K | 1,941 K |
| Apollo, 60 km, 10.5 km/s [4.69 m] | 167.6 W/cm² | 2,398 K | 2,428 K |
| 3 km/s, 40 km [0.5 m] | 43.0 W/cm² | 1,541 K | 1,728 K |
| 3 km/s, 40 km [1 m] | 30.4 W/cm² | 1,428 K | 1,585 K |
| 2 km/s, 30 km [0.5 m] | 27.3 W/cm² | 1,215 K | 1,543 K |
| 2 km/s, 50 km [0.5 m] | 6.5 W/cm² | 923 K | 1,076 K |
| 1 km/s, 20 km [0.5 m] | 7.5 W/cm² | 600 K | 1,117 K |
| Mars, 30 km, 5.5 km/s [1 m] | 115.9 W/cm² | 2,115 K | 2,214 K |
| Huygens [1.35 m] | 34.7 W/cm² | 1,576 K | 1,638 K |
| Pioneer Venus [0.363 m] | 2,315 W/cm² | 4,567 K → clamp | |
| Galileo [0.222 m] | 19.7 kW/cm² | 7,700 K → clamp at about 3,800 K | |

The 1 km/s case shows why the hot-wall factor matters: SR-71-class flight is about 600 K, so no glow. The actual Shuttle RCC reached about 1,810 K, a little below the model, because the wall was non-catalytic.

---

## 7. Recommended minimal real-time model

### 7.1 Load time (per atmosphere)

1. **Mixture properties:**
   - M̄ = Σ x_i M_i.
   - Mass fractions.
   - k_SG from the mixture rule (§1.1), with the eq. 42 fallback for unknown gases.
   - c_p0 = Σ x_i c_p,i·R.
   - Collision diameter d = Σ x_i σ_i.
2. **Grid:**
   - V from 0 to 60 km/s, 200 m/s steps up to 16 km/s, then 1 km/s steps (about 125 rows).
   - log₁₀ρ from −9 to 0 in steps of 0.5 (19 columns).
   - T∞ = the atmosphere's mean upper temperature. Sensitivity is weak.
3. **Per cell:**
   - Solve T_s (§3.1) and ε (§3.2).
   - Evaluate every emission mode (§5.4) at T_s and p = ρV².
   - S = Σ weights.
   - tint = Σ w·tint / S, blended with the blackbody colour of T_s by f_c.
   - Store {T_s, ε, log₁₀S (floored at −40), r, g, b}.

The table is about 125 × 19 × 6 floats ≈ 57 KB per atmosphere. It takes about 2,400 solves × 40 iterations × 10 exp ≈ 1M exp, which is about 10 ms in C#.

### 7.2 Per frame (per vehicle)

```csharp
float lr   = log10(rho);
var  c     = Bilerp(table, V, lr);                 // T_s, eps, log10S, rgb
float L    = log10(rho * Rn / Mbar) + c.log10S;    // log10 of emitting column x weight
float B    = saturate((L - L0) / (L1 - L0));       // L0 = -12.5, L1 = -5.0  (ESTIMATE calibration)
float q    = kSG * sqrt(rho / Rn) * V*V*V * max(0, 1 - cpw*Tw/(0.5f*V*V + cp*Tinf));
float Delta= 0.78f * c.eps * Rn;
float lam  = Mbar / (1.41421f*PI*d*d*NA*rho);
float crisp= Delta / (Delta + 3*lam);
Tw        += (min(pow(q/(0.85f*SIGMA),0.25f), min(c.T_s, 3800)) - Tw) * dt / tauW;
// render: shock-layer shell at offset Delta (Billig hyperbola), colour c.rgb, intensity f(B);
//         wake ribbon, length ~ V*tau_w, same colour fading toward the afterglow tint; hull emissive = blackbody(Tw)
```

This is about 40 flops, 2 log10, 2 sqrt, 1 pow, and one 2D bilinear fetch. To shade the shock-layer falloff, optionally add two more lookups at V·cos45° and V·cos70°.

### 7.3 Calibration of L0 and L1 (ESTIMATE, from my model runs)

The anchors:

- L0 = −12.5: Starship (R_n about 4.5 m) at 100 km and 7.4 km/s gives L ≈ −12.4. Glow onset was reported at about 100 km.
- Starship at Mach 13 (about 55 km) still glows, at B ≈ 0.34, but Shuttle at Mach 10 (50 km) is out, at B = 0.
- L1 = −5.0: Apollo, Venus and Galileo-class conditions should saturate.

The mapping is logarithmic on purpose. The physical span is about 7 decades, so treat B as an exposure-compressed value. If HDR is available, use intensity = 10^(L − L1) instead.

### 7.4 Optional heat numbers for the UI

- q_c from §1.1.
- q_r from §2: Tauber–Sutton for Earth; the Venus relation for CO₂ worlds; zero for H₂–He below 25 km/s; Γ-corrected.

### 7.5 Sanity checks (model output)

Columns: k_SG is the Sutton–Graves constant; T_s is from the staircase model, with Cantera in brackets; B is the plasma brightness from §7.2; hue is the table tint; T_w,eq is from §6 with the cold-wall value in brackets.

| Case | Inputs (V m/s, ρ kg/m³, R_n m) | q_c (W/cm²) | T_s (K) | ε / Δ | B | Hue (lin RGB) | T_w,eq (K) | Verdict |
|---|---|---|---|---|---|---|---|---|
| Shuttle, 70 km | 7,500; 8.28e-5; 1.0 | 68.4 | 6,281 [6,128] | 0.058 / 4.5 cm | 0.42 | Pink (1, .22, .32) | 1,903 | Matches "orange-pink" with the orange hull. Blackout regime, Kn 9e-4 |
| Shuttle, 85 km | 7,500; 8.2e-6; 1.0 | 21.5 | 5,679 | | 0.19 | Pink | 1,454 | Early glow ("blast furnace" about 4 min after entry interface) |
| Starship onset, 100 km | 7,400; 5.6e-7; 4.5 | 2.5 | 5,059 | | 0.01 | Pink, diffuse (Kn 0.03) | 853 | Onset matches the about 100 km observation |
| Starship, Mach 13, about 55 km | 4,300; 5.7e-4; 4.5 | 15.9 | 4,239 | | 0.34 | Pink, fading | 1,349 | Glow persists while the violet fades |
| Shuttle, Mach 10, 50 km | 3,000; 1.03e-3; 1.0 | 15.4 | 3,063 | | 0.00 | | 1,337 | Plasma over |
| Apollo, 60 km | 10,500; 3.10e-4; 4.69 | 168 (plus q_r ≈ 280 after Γ correction) | 10,705 [10,658] | 0.065 / 24 cm | 0.80 | Lavender-white (.71, .70, 1) | 2,398 | Bright, whitening |
| Stardust, 60 km | 12,000; 3.10e-4; 0.23 | 1,130 | 12,271 [about 11,500] | | 0.72 | Blue-white (.62, .68, 1) | 3,800 clamp | Matches "bluish early" |
| Mars, 30 km | 5,500; 1.34e-3 (verified: GRC model gives T = 183 K, p = 47 Pa; https://www.grc.nasa.gov/www/k-12/airplane/atmosmrm.html); 1.0 | 115.9 | 3,564 [3,913] | 0.044 / 3.4 cm | 0.41 | Blue (.21, .44, 1): CO+O / Ångström | 2,115 | Moderate blue glow plus orange-hot hull |
| Mars, 7 km/s | 7,000; 2.0e-4; 0.66 | 114 | 5,607 | | 0.74 | Violet-blue (.36, .43, 1): CN + C₂ + CO | 2,100 | |
| Pioneer Venus, 85.8 km | 10,880; 3.26e-3; 0.363 | 2,315 (rad. 2,449 per paper) | 12,625 [11,212] | 0.072 | 0.95 | Blue-white (.59, .70, 1): C/O atomic about 90% | clamp | Matches "atomic about 90%" |
| Huygens, t = 189 s | 5,126; 2.96e-4; 1.35 | 34.7 (paper about 44) | 5,120 [5,349] | 0.079 / 8.3 cm | 0.86 (0.73 if CN 10× sub-Boltzmann) | Violet (.40, .15, 1): CN | 1,576 | CN-dominated, matching Johnston |
| Galileo, peak, 120 km | 38,617; 5.56e-4; 0.222 | 19,742 (paper about 20–30k total) | 16,318 [15,745] | 0.10 / 1.8 cm | 1.00 | Blue-white (.45, .57, 1): Balmer + continuum | clamp | Saturated |
| Galileo, 190 km | 46,951; 3.16e-5; 0.222 | 8,459 | 15,158 | | 0.83 | Blue-white | clamp | Visible from first contact |
| Jupiter, 15 km/s | 15,000; 1e-4; 1.0 | 231 | 3,309 | | 0.00 | | 2,632 | No plasma below about 20 km/s, matching Cruden |
| Uranus, 25 km/s | 25,000; 1e-4; 0.5 | 1,616 | 9,211 | | 0.59 | Pink-magenta (.93, .29, 1): Balmer | 4,279 → clamp | Balmer onset |
| **2 km/s hop, 30 km** | 2,000; 1.84e-2; 0.5 | 27.3 | 1,921 [1,923] | 0.166 / 6.5 cm | **0.00** | | 1,215 (needs a long burn; lag) | **Nothing**, as expected. Only a faint red nose with sustained flight |
| **2 km/s hop, 50 km** | 2,000; 1.03e-3; 0.5 | 6.5 | 1,918 | | **0.00** | | 923 | **Nothing** |
| **3 km/s, 40 km** | 3,000; 4.0e-3; 0.5 | 43.0 | 3,218 [3,085] | 0.124 / 4.8 cm | **0.00** (L = −12.85, just below L0) | | 1,541 | **Marginal:** no plasma, but a dull-orange nose glow (incandescence) after τ_w |

The Uranus 22 km/s case with a uniform 2.3% CH₄ gives B ≈ 0.5 in green C₂. That is a model consequence of CH₄ in the upper atmosphere, and is **ESTIMATE**. If you want "Uranus is dark below 25 km/s", strip CH₄ above the cloud deck or set η_C₂ to 0.01.

---

## 8. ESTIMATE register (unverified items)

1. Tauber–Sutton **Mars** constants and f(V) (§2.2).
2. Lees distribution formula exact form (§1.3; the numeric cos^1.5 fit is from my evaluation of that form); leeward fraction 0.02.
3. Lennard-Jones parameters for H₂O, CO, SO₂, Kr and Xe; the √M fallback for K.
4. Hybrid Billig/real-gas shock shape; wake x^(1/3) growth; wake τ_w; train gating.
5. All emission η values, the gate forms, the CN/C₂ survival temperatures, the CO₂-group θ (60,000 K) and the CH θ (33,400 K, taken from a 431 nm photon energy of 2.88 eV).
6. Softened render tints; the continuum blend 9,000–16,000 K.
7. Brightness calibration L0 = −12.5 and L1 = −5.0; Kn blur factor 3λ; collision-limited factor.
8. Thermal lag constants; the 3,800 K wall clamp; the visible incandescence mapping.
9. Vapor-cone trigger window.
10. The radiative/convective dominance rule of thumb for Earth (11–12 km/s).
11. b-coefficients for Kr, Xe and Na ionization; T_½ for unknown molecules.

---

## 9. Sources

**Sutton–Graves and convective heating**

- Sutton & Graves, NASA TR R-376 (1971): https://ntrs.nasa.gov/citations/19720003329
- Stoney, NACA review of stagnation heating: https://ntrs.nasa.gov/citations/19980228467
- Chapman constant variants: arXiv:2107.13513 (https://arxiv.org/abs/2107.13513)

**Radiative heating, by world**

- Tauber & Sutton (1991): https://ntrs.nasa.gov/citations/19910048758
- Hayabusa2 SRC entry analysis and observations, including Detra–Kemp–Riddell and Tauber–Sutton tables: arXiv:2611.16291 (https://arxiv.org/abs/2611.16291)
- West & Brandis, Mars radiation correlation (2020): https://ntrs.nasa.gov/citations/20200003079
- Mars Science Laboratory radiation: https://ntrs.nasa.gov/citations/20190001792
- Cruden, Mars EAST radiation: https://ntrs.nasa.gov/citations/20120016001
- Tauber, Palmer & Prabhu, Venus: https://ntrs.nasa.gov/citations/20120001655
- Johnston et al., Huygens/Titan: https://ntrs.nasa.gov/citations/20080008445
- Erb, West & Johnston, Galileo: https://ntrs.nasa.gov/citations/20200003199
- Cruden & Bogdanoff, H₂–He shock radiation: https://ntrs.nasa.gov/citations/20160003113
- Ice-giant entry: https://ntrs.nasa.gov/citations/20170009841 and arXiv:1708.00235

**Flight observations**

- NESC Stardust observation report: https://ntrs.nasa.gov/citations/20090014204
- TFAWS 2025 Briant, NEQAIR vs Starship: https://tfaws.nasa.gov/wp-content/uploads/TFAWS2025-AERO-VI-04_NEQAIR-In-Flight-Concept_Briant.pdf
- Tom Jones interview: https://airandspace.si.edu/air-and-space-quarterly/issue-9/astronaut-jones-interview
- Shuttle TPS: https://ntrs.nasa.gov/citations/19810005656
- Meteor heights: arXiv:1908.01565 and arXiv:2312.00897

**Shock state, shape and wake**

- Huber, NASA TR R-163, equilibrium air shock charts: https://ntrs.nasa.gov/citations/19640014678
- Standoff correlation (Sandia): https://www.osti.gov/biblio/2003391
- Billig correlations as quoted: arXiv:2609.17593 and arXiv:2410.18827
- Lees & Hromas turbulent wake: https://apps.dtic.mil/sti/citations/AD0600632

**Atmospheres**

- US Standard Atmosphere 1976: https://ntrs.nasa.gov/citations/19770003812
- NASA GRC Mars atmosphere model: https://www.grc.nasa.gov/www/k-12/airplane/atmosmrm.html

**Spectroscopy and colour**

- NIST Atomic Spectra Database: https://physics.nist.gov/PhysRefData/ASD/lines_form.html
- NIST Handbook line tables: https://physics.nist.gov/PhysRefData/Handbook/
- NIST Chemistry WebBook diatomic constants (N₂, C₂): see the §5.2 table
- CO Ångström / CO₂⁺ bands: arXiv:2406.14105
- CIE 1931 2° colour-matching functions: http://cvrl.ucl.ac.uk/

**Background**

- Vapor cone: https://en.wikipedia.org/wiki/Vapor_cone

**Tools**

- NASA CEA thermo data: https://github.com/nasa/cea
- Cantera: https://cantera.org

**Scratch reproduction scripts.** These are not part of the mod and lived in a scratch directory (`<scratch>/`) that is not kept:

| Script | Purpose |
|---|---|
| `<scratch>/eq/shock.py` | Cantera equilibrium normal shock |
| `<scratch>/eq/stair_final.py` | Staircase T_s model |
| `<scratch>/eq/epscheck.py` | ε model check |
| `<scratch>/eq/model.py` | Emission, brightness and sanity runs |
| `<scratch>/eq/tints.py` | CIE tints |
| `<scratch>/eq/hotwall.py` | Wall temperature |
