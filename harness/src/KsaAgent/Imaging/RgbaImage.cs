namespace KsaAgent.Imaging;

/// <summary>An 8-bit RGBA image in memory, row by row from the top, four bytes per pixel.</summary>
internal sealed class RgbaImage
{
    public RgbaImage(int width, int height, bool hasAlpha)
        : this(width, height, new byte[checked(width * height * 4)], hasAlpha)
    {
    }

    public RgbaImage(int width, int height, byte[] pixels, bool hasAlpha)
    {
        if (width <= 0 || height <= 0 || pixels.Length != (long)width * height * 4)
        {
            throw new ArgumentException($"a {width}x{height} RGBA image needs {(long)width * height * 4} bytes, not {pixels.Length}");
        }

        Width = width;
        Height = height;
        Pixels = pixels;
        HasAlpha = hasAlpha;
    }

    public int Width { get; }

    public int Height { get; }

    public byte[] Pixels { get; }

    /// <summary>True when the image carries transparency worth keeping; it is then saved as RGBA, otherwise as RGB.</summary>
    public bool HasAlpha { get; }

    public int Offset(int x, int y) => (y * Width + x) * 4;

    public void Set(int x, int y, byte r, byte g, byte b, byte a = 255)
    {
        int i = Offset(x, y);
        Pixels[i] = r;
        Pixels[i + 1] = g;
        Pixels[i + 2] = b;
        Pixels[i + 3] = a;
    }
}
