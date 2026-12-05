using System.Text.Json.Serialization;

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
    /// <summary>The most any of the four look multipliers (intensity, trail length, hull glow, debris) can be set
    /// to. <c>PlasmaLookSolver</c> accepts as much.</summary>
    public const float MaxLookMultiplier = 10f;

    public const float MaxIntensity = MaxLookMultiplier;
    public const float MaxTrailLength = MaxLookMultiplier;
    public const float MaxHullGlow = MaxLookMultiplier;
    public const float MaxDebris = MaxLookMultiplier;
    public const float MinPreviewSpeedKms = 0.5f;
    public const float MaxPreviewSpeedKms = 50f;
    public const float MinPreviewDensity = 1e-7f;
    public const float MaxPreviewDensity = 1f;

    public const bool DefaultEnabled = true;
    public const float DefaultIntensity = 1f;
    public const float DefaultTrailLength = 1f;
    public const float DefaultHullGlow = 1f;
    public const float DefaultDebris = 1f;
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

    /// <summary>Clamps every value into range; NaN and infinities fall back to the default, unknown enum
    /// values to their default.</summary>
    public void Validate()
    {
        Intensity = Clamp(Intensity, 0f, MaxIntensity, DefaultIntensity);
        TrailLength = Clamp(TrailLength, 0f, MaxTrailLength, DefaultTrailLength);
        HullGlow = Clamp(HullGlow, 0f, MaxHullGlow, DefaultHullGlow);
        Debris = Clamp(Debris, 0f, MaxDebris, DefaultDebris);
        PreviewSpeedKms = Clamp(PreviewSpeedKms, MinPreviewSpeedKms, MaxPreviewSpeedKms, DefaultPreviewSpeedKms);
        PreviewDensity = Clamp(PreviewDensity, MinPreviewDensity, MaxPreviewDensity, DefaultPreviewDensity);
        if (!Enum.IsDefined(Quality)) Quality = DefaultQuality;
        if (!Enum.IsDefined(PreviewFlow)) PreviewFlow = DefaultPreviewFlow;
        if (string.IsNullOrWhiteSpace(GasBody)) GasBody = null;
        else if (GasBody.Length != GasBody.Trim().Length) GasBody = GasBody.Trim();
    }

    /// <summary>Restores every value, including the session-only preview switch and gas body, to its default.</summary>
    public void ResetToDefaults() => CopyFrom(new SkyFawkesSettings());

    /// <summary>Copies every value, including the session-only preview switch and gas body.</summary>
    public void CopyFrom(SkyFawkesSettings other)
    {
        ArgumentNullException.ThrowIfNull(other);
        Enabled = other.Enabled;
        Intensity = other.Intensity;
        TrailLength = other.TrailLength;
        HullGlow = other.HullGlow;
        Debris = other.Debris;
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
