using System.Text.Json.Serialization;
using SkyFawkes.Physics;

namespace SkyFawkes.Settings;

/// <summary>Detail level of the plasma draws and of the flow-exposure bake.</summary>
public enum PlasmaQuality
{
    Low = 0,
    Medium = 1,
    High = 2,
}

/// <summary>Where the preview's air comes from, relative to the controlled vehicle.</summary>
public enum PreviewFlow
{
    /// <summary>Against the vehicle's real air-relative velocity (nose first while it is nearly at rest).</summary>
    Velocity = 0,

    /// <summary>The vehicle falls tail first (base, -X end, leading).</summary>
    TailFirst = 1,

    /// <summary>The vehicle flies nose first (+X end leading).</summary>
    NoseFirst = 2,

    /// <summary>The vehicle falls belly first (+Z side leading).</summary>
    BellyFirst = 3,
}

/// <summary>Layer, tube, bake, spark and streamer sizes of one <see cref="PlasmaQuality"/>.</summary>
/// <param name="SparkCount">Spark instances drawn per vehicle and view, at most (a mesh has up to 256 emitters).</param>
/// <param name="StreamerCount">Streamer instances drawn per vehicle and view, at most (a mesh has up to 384 roots;
/// with fewer drawn, each is wider).</param>
public readonly record struct QualityProfile(int SheathLayers, int WakeTubes, int BakeResolution, int SparkCount, int StreamerCount)
{
    public static QualityProfile For(PlasmaQuality quality) => quality switch
    {
        PlasmaQuality.Low => new QualityProfile(4, 3, 64, 48, 128),
        PlasmaQuality.High => new QualityProfile(8, 5, 128, 192, 384),
        _ => new QualityProfile(6, 4, 96, 96, 256),
    };
}

/// <summary>
/// User settings (DESIGN 5.3). Plain .NET: no game types. Every property has a default; <see cref="Validate"/>
/// clamps ranges, repairs non-finite values and maps unknown enum values to their defaults.
/// </summary>
public sealed class SkyFawkesSettings
{
    /// <summary>The most any plain look multiplier (intensity, trail length, hull glow, debris, trail brightness,
    /// light strength, spark brightness, length and size) can be set to. <c>PlasmaLookSolver</c> accepts as much.</summary>
    public const float MaxLookMultiplier = LookSettings.MaxMultiplier;

    public const float MaxIntensity = MaxLookMultiplier;
    public const float MaxTrailLength = MaxLookMultiplier;
    public const float MaxHullGlow = MaxLookMultiplier;
    public const float MaxDebris = MaxLookMultiplier;
    public const float MaxSaturation = LookSettings.MaxSaturation;
    public const float MaxTrailBrightness = MaxLookMultiplier;
    public const float MinShockThickness = LookSettings.MinShockThickness;
    public const float MaxShockThickness = LookSettings.MaxShockThickness;
    public const float MaxStreakiness = LookSettings.MaxStreakiness;
    public const float MaxFlowSpeed = LookSettings.MaxFlowSpeed;
    public const float MaxLightStrength = MaxLookMultiplier;
    public const float MaxSparkBrightness = MaxLookMultiplier;
    public const float MaxSparkLength = MaxLookMultiplier;
    public const float MaxSparkSize = MaxLookMultiplier;
    public const float MinPreviewSpeedKms = 0.5f;
    public const float MaxPreviewSpeedKms = 50f;
    public const float MinPreviewDensity = 1e-7f;
    public const float MaxPreviewDensity = 1f;

    public const bool DefaultEnabled = true;
    public const float DefaultIntensity = 1f;
    public const float DefaultTrailLength = 1f;
    public const float DefaultHullGlow = 1f;
    public const float DefaultDebris = 1f;

    /// <summary>The default of every advanced look setting: the calibrated look.</summary>
    public const float DefaultAdvancedLook = 1f;
    public const PlasmaQuality DefaultQuality = PlasmaQuality.Medium;
    public const bool DefaultCastLight = true;
    public const bool DefaultDebugTimings = false;
    public const float DefaultPreviewSpeedKms = 7.5f;
    public const float DefaultPreviewDensity = 1e-4f;
    public const PreviewFlow DefaultPreviewFlow = PreviewFlow.Velocity;

    public bool Enabled { get; set; } = DefaultEnabled;

    /// <summary>Brightness multiplier of the shock layer and wake, 0..10.</summary>
    public float Intensity { get; set; } = DefaultIntensity;

    /// <summary>Wake length multiplier, 0..10.</summary>
    public float TrailLength { get; set; } = DefaultTrailLength;

    /// <summary>Hull incandescence multiplier, 0..10.</summary>
    public float HullGlow { get; set; } = DefaultHullGlow;

    /// <summary>Debris streaks multiplier (how many bits break off a hot hull), 0..10.</summary>
    public float Debris { get; set; } = DefaultDebris;

