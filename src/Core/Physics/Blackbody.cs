using System.Numerics;

namespace FallingStar.Physics;

/// <summary>Blackbody colour and the hull's visible radiance (entry-physics 6, DESIGN 4.4 "Hull radiance").</summary>
public static class Blackbody
{
    // entry-physics 6 table: CIE 1931 2-degree, linear sRGB, max = 1.
    private static readonly double[] Temperatures = [800, 1000, 1200, 1500, 1800, 2000, 2500, 3000, 4000, 5000, 6500, 8000, 10000, 15000, 20000];

    private static readonly Vector3[] Colors =
    [
        new(1f, 0.000f, 0.020f),
        new(1f, 0.028f, 0.000f),
        new(1f, 0.078f, 0.000f),
        new(1f, 0.150f, 0.000f),
        new(1f, 0.210f, 0.000f),
        new(1f, 0.260f, 0.008f),
        new(1f, 0.370f, 0.070f),
        new(1f, 0.480f, 0.150f),
        new(1f, 0.650f, 0.380f),
        new(1f, 0.790f, 0.630f),
        new(1f, 0.940f, 0.990f),
        new(0.77f, 0.800f, 1.000f),
        new(0.61f, 0.700f, 1.000f),
        new(0.46f, 0.580f, 1.000f),
        new(0.41f, 0.540f, 1.000f),
    ];

    /// <summary>
    /// Blackbody colour at <paramref name="temperature"/> (K): linear sRGB, max-normalised, interpolated linearly in
    /// T between the table rows and held constant outside 800..20000 K. Non-finite input gives the 800 K colour.
    /// </summary>
    public static Vector3 Color(double temperature)
    {
        if (!(temperature > Temperatures[0]))
        {
            return Colors[0];
        }

        int last = Temperatures.Length - 1;
        if (temperature >= Temperatures[last])
        {
            return Colors[last];
        }

        int i = 1;
        while (temperature > Temperatures[i])
        {
            i++;
        }

        float t = (float)((temperature - Temperatures[i - 1]) / (Temperatures[i] - Temperatures[i - 1]));
        return Vector3.Lerp(Colors[i - 1], Colors[i], t);
    }

    /// <summary>
    /// Visible radiance of a hull at <paramref name="temperature"/> in scene units (1 unit about 1e5 cd/m^2), before
    /// compression: A exp(B (1/T_ref - 1/T)) with the constants of <see cref="LookTuning"/> (about 0.06 at 1500 K,
    /// 1.1 at 1800 K, 40 at 2400 K). Zero at or below 0 K and for non-finite input; capped at 5000 K.
    /// </summary>
    public static double SceneLuminance(double temperature)
    {
        if (!(temperature > 0.0) || !double.IsFinite(temperature))
        {
            return 0.0;
        }

        double t = Math.Min(temperature, 5000.0);
        return LookTuning.HullLuminanceScale *
            Math.Exp(LookTuning.HullLuminanceTheta * (1.0 / LookTuning.HullReferenceTemperature - 1.0 / t));
    }

    /// <summary>The DESIGN 4.4 compression of scene luminance: linear up to 1, then 1 + 1.5 log10.</summary>
    public static double Compress(double luminance)
    {
        if (!(luminance > 0.0) || !double.IsFinite(luminance))
        {
            return 0.0;
        }

        return luminance <= 1.0 ? luminance : 1.0 + LookTuning.HullCompression * Math.Log10(luminance);
    }
}
