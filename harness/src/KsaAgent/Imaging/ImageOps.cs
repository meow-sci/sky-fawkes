using System.Text.Json.Nodes;
using KsaAgent.Commands;

namespace KsaAgent.Imaging;

/// <summary>Image measurements and transformations for screenshots: statistics, differences, cropping and downscaling.</summary>
internal static class ImageOps
{
    /// <summary>sRGB byte to linear light.</summary>
    private static readonly float[] ToLinear = BuildToLinear();

    /// <summary>Linear light, quantised to 16 bits, to the nearest sRGB byte.</summary>
    private static readonly byte[] ToSrgb = BuildToSrgb();

    /// <summary>The size that fits <paramref name="maxWidth"/> with the same aspect ratio (never larger than the image).</summary>
    public static (int Width, int Height) FitWidth(int width, int height, int maxWidth)
    {
        if (maxWidth <= 0 || width <= maxWidth)
        {
            return (width, height);
        }

        return (maxWidth, Math.Max(1, (int)Math.Round((double)height * maxWidth / width)));
    }

    /// <summary>
    /// Shrinks the image to <paramref name="width"/> x <paramref name="height"/> with a box filter: each output pixel
    /// is the area-weighted average of the source pixels it covers, at any ratio. Colours are averaged in linear
    /// light (decoded from and re-encoded to sRGB), so fine bright detail keeps its brightness; alpha is averaged
    /// as it is.
    /// </summary>
    public static RgbaImage Downscale(RgbaImage source, int width, int height)
    {
        if (width > source.Width || height > source.Height || width <= 0 || height <= 0)
        {
            throw new ArgumentException($"cannot shrink a {source.Width}x{source.Height} image to {width}x{height}");
        }

        (int Index, float Weight)[][] columns = Weights(source.Width, width);
        (int Index, float Weight)[][] rows = Weights(source.Height, height);
        float[] horizontal = new float[source.Height * width * 4];
        byte[] pixels = source.Pixels;
        for (int y = 0; y < source.Height; y++)
        {
            int rowStart = y * source.Width * 4;
            for (int x = 0; x < width; x++)
            {
                float r = 0, g = 0, b = 0, a = 0;
                foreach ((int index, float weight) in columns[x])
                {
                    int i = rowStart + index * 4;
                    r += ToLinear[pixels[i]] * weight;
                    g += ToLinear[pixels[i + 1]] * weight;
                    b += ToLinear[pixels[i + 2]] * weight;
                    a += pixels[i + 3] * weight;
                }

                int o = (y * width + x) * 4;
                (horizontal[o], horizontal[o + 1], horizontal[o + 2], horizontal[o + 3]) = (r, g, b, a);
            }
        }

        var result = new RgbaImage(width, height, source.HasAlpha);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                float r = 0, g = 0, b = 0, a = 0;
                foreach ((int index, float weight) in rows[y])
                {
                    int i = (index * width + x) * 4;
                    r += horizontal[i] * weight;
                    g += horizontal[i + 1] * weight;
                    b += horizontal[i + 2] * weight;
                    a += horizontal[i + 3] * weight;
                }

                result.Set(x, y, Encode(r), Encode(g), Encode(b), (byte)Math.Clamp(MathF.Round(a), 0, 255));
            }
        }

        return result;
    }

    /// <summary>Shrinks to <paramref name="maxWidth"/> when wider; otherwise returns the image itself.</summary>
    public static RgbaImage FitToWidth(RgbaImage image, int maxWidth)
    {
        (int width, int height) = FitWidth(image.Width, image.Height, maxWidth);
        return width == image.Width && height == image.Height ? image : Downscale(image, width, height);
    }

    public static RgbaImage Crop(RgbaImage image, int x, int y, int width, int height)
    {
        if (x < 0 || y < 0 || width <= 0 || height <= 0 || x + width > image.Width || y + height > image.Height)
        {
            throw new AgentException(ErrorCodes.Usage,
                $"The rectangle {x},{y},{width},{height} is not inside the {image.Width}x{image.Height} image.");
        }

        var result = new RgbaImage(width, height, image.HasAlpha);
        for (int row = 0; row < height; row++)
        {
            Buffer.BlockCopy(image.Pixels, image.Offset(x, y + row), result.Pixels, result.Offset(0, row), width * 4);
        }

        return result;
    }

    /// <summary>
    /// Brightness statistics. Luma is Rec. 709 (0.2126 R + 0.7152 G + 0.0722 B) on the stored 8-bit values, 0 to
    /// 255; "bright" is luma above 200 and "dark" below 16, which separate a rendered scene from a black or blown-out
    /// frame.
    /// </summary>
    public static JsonObject Stats(RgbaImage image)
    {
        long count = (long)image.Width * image.Height;
        double[] sum = new double[4];
        double[] min = [255, 255, 255, 255];
        double[] max = new double[4];
        double alphaSum = 0;
        long bright = 0;
        long dark = 0;
        byte[] p = image.Pixels;
        for (long i = 0; i < count * 4; i += 4)
        {
            double luma = 0.2126 * p[i] + 0.7152 * p[i + 1] + 0.0722 * p[i + 2];
            Span<double> values = [p[i], p[i + 1], p[i + 2], luma];
            for (int c = 0; c < 4; c++)
            {
                sum[c] += values[c];
                min[c] = Math.Min(min[c], values[c]);
                max[c] = Math.Max(max[c], values[c]);
            }

            alphaSum += p[i + 3];
            bright += luma > 200 ? 1 : 0;
            dark += luma < 16 ? 1 : 0;
        }

        JsonObject Channels(Func<int, double> pick) => new()
        {
            ["r"] = Round(pick(0)),
            ["g"] = Round(pick(1)),
            ["b"] = Round(pick(2)),
            ["luma"] = Round(pick(3)),
        };

        var stats = new JsonObject
        {
            ["width"] = image.Width,
            ["height"] = image.Height,
            ["hasAlpha"] = image.HasAlpha,
            ["mean"] = Channels(c => sum[c] / count),
            ["min"] = Channels(c => min[c]),
            ["max"] = Channels(c => max[c]),
            ["brightFraction"] = Round((double)bright / count, 5),
            ["darkFraction"] = Round((double)dark / count, 5),
        };
        if (image.HasAlpha)
        {
            stats["meanAlpha"] = Round(alphaSum / count);
        }

        return stats;
    }

    /// <summary>
    /// Compares two images of the same size. A pixel counts as changed when any colour channel differs by more
    /// than <paramref name="threshold"/>. The picture shows image A darkened and grey, with changed pixels in
    /// bright red, so a person sees at once where something moved.
    /// </summary>
    public static (JsonObject Stats, RgbaImage Picture) Diff(RgbaImage a, RgbaImage b, int threshold)
    {
        if (a.Width != b.Width || a.Height != b.Height)
        {
            throw new AgentException(ErrorCodes.Image, $"The images have different sizes: {a.Width}x{a.Height} and {b.Width}x{b.Height}.");
        }

        long count = (long)a.Width * a.Height;
        double[] sum = new double[3];
        long changed = 0;
        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
        var picture = new RgbaImage(a.Width, a.Height, false);
        for (int y = 0; y < a.Height; y++)
        {
            for (int x = 0; x < a.Width; x++)
            {
                int i = a.Offset(x, y);
                int dr = Math.Abs(a.Pixels[i] - b.Pixels[i]);
                int dg = Math.Abs(a.Pixels[i + 1] - b.Pixels[i + 1]);
                int db = Math.Abs(a.Pixels[i + 2] - b.Pixels[i + 2]);
                sum[0] += dr;
                sum[1] += dg;
                sum[2] += db;
                if (Math.Max(dr, Math.Max(dg, db)) > threshold)
                {
                    changed++;
                    (minX, minY, maxX, maxY) = (Math.Min(minX, x), Math.Min(minY, y), Math.Max(maxX, x), Math.Max(maxY, y));
                    picture.Set(x, y, 255, 48, 48);
                }
                else
                {
                    byte grey = (byte)Math.Round(0.35 * (0.2126 * a.Pixels[i] + 0.7152 * a.Pixels[i + 1] + 0.0722 * a.Pixels[i + 2]));
                    picture.Set(x, y, grey, grey, grey);
                }
            }
        }

        var stats = new JsonObject
        {
            ["width"] = a.Width,
            ["height"] = a.Height,
            ["threshold"] = threshold,
            ["meanAbsDiff"] = new JsonObject
            {
                ["r"] = Round(sum[0] / count),
                ["g"] = Round(sum[1] / count),
                ["b"] = Round(sum[2] / count),
                ["overall"] = Round((sum[0] + sum[1] + sum[2]) / (3.0 * count)),
            },
            ["changedPixels"] = changed,
            ["changedFraction"] = Round((double)changed / count, 6),
            ["bbox"] = changed == 0 ? null : new JsonObject { ["x"] = minX, ["y"] = minY, ["width"] = maxX - minX + 1, ["height"] = maxY - minY + 1 },
        };
        return (stats, picture);
    }

    /// <summary>The sRGB byte for a linear value, through the 16-bit table.</summary>
    public static byte Encode(float linear) => ToSrgb[(int)(Math.Clamp(linear, 0f, 1f) * 65535f + 0.5f)];

    public static float Decode(byte srgb) => ToLinear[srgb];

    /// <summary>For each output index, the source indices it covers and the share of each (shares add up to 1).</summary>
    private static (int Index, float Weight)[][] Weights(int sourceSize, int targetSize)
    {
        double scale = (double)sourceSize / targetSize;
        var result = new (int, float)[targetSize][];
        for (int t = 0; t < targetSize; t++)
        {
            double start = t * scale;
            double end = Math.Min(sourceSize, (t + 1) * scale);
            var weights = new List<(int, float)>();
            for (int s = (int)Math.Floor(start); s < Math.Ceiling(end - 1e-9); s++)
            {
                double covered = Math.Min(end, s + 1) - Math.Max(start, s);
                if (covered > 1e-9)
                {
                    weights.Add((s, (float)(covered / scale)));
                }
            }

            result[t] = [.. weights];
        }

        return result;
    }

    private static float[] BuildToLinear()
    {
        var table = new float[256];
        for (int i = 0; i < 256; i++)
        {
            double c = i / 255.0;
            table[i] = (float)(c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4));
        }

        return table;
    }

    private static byte[] BuildToSrgb()
    {
        var table = new byte[65536];
        for (int i = 0; i < table.Length; i++)
        {
            double l = i / 65535.0;
            double s = l <= 0.0031308 ? l * 12.92 : 1.055 * Math.Pow(l, 1 / 2.4) - 0.055;
            table[i] = (byte)Math.Clamp(Math.Round(s * 255.0), 0, 255);
        }

        return table;
    }

    private static double Round(double value, int digits = 3) => Math.Round(value, digits);
}
