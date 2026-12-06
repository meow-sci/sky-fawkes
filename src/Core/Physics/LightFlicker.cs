namespace SkyFawkes.Physics;

/// <summary>
/// How the light cast by the plasma varies (DESIGN 6, Lights): a multiplier on the level of each of a vehicle's two
/// point lights, from the effect's phase. The glow surges and flickers, and a cabin lit through its windows shows the
/// light more plainly than the glow itself, so a steady light reads as a lamp. The multiplier is a sum of sines: three
/// slow surges carry most of the swing and three faster terms jitter on top (<see cref="LookTuning.LightSurgeShare"/>,
/// <see cref="LookTuning.LightSurgeFrequency"/>, <see cref="LookTuning.LightJitterFrequency"/>). Each term makes a
/// whole number of cycles in the phase's wrap, so the mean over the wrap is exactly 1, the light's level as solved,
/// and there is no step where the phase wraps. Each vehicle and each of its lights has its own phases and slightly
/// different frequencies, from a hash of its seed, the light and the term, so two vehicles do not pulse together. The
/// shock light's terms make an even number of cycles in the wrap and the wake light's an odd number, so a vehicle's
/// two lights share no frequency and are uncorrelated over the wrap. Pure, allocation-free and thread-safe; never
/// throws.
/// </summary>
public static class LightFlicker
{
    /// <summary>The light ahead of the nose, in the shock colour.</summary>
    public const int ShockLight = 0;

    /// <summary>The light at the wake's neck, in the wake colour.</summary>
    public const int WakeLight = 1;

    /// <summary>The deepest flicker <see cref="Factor"/> draws. Deeper, the light would all but go out in the
    /// troughs, which the glow it comes from never does.</summary>
    public const float MaxDepth = 0.9f;

    /// <summary>The phase's wrap (the per-vehicle phase is kept in 0..32768).</summary>
    public const double PhaseCycle = 32768.0;

    /// <summary>How far a vehicle's or a light's frequencies stray from the tuned ones, either way: enough that two
    /// vehicles seldom share a rhythm, little enough that each term stays in its band and clear of its neighbours.</summary>
    private const double FrequencySpread = 0.1;

    private const int SurgeTerms = 3;

    /// <summary>Frequency of each term over its band's middle frequency: the three surges a golden ratio apart, the
    /// three jitter terms a little closer, none a simple multiple of another.</summary>
    private static ReadOnlySpan<double> Ratios => [0.62, 1.0, 1.62, 0.72, 1.0, 1.38];

    /// <summary>Weight of each term within its band; each band's sum to 1, so the band's share is its worst case. The
    /// slower terms are a little larger, as the larger motions of the glow are the slower; no term dominates, since
    /// one that did would read as a regular pulse.</summary>
    private static ReadOnlySpan<double> Weights => [0.38, 0.33, 0.29, 0.38, 0.33, 0.29];

    /// <summary>
    /// The multiplier on a light's level at <paramref name="phase"/>: within 1 ± <paramref name="depth"/> and so never
    /// below 0.1, with a mean of exactly 1 over the phase's wrap; exactly 1 at a depth of 0.
    /// </summary>
    /// <param name="phase">The vehicle's animation phase, body radii of gas travel, 0..<see cref="PhaseCycle"/>; not
    /// finite, it counts as 0.</param>
    /// <param name="seed">The vehicle's seed (the frame's <c>Seed</c>).</param>
    /// <param name="light"><see cref="ShockLight"/> or <see cref="WakeLight"/>; another number gives another rhythm.</param>
    /// <param name="depth">The most the light swings either way (<see cref="Depth"/>), held to 0..<see cref="MaxDepth"/>;
    /// not finite, it is 0.</param>
    public static float Factor(float phase, uint seed, int light, float depth) =>
        Factor(phase, seed, light, depth, LookTuning.LightSurgeShare);

    /// <summary>
    /// <see cref="Factor(float, uint, int, float)"/> with the surges' share of the swing given: a light that should
    /// flicker faster than the whole glow (one at a cabin's window, which shows a small patch of the gas close by)
    /// gives the jitter more.
    /// </summary>
    /// <param name="surgeShare">The surges' share, 0..1 (the jitter has the rest); not finite, it is
    /// <see cref="LookTuning.LightSurgeShare"/>.</param>
    public static float Factor(float phase, uint seed, int light, float depth, float surgeShare)
    {
        float d = float.IsFinite(depth) ? Math.Clamp(depth, 0f, MaxDepth) : 0f;
        if (d == 0f)
        {
            return 1f;
        }

        double wraps = float.IsFinite(phase) ? phase / PhaseCycle : 0.0;
        double share = Math.Clamp(float.IsFinite(surgeShare) ? surgeShare : LookTuning.LightSurgeShare, 0.0, 1.0);
        uint lightSeed = Hash(Hash(seed) ^ ((uint)light * 0x9E3779B9u));
        ReadOnlySpan<double> ratios = Ratios;
        ReadOnlySpan<double> weights = Weights;
        double sum = 0.0;
        for (int i = 0; i < ratios.Length; i++)
        {
            uint h = Hash(lightSeed + (uint)i * 0x85EBCA6Bu);
            bool surge = i < SurgeTerms;
            double frequency = (surge ? LookTuning.LightSurgeFrequency : LookTuning.LightJitterFrequency) * ratios[i]
                * (1.0 + FrequencySpread * ((h >> 16) * (2.0 / 65536.0) - 1.0));
            double cycles = Math.Max(1.0, 2.0 * Math.Round(frequency * PhaseCycle * 0.5) + (light & 1));
            double x = cycles * wraps + (h & 0xFFFFu) * (1.0 / 65536.0);
            x -= Math.Floor(x);
            sum += (surge ? share : 1.0 - share) * weights[i] * Math.Sin(2.0 * Math.PI * x);
        }

        return (float)(1.0 + d * sum);
    }

    /// <summary>
    /// How deep the flicker is at a brightness B: 0 at the onset of the glow, which is a smooth, steady sheet, rising
    /// with the same turbulence as the scroll rate (<see cref="PlasmaLookSolver.ScrollRate"/>, a smoothstep from
    /// <see cref="LookTuning.TurbulenceOnsetBrightness"/> to <see cref="LookTuning.TurbulenceFullBrightness"/>) to
    /// <see cref="LookTuning.LightFlickerDepth"/> once the glow is turbulent.
    /// </summary>
    public static float Depth(float brightness)
    {
        float b = float.IsFinite(brightness) ? Math.Clamp(brightness, 0f, 1f) : 0f;
        float t = Math.Clamp((b - LookTuning.TurbulenceOnsetBrightness)
            / (LookTuning.TurbulenceFullBrightness - LookTuning.TurbulenceOnsetBrightness), 0f, 1f);
        return LookTuning.LightFlickerDepth * (t * t * (3f - 2f * t));
    }

    private static uint Hash(uint x)
    {
        x ^= x >> 16;
        x *= 0x7FEB352Du;
        x ^= x >> 15;
        x *= 0x846CA68Bu;
        x ^= x >> 16;
        return x;
    }
}
