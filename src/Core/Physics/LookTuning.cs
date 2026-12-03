using System.Numerics;

namespace FallingStar.Physics;

/// <summary>The user's look settings (DESIGN 5.3): intensity 0..3, trail length 0..3, hull glow 0..2.</summary>
public readonly record struct LookSettings(float Intensity, float TrailLength, float HullGlow)
{
    /// <summary>All three at 1.</summary>
    public static LookSettings Default => new(1f, 1f, 1f);
}

/// <summary>
/// The per-vehicle outputs of <see cref="PlasmaLookSolver.Solve"/> that are not part of the push constants.
/// </summary>
/// <param name="Visible">Whether anything (plasma or hull glow) should be drawn.</param>
/// <param name="ScrollRate">Streak scroll rate in body radii per second (the caller integrates it into the phase).</param>
/// <param name="LightColor">Point-light colour: the shock tint, linear, max-normalised.</param>
/// <param name="LightIntensity">Light level: proportional to the shock radiance magnitude, 0 when nothing is
/// visible.</param>
public readonly record struct PlasmaLook(bool Visible, float ScrollRate, Vector3 LightColor, float LightIntensity);

/// <summary>
/// Every tunable constant of the look mapping (DESIGN 4.4) and the brightness calibration (DESIGN 4.3 step 5),
/// in one place. All of them are estimates to be tuned by eye in the game (DESIGN 9).
/// </summary>
public static class LookTuning
{
    // Brightness calibration (entry-physics 7.3).

    /// <summary>L0: log10 of emitting column x emission at the visibility floor (Starship onset near 100 km).</summary>
    public const double BrightnessFloorLog = -12.5;

    /// <summary>L1: the log10 at which brightness saturates (Apollo, Venus and Galileo class).</summary>
    public const double BrightnessCeilingLog = -5.0;

    /// <summary>
    /// x_ref of the trace-carbon factor x_C^3/(x_C^3 + x_ref^3) on the carbon radicals CH, CN and C2, with x_C the
    /// carbon atoms per molecule of mixture. Not in the research: its model was calibrated on compositions without
    /// traces, and with the game's 420 ppm CO2 Earth turns CN-violet (B 0.28 at 100 km) while the 0.1-0.5 % methane
    /// of the gas giants makes them glow at 15 km/s. Trace radicals radiate far below Boltzmann (formation-limited,
    /// quenched; even Titan's CN is about 10x sub-Boltzmann), so traces are switched off smoothly: Earth 4e-5,
    /// Jupiter 2e-3, Saturn 0.03, Titan (5.7 % CH4) 0.98, Mars and Venus 1.
    /// </summary>
    public const double TraceCarbonReference = 0.015;

    // Shock layer.

    /// <summary>
    /// Shock radiance = tint * ShockGain * B^RadianceExponent * intensity. Calibrated by eye against the game's
    /// display transform (it clips each channel near 1.17): a low-orbit return at peak heating (B 0.42) has a core
    /// that just clips and a wake that keeps its hue; a lunar return (B 0.8) is white-hot at the head.
    /// </summary>
    public const float ShockGain = 12f;

    /// <summary>
    /// Exponent of B in the shock and wake radiance (0.76 at B 0.1, 4.2 at B 0.42, 9.2 at B 0.8). Close to linear
    /// because B is already logarithmic in the physical luminosity; at the visibility threshold (B 0.004) the
    /// shock still draws 0.016.
    /// </summary>
    public const float RadianceExponent = 1.2f;

    /// <summary>Standoff = max(StandoffShock * physical standoff + StandoffMeanFreePaths * lambda, StandoffMin * R_ref) ...</summary>
    public const float StandoffShock = 2.5f;

    /// <summary>Mean free paths added to the drawn standoff (rarefied shocks are thick).</summary>
    public const float StandoffMeanFreePaths = 3f;

