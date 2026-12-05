using System.Numerics;
using SkyFawkes.Geometry;
using SkyFawkes.Gpu;

namespace SkyFawkes.Physics;

/// <summary>
/// The look mapping of DESIGN 4.4: entry state, body footprint and look settings to the appearance and geometry
/// half of <see cref="PlasmaFrameParams"/>. Pure, allocation-free and thread-safe; never throws, and every output
/// is finite whatever the input.
/// </summary>
public static class PlasmaLookSolver
{
    /// <summary>
    /// Effective nose radius R_n = R_body * clamp((1.5 * bluntness)^2.4, 0.08, 3) (DESIGN 4.4), with R_body the
    /// footprint's <see cref="FlowFootprint.BodyRadius"/>: a sphere gives its own radius, a blunt heat shield about
    /// 2.4 times its base radius, a pointed nose a small fraction. 0 when the footprint has no valid radius.
    /// </summary>
    public static double NoseRadius(in FlowFootprint footprint)
    {
        double cross = footprint.BodyRadius;
        if (!(cross > 0.0) || !double.IsFinite(cross))
        {
            return 0.0;
        }

        double bluntness = double.IsFinite(footprint.Bluntness) ? Math.Clamp(footprint.Bluntness, 0.0, 1.0) : 0.0;
        double factor = Math.Clamp(Math.Pow(1.5 * bluntness, 2.4), 0.08, 3.0);
        return cross * factor;
    }