    // Advanced look (DESIGN 5.3). Each is 1 for the calibrated look.

    /// <summary>Colour saturation of the shock layer, wake and light, 0..3: 0 white at the same luminance, above 1
    /// more vivid than the gas's own colour.</summary>
    public float Saturation { get; set; } = DefaultAdvancedLook;

    /// <summary>Brightness of the wake column and the streamers over the glow at the front, 0..10.</summary>
    public float TrailBrightness { get; set; } = DefaultAdvancedLook;

    /// <summary>How far the shock layer stands off the hull, 0.5..2.</summary>
    public float ShockThickness { get; set; } = DefaultAdvancedLook;

    /// <summary>Streak contrast, 0..2: 0 an even glow, 1 the air's own, 2 full contrast in any air.</summary>
    public float Streakiness { get; set; } = DefaultAdvancedLook;

    /// <summary>How fast the gas streams past, and so every motion of the effect, 0..4 (0 stops it).</summary>
    public float FlowSpeed { get; set; } = DefaultAdvancedLook;

    /// <summary>How strongly the plasma lights the vehicle and its surroundings, 0..10 (with <see cref="CastLight"/>).</summary>
    public float LightStrength { get; set; } = DefaultAdvancedLook;

    /// <summary>Brightness of the debris streaks, 0..10.</summary>
    public float SparkBrightness { get; set; } = DefaultAdvancedLook;

    /// <summary>Length of the debris streaks' tails, 0..10.</summary>
    public float SparkLength { get; set; } = DefaultAdvancedLook;

    /// <summary>Width of the debris streaks, 0..10 (never thinner than about a pixel).</summary>
    public float SparkSize { get; set; } = DefaultAdvancedLook;

    public PlasmaQuality Quality { get; set; } = DefaultQuality;

    /// <summary>Adds a point light per glowing vehicle.</summary>
    public bool CastLight { get; set; } = DefaultCastLight;

    /// <summary>Measures the frame hook and shows its cost in the settings window.</summary>
    public bool DebugTimings { get; set; } = DefaultDebugTimings;

    /// <summary>Forces an entry on the controlled vehicle. Session only: never written to disk.</summary>
    [JsonIgnore]
    public bool PreviewEnabled { get; set; }

    /// <summary>Preview air speed, km/s (0.5..50).</summary>
    public float PreviewSpeedKms { get; set; } = DefaultPreviewSpeedKms;

    /// <summary>Preview free-stream density, kg/m³ (1e-7..1).</summary>
    public float PreviewDensity { get; set; } = DefaultPreviewDensity;

    public PreviewFlow PreviewFlow { get; set; } = DefaultPreviewFlow;

    /// <summary>A diagnostic: the id of the body whose atmosphere gives every effect its gas (composition, colour,
    /// heating constant) in place of the body each vehicle flies through; the flight itself (speed, density,
    /// temperature) stays the vehicle's own. Null for each vehicle's own body. Session only: never written to
    /// disk.</summary>
    [JsonIgnore]
    public string? GasBody { get; set; }

    /// <summary>The layer, tube, bake and spark sizes of the current quality.</summary>
    [JsonIgnore]
    public QualityProfile QualityProfile => QualityProfile.For(Quality);

    /// <summary>The look values, as the look solver takes them.</summary>
    [JsonIgnore]
    public LookSettings Look => new(Intensity, TrailLength, HullGlow, Debris, Saturation, TrailBrightness, ShockThickness,
        Streakiness, FlowSpeed, LightStrength, SparkBrightness, SparkLength, SparkSize);

    /// <summary>True when every advanced look setting is at its default.</summary>
    [JsonIgnore]
    public bool AdvancedLookIsDefault =>
        Same(Saturation, DefaultAdvancedLook) && Same(TrailBrightness, DefaultAdvancedLook) && Same(ShockThickness, DefaultAdvancedLook)
        && Same(Streakiness, DefaultAdvancedLook) && Same(FlowSpeed, DefaultAdvancedLook) && Same(LightStrength, DefaultAdvancedLook)
        && Same(SparkBrightness, DefaultAdvancedLook) && Same(SparkLength, DefaultAdvancedLook) && Same(SparkSize, DefaultAdvancedLook);

