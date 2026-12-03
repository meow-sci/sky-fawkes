using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using KsaAgent.Commands;

namespace KsaAgent.Imaging;

/// <summary>
/// A small, dependency-free PNG reader and writer for screenshots and their derivatives.
/// </summary>
/// <remarks>
/// The reader accepts 8-bit greyscale, greyscale with alpha, RGB, RGBA and palette images (with tRNS
/// transparency), non-interlaced, with any of the five row filters and image data split over any number of IDAT
/// chunks. Every chunk's CRC is checked. Anything else (16-bit or low bit depths, Adam7 interlacing, unknown
/// critical chunks) is refused with a message that says what the file is. The writer produces 8-bit RGB or RGBA,
/// choosing each row's filter by the usual minimum-sum-of-absolute-differences heuristic.
/// </remarks>
internal static class Png
{
    public const int MaxPixels = 1 << 26;

    private const int IdatChunkSize = 256 * 1024;

    private static readonly byte[] Signature = [137, 80, 78, 71, 13, 10, 26, 10];

    private static readonly uint[] CrcTable = BuildCrcTable();

    /// <summary>Reads a PNG file; failures become an <see cref="AgentException"/> naming the file.</summary>
    public static RgbaImage Load(string path)
    {
        byte[] data;
        try
        {
            data = File.ReadAllBytes(path);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new AgentException(ErrorCodes.NotFound, $"{path} does not exist.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new AgentException(ErrorCodes.Io, $"{path} cannot be read: {error.Message}");
        }

        try
        {
            return Decode(data);
        }
        catch (InvalidDataException error)
        {
            throw new AgentException(ErrorCodes.Image, $"{path}: {error.Message}");
        }
    }

    public static void Save(RgbaImage image, string path)
    {
        string? folder = Path.GetDirectoryName(Path.GetFullPath(path));
        if (folder is not null)
        {
            Directory.CreateDirectory(folder);
        }

        File.WriteAllBytes(path, Encode(image));
    }

    /// <exception cref="InvalidDataException">The data is not a PNG this reader supports; the message says why.</exception>
    public static RgbaImage Decode(byte[] data)
    {
        if (data.Length < Signature.Length || !data.AsSpan(0, Signature.Length).SequenceEqual(Signature))
        {
            throw new InvalidDataException("not a PNG file (the signature is wrong)");
        }

        int width = 0;
        int height = 0;
        int colorType = -1;
        byte[]? palette = null;
        byte[]? transparency = null;
        bool ended = false;
        using var compressed = new MemoryStream();
        int pos = Signature.Length;
        while (pos < data.Length && !ended)
        {
            if (data.Length - pos < 12)
            {
                throw new InvalidDataException("the file ends inside a chunk header");
            }

            uint length = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos));
            if (length > int.MaxValue || data.Length - pos - 12 < length)
            {
                throw new InvalidDataException("the file ends inside a chunk (it is truncated)");
            }

            ReadOnlySpan<byte> typeBytes = data.AsSpan(pos + 4, 4);
            string type = Encoding.ASCII.GetString(typeBytes);
            ReadOnlySpan<byte> body = data.AsSpan(pos + 8, (int)length);
            uint stored = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos + 8 + (int)length));
            if (Crc(data.AsSpan(pos + 4, 4 + (int)length)) != stored)
            {
                throw new InvalidDataException($"the CRC of the '{type}' chunk is wrong (the file is damaged)");
            }

            pos += 12 + (int)length;
            if (colorType < 0 && type != "IHDR")
            {
                throw new InvalidDataException("the first chunk is not IHDR");
            }

            switch (type)
            {
                case "IHDR":
                    (width, height, colorType) = ReadHeader(body);
                    break;
                case "PLTE":
                    if (body.Length % 3 != 0 || body.Length == 0 || body.Length > 768)
                    {
                        throw new InvalidDataException("the palette (PLTE) has a length that is not 3 to 768 bytes in steps of 3");
                    }

                    palette = body.ToArray();
                    break;
                case "tRNS":
                    transparency = body.ToArray();
                    break;
                case "IDAT":
                    compressed.Write(body);
                    break;
                case "IEND":
                    ended = true;
                    break;
                default:
                    if (char.IsAsciiLetterUpper(type[0]))
                    {
                        throw new InvalidDataException($"the file has a critical chunk '{type}' that this reader does not know");
                    }

                    break;
            }
        }

        if (!ended)
        {
            throw new InvalidDataException("the file has no IEND chunk (it is truncated)");
        }

        if (compressed.Length == 0)
        {
            throw new InvalidDataException("the file has no image data (IDAT)");
        }

        if (colorType == 3 && palette is null)
        {
            throw new InvalidDataException("a palette image has no PLTE chunk");
        }

        int channels = colorType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, _ => 4 };
        int stride = width * channels;
        byte[] raw = Inflate(compressed, height * (stride + 1));
        Unfilter(raw, height, stride, channels);
        return ToRgba(raw, width, height, colorType, stride, palette, transparency);
    }

    /// <summary>8-bit RGB, or RGBA when <see cref="RgbaImage.HasAlpha"/> is set.</summary>
    public static byte[] Encode(RgbaImage image)
    {
        int channels = image.HasAlpha ? 4 : 3;
        int stride = image.Width * channels;
        byte[] raw = new byte[image.Height * (stride + 1)];
        byte[] previous = new byte[stride];
        byte[] current = new byte[stride];
        byte[][] candidates = [new byte[stride], new byte[stride], new byte[stride], new byte[stride], new byte[stride]];
        for (int y = 0; y < image.Height; y++)
        {
            int source = image.Offset(0, y);
            if (channels == 4)
            {
                Buffer.BlockCopy(image.Pixels, source, current, 0, stride);
            }
            else
            {
                for (int x = 0; x < image.Width; x++)
                {
                    current[x * 3] = image.Pixels[source + x * 4];
                    current[x * 3 + 1] = image.Pixels[source + x * 4 + 1];
                    current[x * 3 + 2] = image.Pixels[source + x * 4 + 2];
                }
            }

            int best = 0;
            long bestScore = long.MaxValue;
            for (int filter = 0; filter < 5; filter++)
            {
                FilterRow(filter, current, previous, channels, candidates[filter]);
                long score = 0;
                foreach (byte b in candidates[filter])
                {
                    score += Math.Abs((int)(sbyte)b);
                }

                if (score < bestScore)
                {
                    bestScore = score;
                    best = filter;
                }
            }

            int row = y * (stride + 1);
            raw[row] = (byte)best;
            Buffer.BlockCopy(candidates[best], 0, raw, row + 1, stride);
            (previous, current) = (current, previous);
        }

        return Assemble(image.Width, image.Height, image.HasAlpha ? (byte)6 : (byte)2, Deflate(raw));
    }

    /// <summary>A whole PNG from already compressed image data; also used by the checks to build unusual files.</summary>
    internal static byte[] Assemble(int width, int height, byte colorType, byte[] compressed, byte bitDepth = 8, byte interlace = 0, IEnumerable<(string Type, byte[] Data)>? extraChunks = null)
    {
        using var output = new MemoryStream();
        output.Write(Signature);
        byte[] header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = bitDepth;
        header[9] = colorType;
        header[12] = interlace;
        WriteChunk(output, "IHDR", header);
        foreach ((string type, byte[] data) in extraChunks ?? [])
        {
            WriteChunk(output, type, data);
        }

        for (int offset = 0; offset < compressed.Length; offset += IdatChunkSize)
        {
            WriteChunk(output, "IDAT", compressed.AsSpan(offset, Math.Min(IdatChunkSize, compressed.Length - offset)));
        }

        WriteChunk(output, "IEND", []);
        return output.ToArray();
    }

    /// <summary>Applies PNG filter <paramref name="type"/> to one row (0 None, 1 Sub, 2 Up, 3 Average, 4 Paeth).</summary>
    internal static void FilterRow(int type, ReadOnlySpan<byte> row, ReadOnlySpan<byte> previous, int bytesPerPixel, Span<byte> output)
    {
        for (int i = 0; i < row.Length; i++)
        {
            byte left = i >= bytesPerPixel ? row[i - bytesPerPixel] : (byte)0;
            byte up = previous[i];
            byte upLeft = i >= bytesPerPixel ? previous[i - bytesPerPixel] : (byte)0;
            output[i] = type switch
            {
                0 => row[i],
                1 => (byte)(row[i] - left),
                2 => (byte)(row[i] - up),
                3 => (byte)(row[i] - ((left + up) >> 1)),
                _ => (byte)(row[i] - Paeth(left, up, upLeft)),
            };
        }
    }

    internal static byte[] Deflate(byte[] raw)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(raw);
        }

        return output.ToArray();
    }

    internal static uint Crc(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in data)
        {
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return crc ^ 0xFFFFFFFF;
    }

    private static (int Width, int Height, int ColorType) ReadHeader(ReadOnlySpan<byte> body)
    {
        if (body.Length != 13)
        {
            throw new InvalidDataException("the IHDR chunk is not 13 bytes long");
        }

        int width = BinaryPrimitives.ReadInt32BigEndian(body);
        int height = BinaryPrimitives.ReadInt32BigEndian(body[4..]);
        int bitDepth = body[8];
        int colorType = body[9];
        if (width <= 0 || height <= 0 || (long)width * height > MaxPixels)
        {
            throw new InvalidDataException($"the image size {width}x{height} is empty or larger than this reader allows");
        }

        if (colorType is not (0 or 2 or 3 or 4 or 6))
        {
            throw new InvalidDataException($"the colour type {colorType} is not a PNG colour type");
        }

        if (bitDepth != 8)
        {
            throw new InvalidDataException($"only 8-bit samples are supported; this file has {bitDepth}-bit samples");
        }

        if (body[10] != 0 || body[11] != 0)
        {
            throw new InvalidDataException("the compression or filter method is not the standard one (0)");
        }

        if (body[12] != 0)
        {
            throw new InvalidDataException("interlaced (Adam7) PNG files are not supported");
        }

        return (width, height, colorType);
    }

    private static byte[] Inflate(MemoryStream compressed, int expected)
    {
        compressed.Position = 0;
        byte[] raw = new byte[expected];
        try
        {
            using var zlib = new ZLibStream(compressed, CompressionMode.Decompress);
            int read = zlib.ReadAtLeast(raw, expected, throwOnEndOfStream: false);
            if (read < expected)
            {
                throw new InvalidDataException($"the image data is truncated ({read} of {expected} bytes)");
            }
        }
        catch (InvalidDataException error) when (!error.Message.StartsWith("the image data", StringComparison.Ordinal))
        {
            throw new InvalidDataException($"the image data is not valid zlib data: {error.Message}");
        }

        return raw;
    }

    private static void Unfilter(byte[] raw, int height, int stride, int bytesPerPixel)
    {
        for (int y = 0; y < height; y++)
        {
            int start = y * (stride + 1);
            int type = raw[start];
            Span<byte> row = raw.AsSpan(start + 1, stride);
            ReadOnlySpan<byte> previous = y == 0 ? new byte[stride] : raw.AsSpan(start - stride, stride);
            switch (type)
            {
                case 0:
                    break;
                case 1:
                    for (int i = bytesPerPixel; i < stride; i++)
                    {
                        row[i] += row[i - bytesPerPixel];
                    }

                    break;
                case 2:
                    for (int i = 0; i < stride; i++)
                    {
                        row[i] += previous[i];
                    }

                    break;
                case 3:
                    for (int i = 0; i < stride; i++)
                    {
                        int left = i >= bytesPerPixel ? row[i - bytesPerPixel] : 0;
                        row[i] += (byte)((left + previous[i]) >> 1);
                    }

                    break;
                case 4:
                    for (int i = 0; i < stride; i++)
                    {
                        byte left = i >= bytesPerPixel ? row[i - bytesPerPixel] : (byte)0;
                        byte upLeft = i >= bytesPerPixel ? previous[i - bytesPerPixel] : (byte)0;
                        row[i] += Paeth(left, previous[i], upLeft);
                    }

                    break;
                default:
                    throw new InvalidDataException($"row {y} uses the unknown filter type {type}");
            }
        }
    }

    private static RgbaImage ToRgba(byte[] raw, int width, int height, int colorType, int stride, byte[]? palette, byte[]? transparency)
    {
        var image = new RgbaImage(width, height, colorType is 4 or 6 || transparency is not null);
        byte[] pixels = image.Pixels;
        for (int y = 0; y < height; y++)
        {
            int row = y * (stride + 1) + 1;
            for (int x = 0; x < width; x++)
            {
                int o = (y * width + x) * 4;
                switch (colorType)
                {
                    case 0:
                    {
                        byte g = raw[row + x];
                        bool keyed = transparency is { Length: >= 2 } && g == transparency[1] && transparency[0] == 0;
                        (pixels[o], pixels[o + 1], pixels[o + 2], pixels[o + 3]) = (g, g, g, keyed ? (byte)0 : (byte)255);
                        break;
                    }

                    case 2:
                    {
                        int i = row + x * 3;
                        (byte r, byte g, byte b) = (raw[i], raw[i + 1], raw[i + 2]);
                        bool keyed = transparency is { Length: >= 6 } && transparency[0] == 0 && transparency[2] == 0 && transparency[4] == 0 &&
                                     r == transparency[1] && g == transparency[3] && b == transparency[5];
                        (pixels[o], pixels[o + 1], pixels[o + 2], pixels[o + 3]) = (r, g, b, keyed ? (byte)0 : (byte)255);
                        break;
                    }

                    case 3:
                    {
                        int index = raw[row + x];
                        if (index * 3 + 2 >= palette!.Length)
                        {
                            throw new InvalidDataException($"pixel {x},{y} uses palette entry {index}, but the palette has {palette.Length / 3}");
                        }

                        byte alpha = transparency is not null && index < transparency.Length ? transparency[index] : (byte)255;
                        (pixels[o], pixels[o + 1], pixels[o + 2], pixels[o + 3]) = (palette[index * 3], palette[index * 3 + 1], palette[index * 3 + 2], alpha);
                        break;
                    }

                    case 4:
                    {
                        byte g = raw[row + x * 2];
                        (pixels[o], pixels[o + 1], pixels[o + 2], pixels[o + 3]) = (g, g, g, raw[row + x * 2 + 1]);
                        break;
                    }

                    default:
                        Buffer.BlockCopy(raw, row + x * 4, pixels, o, 4);
                        break;
                }
            }
        }

        return image;
    }

    private static byte Paeth(byte a, byte b, byte c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a);
        int pb = Math.Abs(p - b);
        int pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    private static void WriteChunk(Stream output, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(number, (uint)data.Length);
        output.Write(number);
        byte[] typeAndData = new byte[4 + data.Length];
        Encoding.ASCII.GetBytes(type, typeAndData);
        data.CopyTo(typeAndData.AsSpan(4));
        output.Write(typeAndData);
        BinaryPrimitives.WriteUInt32BigEndian(number, Crc(typeAndData));
        output.Write(number);
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            }

            table[n] = c;
        }

        return table;
    }
}