    /// <summary>Floor of the drawn standoff as a fraction of the reference radius.</summary>
    public const float StandoffMin = 0.07f;

    /// <summary>... capped at StandoffMax * R_ref.</summary>
    public const float StandoffMax = 0.6f;

    /// <summary>Flank length = R_ref * (FlankBase + FlankPerBrightness * B).</summary>
    public const float FlankBase = 1.0f;

    public const float FlankPerBrightness = 1.5f;

    // Wake.

    /// <summary>Wake radiance = mix(tint, afterglow, WakeAfterglowMix) * WakeGain * B^RadianceExponent * intensity.</summary>
    public const float WakeGain = 16f;

    public const float WakeAfterglowMix = 0.55f;

    /// <summary>Softening of the composition's afterglow colour toward white.</summary>
    public const float AfterglowSoftening = 0.2f;

    /// <summary>Colour of the soot / hot-particle term added to the afterglow as the wall heats.</summary>
    public static readonly Vector3 SootColor = new(1.00f, 0.42f, 0.10f);

    /// <summary>Wall temperature (K) where the soot term starts ...</summary>
    public const float SootOnsetTemperature = 1600f;

    /// <summary>... and where it reaches <see cref="SootStrength"/> (relative to the max-normalised afterglow).</summary>
    public const float SootFullTemperature = 3000f;

    public const float SootStrength = 0.35f;

    /// <summary>Wake length = R_major * (WakeLengthBase + WakeLengthPerBrightness * B) * fast boost * trail setting.</summary>
    public const float WakeLengthBase = 6f;

    public const float WakeLengthPerBrightness = 34f;

    /// <summary>Fast boost = 1 + WakeFastBoost * saturate((V - WakeFastOnset) / WakeFastRange).</summary>
    public const float WakeFastBoost = 0.8f;

    public const float WakeFastOnset = 9000f;

    public const float WakeFastRange = 5000f;

    /// <summary>Width of the wake neck relative to the body's cross-section.</summary>
    public const float NeckRatio = 0.55f;

    // Streaks.

    /// <summary>Streak contrast = mix(ContrastThin, ContrastDense, saturate((log10 rho + ContrastLogOffset) /
    /// ContrastLogRange)) * (1 - ContrastRarefactionCut * rarefaction).</summary>
    public const float ContrastThin = 0.45f;

    public const float ContrastDense = 0.9f;

    public const float ContrastLogOffset = 5.5f;

    public const float ContrastLogRange = 2f;

    public const float ContrastRarefactionCut = 0.7f;

    /// <summary>Raggedness = mix(RaggednessContinuum, RaggednessRarefied, rarefaction).</summary>
    public const float RaggednessContinuum = 0.45f;

    public const float RaggednessRarefied = 0.25f;

    /// <summary>Scroll rate = ScrollBase + ScrollPerBrightness * B, body radii per second.</summary>
    public const float ScrollBase = 4f;

    public const float ScrollPerBrightness = 4f;

    // Hull incandescence (scene units: 1 is about 1e5 cd/m^2).

    /// <summary>Hull luminance = HullLuminanceScale * exp(HullLuminanceTheta * (1/HullReferenceTemperature - 1/T_w)).</summary>
    public const double HullLuminanceScale = 6.0;

    public const double HullLuminanceTheta = 25924.0;

    public const double HullReferenceTemperature = 2042.0;

    /// <summary>Above 1 the hull luminance is compressed to 1 + HullCompression * log10(L).</summary>
    public const double HullCompression = 1.5;

    // Visibility and light.

    /// <summary>The plasma is drawn above this brightness ...</summary>
    public const float VisibleBrightness = 0.004f;

    /// <summary>... and the hull above this radiance (peak channel).</summary>
    public const float VisibleHullRadiance = 0.01f;

    /// <summary>Light level per unit of shock radiance magnitude (peak channel); the renderer scales it by the
    /// body's size to get the game's light units.</summary>
    public const float LightGain = 1f;
}