    /// <summary>Clamps every value into range; NaN and infinities fall back to the default, unknown enum
    /// values to their default.</summary>
    public void Validate()
    {
        Intensity = Clamp(Intensity, 0f, MaxIntensity, DefaultIntensity);
        TrailLength = Clamp(TrailLength, 0f, MaxTrailLength, DefaultTrailLength);
        HullGlow = Clamp(HullGlow, 0f, MaxHullGlow, DefaultHullGlow);
        Debris = Clamp(Debris, 0f, MaxDebris, DefaultDebris);
        Saturation = Clamp(Saturation, 0f, MaxSaturation, DefaultAdvancedLook);
        TrailBrightness = Clamp(TrailBrightness, 0f, MaxTrailBrightness, DefaultAdvancedLook);
        ShockThickness = Clamp(ShockThickness, MinShockThickness, MaxShockThickness, DefaultAdvancedLook);
        Streakiness = Clamp(Streakiness, 0f, MaxStreakiness, DefaultAdvancedLook);
        FlowSpeed = Clamp(FlowSpeed, 0f, MaxFlowSpeed, DefaultAdvancedLook);
        LightStrength = Clamp(LightStrength, 0f, MaxLightStrength, DefaultAdvancedLook);
        SparkBrightness = Clamp(SparkBrightness, 0f, MaxSparkBrightness, DefaultAdvancedLook);
        SparkLength = Clamp(SparkLength, 0f, MaxSparkLength, DefaultAdvancedLook);
        SparkSize = Clamp(SparkSize, 0f, MaxSparkSize, DefaultAdvancedLook);
        PreviewSpeedKms = Clamp(PreviewSpeedKms, MinPreviewSpeedKms, MaxPreviewSpeedKms, DefaultPreviewSpeedKms);
        PreviewDensity = Clamp(PreviewDensity, MinPreviewDensity, MaxPreviewDensity, DefaultPreviewDensity);
        if (!Enum.IsDefined(Quality)) Quality = DefaultQuality;
        if (!Enum.IsDefined(PreviewFlow)) PreviewFlow = DefaultPreviewFlow;
        if (string.IsNullOrWhiteSpace(GasBody)) GasBody = null;
        else if (GasBody.Length != GasBody.Trim().Length) GasBody = GasBody.Trim();
    }

    /// <summary>Restores every value, including the session-only preview switch and gas body, to its default.</summary>
    public void ResetToDefaults() => CopyFrom(new SkyFawkesSettings());

    /// <summary>Restores the advanced look settings, and nothing else, to the calibrated look.</summary>
    public void ResetAdvancedLook()
    {
        Saturation = DefaultAdvancedLook;
        TrailBrightness = DefaultAdvancedLook;
        ShockThickness = DefaultAdvancedLook;
        Streakiness = DefaultAdvancedLook;
        FlowSpeed = DefaultAdvancedLook;
        LightStrength = DefaultAdvancedLook;
        SparkBrightness = DefaultAdvancedLook;
        SparkLength = DefaultAdvancedLook;
        SparkSize = DefaultAdvancedLook;
    }

    /// <summary>Copies every value, including the session-only preview switch and gas body.</summary>
    public void CopyFrom(SkyFawkesSettings other)
    {
        ArgumentNullException.ThrowIfNull(other);
        Enabled = other.Enabled;
        Intensity = other.Intensity;
        TrailLength = other.TrailLength;
        HullGlow = other.HullGlow;
        Debris = other.Debris;
        Saturation = other.Saturation;
        TrailBrightness = other.TrailBrightness;
        ShockThickness = other.ShockThickness;
        Streakiness = other.Streakiness;
        FlowSpeed = other.FlowSpeed;
        LightStrength = other.LightStrength;
        SparkBrightness = other.SparkBrightness;
        SparkLength = other.SparkLength;
        SparkSize = other.SparkSize;
        Quality = other.Quality;
        CastLight = other.CastLight;
        DebugTimings = other.DebugTimings;
        PreviewEnabled = other.PreviewEnabled;
        PreviewSpeedKms = other.PreviewSpeedKms;
        PreviewDensity = other.PreviewDensity;
        PreviewFlow = other.PreviewFlow;
        GasBody = other.GasBody;
    }

    public SkyFawkesSettings Clone()
    {
        var copy = new SkyFawkesSettings();
        copy.CopyFrom(this);
        return copy;
    }

    /// <summary>True when every value that is written to disk is equal (bitwise for floats). Allocation free.</summary>
    public bool PersistedEquals(SkyFawkesSettings other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Enabled == other.Enabled
            && Same(Intensity, other.Intensity)
            && Same(TrailLength, other.TrailLength)
            && Same(HullGlow, other.HullGlow)
            && Same(Debris, other.Debris)
            && Same(Saturation, other.Saturation)
            && Same(TrailBrightness, other.TrailBrightness)
            && Same(ShockThickness, other.ShockThickness)
            && Same(Streakiness, other.Streakiness)
            && Same(FlowSpeed, other.FlowSpeed)
            && Same(LightStrength, other.LightStrength)
            && Same(SparkBrightness, other.SparkBrightness)
            && Same(SparkLength, other.SparkLength)
            && Same(SparkSize, other.SparkSize)
            && Quality == other.Quality
            && CastLight == other.CastLight
            && DebugTimings == other.DebugTimings
            && Same(PreviewSpeedKms, other.PreviewSpeedKms)
            && Same(PreviewDensity, other.PreviewDensity)
            && PreviewFlow == other.PreviewFlow;
    }

    private static bool Same(float a, float b) => BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);

    private static float Clamp(float value, float min, float max, float fallback) =>
        float.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
}