    /// <summary>
    /// Fills the appearance and geometric fields of <paramref name="frame"/>: ReferenceRadius, FrontExtent, Standoff,
    /// WakeMajor, WakeMinor, WakeAngle, WakeStation, WakeLength, StreamerLength, TrailCut, ShockRadiance,
    /// WakeRadiance, HullRadiance, Raggedness, StreakContrast, SparkRate and the look multipliers the push builder
    /// applies (TrailBrightness, ShockThickness, SparkBrightness, SparkLength, SparkSize). FlowDirection, Phase,
    /// SheathLayers, WakeTubes, StreamerCount, SparkCount and Seed are left to the caller. At the default settings
    /// every output is exactly what it was before the advanced settings existed.
    /// </summary>
    /// <param name="state">Entry state of this frame.</param>
    /// <param name="atmosphere">Mixture (for the afterglow colour); null uses a white afterglow.</param>
    /// <param name="footprint">Body footprint for the current flow direction.</param>
    /// <param name="stream">Free stream (speed for the wake length, density for the streak contrast).</param>
    /// <param name="wallTemperature">The lagged wall temperature, K: a wall that has not heated yet does not glow.</param>
    /// <param name="settings">User look settings.</param>
    /// <param name="frame">Frame parameters to fill.</param>
    public static PlasmaLook Solve(
        in EntryState state,
        AtmosphereModel atmosphere,
        in FlowFootprint footprint,
        in FreeStream stream,
        double wallTemperature,
        in LookSettings settings,
        ref PlasmaFrameParams frame)
    {
        float intensity = Setting(settings.Intensity, LookSettings.MaxMultiplier);
        float trail = Setting(settings.TrailLength, LookSettings.MaxMultiplier);
        float hullGlow = Setting(settings.HullGlow, LookSettings.MaxMultiplier);
        float saturation = Scale(settings.Saturation, 0f, LookSettings.MaxSaturation);

        float brightness = Unit(state.Brightness);
        float rarefaction = Unit(state.Rarefaction);
        Vector3 tint = ColorMath.MaxNormalize(state.Tint, Vector3.One);

        // Geometry from the footprint.
        // Body size from the frontal area, so fins and wings seen edge-on do not inflate the effect; the wake column
        // is the bounding ellipse of the cross-section shrunk to that area.
        float reference = Length(footprint.BodyRadius);
        float wakeScale = footprint.WakeScale;
        wakeScale = float.IsFinite(wakeScale) ? Math.Clamp(wakeScale, FlowFootprint.MinWakeScale, 1f) : 1f;
        float major = Length(footprint.MajorRadius) * wakeScale;
        float minor = Math.Min(Length(footprint.MinorRadius) * wakeScale, major);
        frame.ReferenceRadius = reference;
        frame.FrontExtent = Length(footprint.FrontExtent);
        frame.WakeMajor = major;
        frame.WakeMinor = minor;
        frame.WakeAngle = float.IsFinite(footprint.MajorAngle) ? Math.Clamp(footprint.MajorAngle, -MathF.PI, MathF.PI) : 0f;
        frame.WakeStation = float.IsFinite(footprint.WakeStation) ? Math.Clamp(footprint.WakeStation, -1.0e5f, 1.0e5f) : 0f;
        frame.Gather = SmoothStep(LookTuning.GatherSprawlScale, LookTuning.GatherCompactScale, wakeScale);
        frame.WakeSlopeMajor = Slope(footprint.WakeSlopeMajor);
        frame.WakeSlopeMinor = Slope(footprint.WakeSlopeMinor);
        frame.WakeRise = float.IsFinite(footprint.WakeRise) ? Math.Clamp(footprint.WakeRise, 0f, 1.0e5f) : 0f;

        // Shock layer.
        bool plasma = brightness > LookTuning.VisibleBrightness && intensity > 0f;
        float radianceScale = plasma ? MathF.Pow(brightness, LookTuning.RadianceExponent) * intensity : 0f;
        // The light keeps the level of the gas's own colour: saturation changes the colour only.
        Vector3 ownShock = tint * (LookTuning.ShockGain * radianceScale);
        Vector3 shock = Saturated(ownShock, saturation);

        float physicalStandoff = (float)Math.Clamp(Finite(state.Standoff), 0.0, 1.0e6);
        float meanFreePath = (float)Math.Clamp(Finite(state.MeanFreePath), 0.0, 1.0e6);
        float standoff = LookTuning.StandoffShock * physicalStandoff + LookTuning.StandoffMeanFreePaths * meanFreePath;
        standoff = MathF.Min(MathF.Max(standoff, LookTuning.StandoffMin * reference), LookTuning.StandoffMax * reference);
        frame.Standoff = standoff;

        // Wake: the shock colour relaxing toward the composition's afterglow plus soot from a hot wall.
        double wall = double.IsFinite(wallTemperature) ? Math.Clamp(wallTemperature, 0.0, 1.0e4) : 0.0;
        Vector3 afterglow = atmosphere is null ? Vector3.One : ColorMath.MaxNormalize(atmosphere.AfterglowTint, Vector3.One);
        float soot = LookTuning.SootStrength * Saturate(
            ((float)wall - LookTuning.SootOnsetTemperature) / (LookTuning.SootFullTemperature - LookTuning.SootOnsetTemperature));
        afterglow = ColorMath.MaxNormalize(afterglow + LookTuning.SootColor * soot, Vector3.One);
        double density = double.IsFinite(stream.Density) && stream.Density > 0.0 ? stream.Density : 1.0e-30;
        float dense = Saturate((float)((Math.Log10(density) + LookTuning.ContrastLogOffset) / LookTuning.ContrastLogRange));
        float afterglowMix = LookTuning.WakeAfterglowMix * Lerp(LookTuning.WakeAfterglowThin, 1f, dense);
        Vector3 wakeTint = ColorMath.MaxNormalize(Vector3.Lerp(tint, afterglow, afterglowMix), Vector3.One);
        Vector3 wake = Saturated(wakeTint * (LookTuning.WakeGain * radianceScale), saturation);

        double speed = double.IsFinite(stream.Speed) ? Math.Max(stream.Speed, 0.0) : 0.0;
        float fast = 1f + LookTuning.WakeFastBoost * Saturate((float)((speed - LookTuning.WakeFastOnset) / LookTuning.WakeFastRange));
        frame.WakeLength = major * (LookTuning.WakeLengthBase + LookTuning.WakeLengthPerBrightness * brightness) * fast * trail;
        // A long hull seen side-on is wide, but the gas behind it closes in over its thickness: the mean of the two.
        float across = MathF.Sqrt(major * minor);
        frame.StreamerLength = across * (LookTuning.StreamerLengthBase + LookTuning.StreamerLengthPerBrightness * brightness) * trail;
        // Above 1 the setting stretches the trail. Below 1 it ends the trail sooner and squeezes nothing: the two
        // lengths above are what is drawn, and the shader lays the look out over the length they have at 1.
        frame.TrailCut = 1f - MathF.Min(trail, 1f);

        // Hull incandescence from the lagged wall temperature.
        float hullLevel = (float)Blackbody.Compress(Blackbody.SceneLuminance(wall)) * hullGlow;
        Vector3 hull = Blackbody.Color(wall) * hullLevel;

        // Streaks.
        frame.StreakContrast = Streaky(
            Lerp(LookTuning.ContrastThin, LookTuning.ContrastDense, dense) * (1f - LookTuning.ContrastRarefactionCut * rarefaction),
            Scale(settings.Streakiness, 0f, LookSettings.MaxStreakiness));
        frame.Raggedness = Lerp(LookTuning.RaggednessContinuum, LookTuning.RaggednessRarefied, rarefaction);

        // Debris streaks take their colours from the shock layer and the wake: without plasma they would add nothing,
        // and they come in with it instead of starting at whatever rate the wall and the air allow.
        frame.SparkRate = plasma
            ? SparkRate(wall, in stream, rarefaction, settings.Debris)
              * SmoothStep(LookTuning.VisibleBrightness, LookTuning.SparkFullBrightness, brightness)
            : 0f;

        frame.ShockRadiance = shock;
        frame.WakeRadiance = wake;
        frame.HullRadiance = hull;

        // What the push builder applies to one draw each.
        frame.TrailBrightness = Scale(settings.TrailBrightness, 0f, LookSettings.MaxMultiplier);
        frame.ShockThickness = Scale(settings.ShockThickness, LookSettings.MinShockThickness, LookSettings.MaxShockThickness);
        frame.SparkBrightness = Scale(settings.SparkBrightness, 0f, LookSettings.MaxMultiplier);
        frame.SparkLength = Scale(settings.SparkLength, 0f, LookSettings.MaxMultiplier);
        frame.SparkSize = Scale(settings.SparkSize, 0f, LookSettings.MaxMultiplier);

        bool visible = plasma || ColorMath.Peak(hull) > LookTuning.VisibleHullRadiance;
        float light = visible
            ? LookTuning.LightGain * ColorMath.Peak(ownShock) * Scale(settings.LightStrength, 0f, LookSettings.MaxMultiplier)
            : 0f;
        float scroll = ScrollRate(brightness) * Scale(settings.FlowSpeed, 0f, LookSettings.MaxFlowSpeed);
        Vector3 lightColor = saturation == 1f ? tint : ColorMath.MaxNormalize(Saturated(tint, saturation), Vector3.One);
        return new PlasmaLook(visible, scroll, lightColor, light);
    }

