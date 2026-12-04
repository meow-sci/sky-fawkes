using System.Numerics;

namespace SkyFawkes.Gpu;

/// <summary>Bit packing shared with the shader (<c>sfUnpackColor</c> and <c>sfTune*</c> in PlasmaCore.glsl).</summary>
public static class PlasmaPacking
{
    /// <summary>Largest radiance a packed colour can hold per channel.</summary>
    public const float MaxRadiance = 65408f;

    /// <summary>Largest value of the 4-bit layer field: shell count + 1.</summary>
    public const int MaxLayers = 15;

    /// <summary>Largest value of the 8-bit field that holds the share of the trail cut off.</summary>
    public const int TrailCutMax = 255;

    private const int MantissaBits = 9;
    private const int MantissaMax = (1 << MantissaBits) - 1;
    private const int ExponentBias = 15;
    private const int ExponentMax = 31;

    /// <summary>
    /// Packs a linear HDR colour into 32 bits: three 9-bit mantissas sharing one 5-bit exponent, so that
    /// <c>channel = mantissa * 2^(exponent - 24)</c>. Negative and non-finite channels become 0.
    /// </summary>
    public static uint PackRadiance(Vector3 rgb)
    {
        float r = Sanitize(rgb.X);
        float g = Sanitize(rgb.Y);
        float b = Sanitize(rgb.Z);
        float peak = MathF.Max(r, MathF.Max(g, b));
        if (peak <= 0f)
        {
            return 0u;
        }

        int exponent = Math.Max(-ExponentBias - 1, (int)MathF.Floor(MathF.Log2(peak))) + 1 + ExponentBias;
        exponent = Math.Clamp(exponent, 0, ExponentMax);
        double scale = Math.ScaleB(1.0, exponent - ExponentBias - MantissaBits);
        if ((int)Math.Round(peak / scale) > MantissaMax && exponent < ExponentMax)
        {
            exponent++;
            scale *= 2.0;
        }

        uint mr = Mantissa(r, scale);
        uint mg = Mantissa(g, scale);
        uint mb = Mantissa(b, scale);
        return ((uint)exponent << 27) | (mb << 18) | (mg << 9) | mr;
    }

    /// <summary>
    /// True when a packed colour is black: its three mantissas are 0, so the shader unpacks exactly (0, 0, 0)
    /// whatever the exponent. A draw whose every term is multiplied by such a colour adds nothing and need not be
    /// made (the wake column and the streamers when the wake radiance is black, the sheath's shells when the
    /// shock radiance is).
    /// </summary>
    public static bool IsBlack(uint packed) => (packed & ((1u << (3 * MantissaBits)) - 1u)) == 0u;

    /// <summary>Inverse of <see cref="PackRadiance"/>, as the shader computes it.</summary>
    public static Vector3 UnpackRadiance(uint packed)
    {
        float scale = MathF.ScaleB(1f, (int)(packed >> 27) - ExponentBias - MantissaBits);
        return new Vector3(packed & MantissaMax, (packed >> 9) & MantissaMax, (packed >> 18) & MantissaMax) * scale;
    }

    /// <summary>
    /// Packs the tuning bits. <paramref name="layers"/> is the shell count + 1 (the sheath's skin layer counts as
    /// the extra one), 2..15. <paramref name="raggedness"/>, <paramref name="contrast"/> and
    /// <paramref name="trailCut"/> (the share of the trail cut off, see <see cref="PlasmaFrameParams.TrailCut"/>) are
    /// 0..1 and <paramref name="seed"/> is 0..255. A field left at 0 means a trail of full length.
    /// </summary>
    public static uint PackTune(int layers, float raggedness, float contrast, float trailCut, int seed)
    {
        uint l = (uint)Math.Clamp(layers, 2, MaxLayers);
        uint r = Quantize(raggedness * 63f, 63);
        uint c = Quantize(contrast * 63f, 63);
        uint t = Quantize(trailCut * TrailCutMax, TrailCutMax);
        uint s = (uint)(seed & 255);
        return (s << 24) | (t << 16) | (c << 10) | (r << 4) | l;
    }

    /// <summary>Inverse of <see cref="PackTune"/>, as the shader computes it.</summary>
    public static (int Layers, float Raggedness, float Contrast, float TrailCut, int Seed) UnpackTune(uint packed)
    {
        return (
            (int)(packed & 15u),
            ((packed >> 4) & 63u) / 63f,
            ((packed >> 10) & 63u) / 63f,
            ((packed >> 16) & 255u) / (float)TrailCutMax,
            (int)(packed >> 24));
    }

    private static float Sanitize(float value)
    {
        return float.IsFinite(value) ? Math.Clamp(value, 0f, MaxRadiance) : 0f;
    }

    private static uint Mantissa(float value, double scale)
    {
        return (uint)Math.Clamp((int)Math.Round(value / scale), 0, MantissaMax);
    }

    /// <summary>Largest slope <see cref="PackWakeLeave"/> holds.</summary>
    public const float WakeSlopeMax = 4f;

    /// <summary>Largest rise <see cref="PackWakeLeave"/> holds, in major semi-axes.</summary>
    public const float WakeRiseMax = 8f;

    private const int SlopeLevel = 511;
    private const int RiseSteps = 4095;

    /// <summary>
    /// Packs where the wake leaves the body, for the wake draw (it takes the place of the hull colour, which the
    /// wake does not use): bits 0-9 and 10-19 the slopes along the major and minor axis, 511 being level and one
    /// step <see cref="WakeSlopeMax"/> / 511; bits 20-31 the rise in major semi-axes, one step
    /// <see cref="WakeRiseMax"/> / 4095.
    /// </summary>
    public static uint PackWakeLeave(float slopeMajor, float slopeMinor, float riseInMajors)
    {
        uint rise = Quantize(riseInMajors * (RiseSteps / WakeRiseMax), RiseSteps);
        return (rise << 20) | (SlopeBits(slopeMinor) << 10) | SlopeBits(slopeMajor);
    }

    /// <summary>Inverse of <see cref="PackWakeLeave"/>, as the shader computes it.</summary>
    public static (float SlopeMajor, float SlopeMinor, float RiseInMajors) UnpackWakeLeave(uint packed)
    {
        return (
            ((int)(packed & 1023u) - SlopeLevel) * (WakeSlopeMax / SlopeLevel),
            ((int)((packed >> 10) & 1023u) - SlopeLevel) * (WakeSlopeMax / SlopeLevel),
            (packed >> 20) * (WakeRiseMax / RiseSteps));
    }

    private static uint SlopeBits(float slope)
    {
        if (!float.IsFinite(slope)) return SlopeLevel;
        float steps = MathF.Round(Math.Clamp(slope, -WakeSlopeMax, WakeSlopeMax) * (SlopeLevel / WakeSlopeMax));
        return (uint)(SlopeLevel + (int)steps);
    }

    private static uint Quantize(float value, int max)
    {
        return float.IsFinite(value) ? (uint)Math.Clamp((int)MathF.Round(value), 0, max) : 0u;
    }
}