    /// <summary>
    /// A colour at the same luminance (Rec. 709, as the shaders' SF_LUMA) with its saturation scaled: 0 is grey, 1
    /// the colour itself (returned as it is), above 1 further from grey, every channel held at 0 or more.
    /// </summary>
    public static Vector3 Saturated(Vector3 colour, float saturation)
    {
        if (saturation == 1f) return colour;
        var grey = new Vector3(Vector3.Dot(colour, Luma));
        Vector3 result = Vector3.Max(grey + (colour - grey) * saturation, Vector3.Zero);
        return float.IsFinite(result.X) && float.IsFinite(result.Y) && float.IsFinite(result.Z) ? result : colour;
    }

    /// <summary>
    /// The streak contrast drawn for the air's own <paramref name="contrast"/> (0..1) at a streakiness setting of
    /// 0..2: up to 1 the setting scales it, from 0 (an even glow) to the air's own; above 1 it goes on from there to
    /// full contrast at 2, the pattern with fully dark gaps, which the shaders' contrast of 1 already is.
    /// </summary>
    public static float Streaky(float contrast, float streakiness)
    {
        float own = Saturate(contrast);
        float s = float.IsFinite(streakiness) ? Math.Clamp(streakiness, 0f, LookSettings.MaxStreakiness) : 1f;
        return s <= 1f ? own * s : own + (1f - own) * (s - 1f);
    }

    private static readonly Vector3 Luma = new(0.2126f, 0.7152f, 0.0722f);

    /// <summary>How fast the gas appears to stream past, body radii per second (DESIGN 4.4): calm at onset, turbulent
    /// once the glow is established, a little faster still as it brightens.</summary>
    public static float ScrollRate(float brightness)
    {
        float b = float.IsFinite(brightness) ? Math.Clamp(brightness, 0f, 1f) : 0f;
        float t = Saturate((b - LookTuning.TurbulenceOnsetBrightness)
            / (LookTuning.TurbulenceFullBrightness - LookTuning.TurbulenceOnsetBrightness));
        float turbulence = t * t * (3f - 2f * t);
        return LookTuning.ScrollCalm + LookTuning.ScrollTurbulent * turbulence + LookTuning.ScrollPerBrightness * b;
    }

    /// <summary>
    /// How readily the spark slots shed (DESIGN 4.4), 0..<see cref="LookTuning.MaxSparkRate"/>: 0 on a cold wall and
    /// in rarefied flow, rising with the wall temperature and the dynamic pressure to 1, times the debris setting.
    /// A slot's emitter sheds in a life with a chance of the rate times the square of its heating (capped at 1), so
    /// at 1 the hottest places shed in every life and above 1 cooler ones do too. Every constant is in
    /// <see cref="LookTuning"/>. <see cref="Solve"/> also sets it to 0 while no plasma is drawn, and brings it in
    /// with the brightness up to <see cref="LookTuning.SparkFullBrightness"/>.
    /// </summary>
    /// <param name="wallTemperature">The lagged wall temperature, K.</param>
    /// <param name="stream">Free stream (density and speed give the dynamic pressure).</param>
    /// <param name="rarefaction">Rarefaction of the entry state, 0..1.</param>
    /// <param name="debris">The debris setting, 0..10.</param>
    public static float SparkRate(double wallTemperature, in FreeStream stream, double rarefaction, float debris)
    {
        float wall = double.IsFinite(wallTemperature) ? (float)Math.Clamp(wallTemperature, 0.0, 1.0e4) : 0f;
        double density = double.IsFinite(stream.Density) ? Math.Max(stream.Density, 0.0) : 0.0;
        double speed = double.IsFinite(stream.Speed) ? Math.Max(stream.Speed, 0.0) : 0.0;
        float pressure = (float)Math.Min(0.5 * density * speed * speed, 1.0e9);
        float hot = SmoothStep(LookTuning.SparkWallOnsetTemperature, LookTuning.SparkWallFullTemperature, wall);
        float push = SmoothStep(0f, LookTuning.SparkPressureFull, pressure);
        float continuum = 1f - SmoothStep(LookTuning.SparkRarefactionOnset, LookTuning.SparkRarefactionLimit, Unit(rarefaction));
        float rate = hot * push * continuum * Setting(debris, LookSettings.MaxMultiplier);
        return float.IsFinite(rate) ? Math.Clamp(rate, 0f, LookTuning.MaxSparkRate) : 0f;
    }

    /// <summary>
    /// How many spark slots to draw for a vehicle: the quality's count, times the debris setting above 1, at most
    /// <see cref="SparkEmitters.MaxCount"/> times <see cref="LookTuning.MaxSparkCopies"/>. The renderer draws a
    /// mesh's emitters once for each slot up to their number and repeats the draw with another seed for slots beyond
    /// (<see cref="SparkCopies"/>). At a setting of 1 or less it is the quality's count.
    /// </summary>
    public static int SparkSlots(int qualityCount, float debris)
    {
        if (qualityCount <= 0) return 0;
        float scale = MathF.Max(1f, Setting(debris, LookSettings.MaxMultiplier));
        return (int)MathF.Min(SparkEmitters.MaxCount * LookTuning.MaxSparkCopies, MathF.Ceiling(qualityCount * scale));
    }

    /// <summary>The spark instances drawn for <paramref name="slots"/> slots on a mesh of <paramref name="emitters"/>
    /// emitters: every emitter once per copy of the draw, at most <see cref="LookTuning.MaxSparkCopies"/> copies.</summary>
    public static int SparkInstances(int slots, int emitters) =>
        slots > 0 && emitters > 0 ? Math.Min(slots, emitters * LookTuning.MaxSparkCopies) : 0;

    /// <summary>The seed of copy <paramref name="copy"/> of a vehicle's spark draw (copy 0 is the vehicle's own).</summary>
    public static int SparkCopySeed(int seed, int copy) => (seed + copy * LookTuning.SparkCopySeedStep) & 0xFF;

    private static float SmoothStep(float edge0, float edge1, float x)
    {
        float t = Saturate((x - edge0) / (edge1 - edge0));
        return t * t * (3f - 2f * t);
    }

    private static float Setting(float value, float max) => float.IsFinite(value) ? Math.Clamp(value, 0f, max) : 0f;

    /// <summary>An advanced look setting held to its range; not finite, it is the calibrated 1.</summary>
    private static float Scale(float value, float min, float max) => float.IsFinite(value) ? Math.Clamp(value, min, max) : 1f;

    private static float Unit(double value) => double.IsFinite(value) ? (float)Math.Clamp(value, 0.0, 1.0) : 0f;

    private static float Slope(float value) =>
        float.IsFinite(value) ? Math.Clamp(value, -FlowFootprint.MaxWakeSlope, FlowFootprint.MaxWakeSlope) : 0f;

    private static float Length(float value) => float.IsFinite(value) ? Math.Clamp(value, 0f, 1.0e5f) : 0f;

    private static double Finite(double value) => double.IsFinite(value) ? value : 0.0;

    private static float Saturate(float value) => float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : 0f;

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;
}
