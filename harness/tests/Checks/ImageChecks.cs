using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using KsaAgent.Commands;
using KsaAgent.Imaging;

namespace KsaAgent.Checks;

/// <summary>The PNG decoder and encoder, downscaling, statistics, differences and cropping.</summary>
public static class ImageChecks
{
    public static void Run(CheckRunner checks)
    {
        RoundTrips(checks);
        Decoding(checks);
        Rejections(checks);
        Scaling(checks);
        Measuring(checks);
        Commands(checks);
    }

    private static RgbaImage Noise(int width, int height, bool alpha, int seed)
    {
        var random = new Random(seed);
        var image = new RgbaImage(width, height, alpha);
        random.NextBytes(image.Pixels);
        if (!alpha)
        {
            for (int i = 3; i < image.Pixels.Length; i += 4)
            {
                image.Pixels[i] = 255;
            }
        }

        // Smooth areas too, so every filter type is useful somewhere.
        for (int y = 0; y < height / 2; y++)
        {
            for (int x = 0; x < width; x++)
            {
                image.Set(x, y, (byte)x, (byte)(x + y), (byte)(2 * y), alpha ? (byte)(x * 3) : (byte)255);
            }
        }

        return image;
    }

    private static void RoundTrips(CheckRunner checks)
    {
        checks.Group("png: round trips");
        RgbaImage rgb = Noise(37, 23, false, 1);
        RgbaImage rgbBack = Png.Decode(Png.Encode(rgb));
        checks.Check(rgbBack.Width == 37 && rgbBack.Height == 23 && !rgbBack.HasAlpha && rgbBack.Pixels.AsSpan().SequenceEqual(rgb.Pixels), "RGB encodes and decodes to the same pixels");
        RgbaImage rgba = Noise(64, 31, true, 2);
        RgbaImage rgbaBack = Png.Decode(Png.Encode(rgba));
        checks.Check(rgbaBack.HasAlpha && rgbaBack.Pixels.AsSpan().SequenceEqual(rgba.Pixels), "RGBA encodes and decodes to the same pixels");
        RgbaImage one = new(1, 1, false);
        one.Set(0, 0, 9, 8, 7);
        checks.Check(Png.Decode(Png.Encode(one)).Pixels.AsSpan().SequenceEqual(one.Pixels), "a 1x1 image round-trips");
        byte[] encoded = Png.Encode(rgb);
        checks.Check(encoded.AsSpan(12, 4).SequenceEqual("IHDR"u8) && encoded[24] == 8 && encoded[25] == 2, "the encoder writes 8-bit RGB for an opaque image");
        checks.Check(Png.Encode(rgba)[25] == 6, "and 8-bit RGBA for an image with alpha");
        byte[] flat = Png.Encode(new RgbaImage(400, 300, false));
        checks.Check(flat.Length < 2000, "a flat image compresses well (filters and zlib work)", $"{flat.Length} bytes");
    }

    /// <summary>A PNG made by hand: each row uses filter type (row mod 5), and the data is split over three IDAT chunks.</summary>
    private static byte[] Handmade(int width, int height, byte colorType, int channels, Func<int, int, byte[]> pixel, params (string Type, byte[] Data)[] before)
    {
        int stride = width * channels;
        byte[] raw = new byte[(stride + 1) * height];
        byte[] previous = new byte[stride];
        for (int y = 0; y < height; y++)
        {
            byte[] row = new byte[stride];
            for (int x = 0; x < width; x++)
            {
                pixel(x, y).CopyTo(row, x * channels);
            }

            int type = y % 5;
            raw[y * (stride + 1)] = (byte)type;
            Png.FilterRow(type, row, previous, channels, raw.AsSpan(y * (stride + 1) + 1, stride));
            previous = row;
        }

        byte[] compressed = Png.Deflate(raw);
        var file = new List<byte>();
        file.AddRange(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        byte[] header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8;
        header[9] = colorType;
        file.AddRange(Chunk("IHDR", header));
        foreach ((string type, byte[] data) in before)
        {
            file.AddRange(Chunk(type, data));
        }

        int third = compressed.Length / 3;
        file.AddRange(Chunk("IDAT", compressed[..third]));
        file.AddRange(Chunk("tEXt", Encoding.ASCII.GetBytes("Comment\0ancillary chunks are skipped")));
        file.AddRange(Chunk("IDAT", compressed[third..(2 * third)]));
        file.AddRange(Chunk("IDAT", compressed[(2 * third)..]));
        file.AddRange(Chunk("IEND", []));
        return [.. file];
    }

    private static byte[] Chunk(string type, byte[] data)
    {
        byte[] chunk = new byte[12 + data.Length];
        BinaryPrimitives.WriteInt32BigEndian(chunk, data.Length);
        Encoding.ASCII.GetBytes(type).CopyTo(chunk, 4);
        data.CopyTo(chunk, 8);
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + data.Length), Png.Crc(chunk.AsSpan(4, 4 + data.Length)));
        return chunk;
    }

    private static bool All(RgbaImage image, Func<int, int, (int R, int G, int B, int A)> expected)
    {
        for (int y = 0; y < image.Height; y++)
        {
            for (int x = 0; x < image.Width; x++)
            {
                int i = image.Offset(x, y);
                (int r, int g, int b, int a) = expected(x, y);
                if (image.Pixels[i] != r || image.Pixels[i + 1] != g || image.Pixels[i + 2] != b || image.Pixels[i + 3] != a)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static void Decoding(CheckRunner checks)
    {
        checks.Group("png: decoding every 8-bit colour type and filter");
        static byte Grey(int x, int y) => (byte)((x * 37 + y * 11) & 255);
        RgbaImage grey = Png.Decode(Handmade(19, 11, 0, 1, (x, y) => [Grey(x, y)]));
        checks.Check(!grey.HasAlpha && All(grey, (x, y) => (Grey(x, y), Grey(x, y), Grey(x, y), 255)), "greyscale, all five filters, data split over three IDAT chunks");
        RgbaImage greyAlpha = Png.Decode(Handmade(13, 10, 4, 2, (x, y) => [Grey(x, y), (byte)(x * 19)]));
        checks.Check(greyAlpha.HasAlpha && All(greyAlpha, (x, y) => (Grey(x, y), Grey(x, y), Grey(x, y), x * 19)), "greyscale with alpha");
        RgbaImage rgb = Png.Decode(Handmade(15, 10, 2, 3, (x, y) => [(byte)(x * 16), (byte)(y * 20), Grey(x, y)]));
        checks.Check(All(rgb, (x, y) => (x * 16, y * 20, Grey(x, y), 255)), "RGB");
        RgbaImage rgba = Png.Decode(Handmade(12, 10, 6, 4, (x, y) => [(byte)(x * 16), (byte)(y * 20), Grey(x, y), (byte)(255 - x)]));
        checks.Check(rgba.HasAlpha && All(rgba, (x, y) => (x * 16, y * 20, Grey(x, y), 255 - x)), "RGBA");
        byte[] palette = [255, 0, 0, 0, 255, 0, 0, 0, 255, 10, 20, 30];
        RgbaImage indexed = Png.Decode(Handmade(9, 10, 3, 1, (x, y) => [(byte)((x + y) % 4)], ("PLTE", palette), ("tRNS", [255, 128])));
        checks.Check(indexed.HasAlpha && All(indexed, (x, y) =>
        {
            int i = (x + y) % 4;
            return (palette[i * 3], palette[i * 3 + 1], palette[i * 3 + 2], i switch { 0 => 255, 1 => 128, _ => 255 });
        }), "8-bit palette with a partial tRNS table");
        RgbaImage keyed = Png.Decode(Handmade(6, 5, 2, 3, (x, y) => x == 0 ? [1, 2, 3] : [9, 9, 9], ("tRNS", [0, 1, 0, 2, 0, 3])));
        checks.Check(keyed.HasAlpha && All(keyed, (x, y) => x == 0 ? (1, 2, 3, 0) : (9, 9, 9, 255)), "an RGB colour key in tRNS makes that colour transparent");
        RgbaImage greyKey = Png.Decode(Handmade(4, 5, 0, 1, (x, y) => [(byte)(x * 10)], ("tRNS", [0, 20])));
        checks.Check(All(greyKey, (x, y) => (x * 10, x * 10, x * 10, x == 2 ? 0 : 255)), "a greyscale key in tRNS too");
    }

    private static void Rejections(CheckRunner checks)
    {
        checks.Group("png: rejections");
        string? Error(byte[] data)
        {
            try
            {
                Png.Decode(data);
                return null;
            }
            catch (InvalidDataException error)
            {
                return error.Message;
            }
        }

        byte[] good = Handmade(8, 8, 2, 3, (x, y) => [(byte)x, (byte)y, 0]);
        checks.Check(Error(good) is null, "the hand-made file is valid to begin with");
        checks.Check(Error("GIF89a and more bytes"u8.ToArray())?.Contains("signature") == true, "not a PNG: the signature is checked");
        byte[] damaged = (byte[])good.Clone();
        damaged[^20] ^= 0x55;
        checks.Check(Error(damaged)?.Contains("CRC") == true, "a damaged chunk fails its CRC");
        checks.Check(Error(good[..(good.Length - 30)])?.Contains("truncated") == true, "a truncated file says so");
        byte[] sixteen = Png.Assemble(2, 2, 2, Png.Deflate(new byte[2 * (1 + 12)]), bitDepth: 16);
        checks.Check(Error(sixteen)?.Contains("16-bit") == true, "16-bit samples are refused with a clear message");
        byte[] interlaced = Png.Assemble(2, 2, 2, Png.Deflate(new byte[2 * (1 + 6)]), interlace: 1);
        checks.Check(Error(interlaced)?.Contains("interlaced") == true, "interlaced files are refused with a clear message");
        byte[] badFilter = Png.Assemble(2, 1, 2, Png.Deflate([7, 1, 2, 3, 4, 5, 6]));
        checks.Check(Error(badFilter)?.Contains("filter type 7") == true, "an unknown filter type is refused");
        byte[] unknownCritical = Handmade(2, 2, 2, 3, (x, y) => [0, 0, 0], ("ABCD", [1]));
        checks.Check(Error(unknownCritical)?.Contains("ABCD") == true, "an unknown critical chunk is refused");
        byte[] badIndex = Handmade(2, 2, 3, 1, (x, y) => [5], ("PLTE", [1, 2, 3]));
        checks.Check(Error(badIndex)?.Contains("palette") == true, "a palette index past the palette is refused");
        byte[] noPalette = Handmade(2, 2, 3, 1, (x, y) => [0]);
        checks.Check(Error(noPalette)?.Contains("PLTE") == true, "a palette image without PLTE is refused");
        checks.Check(Error(Png.Assemble(4, 4, 2, Png.Deflate(new byte[3])))?.Contains("truncated") == true, "too little image data is refused");
    }

    private static void Scaling(CheckRunner checks)
    {
        checks.Group("downscaling");
        bool exact = Enumerable.Range(0, 256).All(v => ImageOps.Encode(ImageOps.Decode((byte)v)) == v);
        checks.Check(exact, "every 8-bit level survives sRGB decode and encode through the tables");
        var checker = new RgbaImage(4, 4, false);
        for (int y = 0; y < 4; y++)
        {
            for (int x = 0; x < 4; x++)
            {
                byte v = (x + y) % 2 == 0 ? (byte)255 : (byte)0;
                checker.Set(x, y, v, v, v);
            }
        }

        RgbaImage half = ImageOps.Downscale(checker, 2, 2);
        checks.Check(half.Pixels[0] is 187 or 188 && half.Pixels[0] == half.Pixels[^4], "a black and white checkerboard averages to linear mid-grey (188), not 128", $"{half.Pixels[0]}");
        var uniform = new RgbaImage(10, 7, false);
        for (int y = 0; y < 7; y++)
        {
            for (int x = 0; x < 10; x++)
            {
                uniform.Set(x, y, 10, 200, 77);
            }
        }

        RgbaImage odd = ImageOps.Downscale(uniform, 4, 3);
        checks.Check(All(odd, (_, _) => (10, 200, 77, 255)), "a uniform colour stays exact at a ratio that is not a whole number");
        var stripes = new RgbaImage(3, 1, false);
        stripes.Set(0, 0, 0, 0, 0);
        stripes.Set(1, 0, 255, 255, 255);
        stripes.Set(2, 0, 0, 0, 0);
        RgbaImage two = ImageOps.Downscale(stripes, 2, 1);
        int expected = ImageOps.Encode(0.5f / 1.5f);
        checks.Check(two.Pixels[0] == expected && two.Pixels[4] == expected, "partly covered pixels count by the area they cover (3 to 2)", $"{two.Pixels[0]} vs {expected}");
        var alpha = new RgbaImage(2, 1, true);
        alpha.Set(0, 0, 100, 100, 100, 0);
        alpha.Set(1, 0, 100, 100, 100, 255);
        RgbaImage merged = ImageOps.Downscale(alpha, 1, 1);
        checks.Check(merged.HasAlpha && merged.Pixels[3] == 128 && merged.Pixels[0] == 100, "alpha is averaged as it is, colour too (straight alpha)");
        checks.Check(ImageOps.FitWidth(2560, 1440, 1280) == (1280, 720) && ImageOps.FitWidth(1000, 500, 1280) == (1000, 500) && ImageOps.FitWidth(3000, 7, 1280) == (1280, 3)
            && ImageOps.FitWidth(800, 600, 0) == (800, 600), "fitting to a width keeps the aspect ratio and never enlarges");
        checks.Check(ReferenceEquals(ImageOps.FitToWidth(uniform, 100), uniform) && ImageOps.FitToWidth(Noise(2560, 1440, false, 3), 1280).Width == 1280, "fitting a screenshot-sized image works");
    }

    private static void Measuring(CheckRunner checks)
    {
        checks.Group("image statistics and differences");
        var split = new RgbaImage(4, 2, false);
        for (int x = 0; x < 4; x++)
        {
            split.Set(x, 0, 255, 255, 255);
            split.Set(x, 1, 0, 0, 0);
        }

        JsonObject stats = ImageOps.Stats(split);
        checks.Check((double?)stats["mean"]?["luma"] == 127.5 && (double?)stats["brightFraction"] == 0.5 && (double?)stats["darkFraction"] == 0.5
            && (double?)stats["max"]?["r"] == 255 && (double?)stats["min"]?["g"] == 0 && stats["meanAlpha"] is null, "half white, half black: means, extremes and fractions", stats.ToJsonString());
        RgbaImage a = Noise(20, 10, false, 4);
        var b = new RgbaImage(20, 10, a.Pixels.ToArray(), false);
        (JsonObject same, _) = ImageOps.Diff(a, b, 12);
        checks.Check((long?)same["changedPixels"] == 0 && same["bbox"] is null && (double?)same["meanAbsDiff"]?["overall"] == 0, "identical images: nothing changed");
        for (int y = 4; y < 6; y++)
        {
            for (int x = 7; x < 10; x++)
            {
                int i = b.Offset(x, y);
                b.Pixels[i] = (byte)(b.Pixels[i] > 127 ? 0 : 255);
            }
        }

        int small = b.Offset(0, 9);
        b.Pixels[small + 1] = (byte)(b.Pixels[small + 1] > 127 ? b.Pixels[small + 1] - 10 : b.Pixels[small + 1] + 10);
        (JsonObject diff, RgbaImage picture) = ImageOps.Diff(a, b, 12);
        checks.Check((long?)diff["changedPixels"] == 6 && (int?)diff["bbox"]?["x"] == 7 && (int?)diff["bbox"]?["y"] == 4 && (int?)diff["bbox"]?["width"] == 3 && (int?)diff["bbox"]?["height"] == 2,
            "a changed block is counted and boxed; a change below the threshold is not", diff.ToJsonString());
        checks.Check((double?)diff["changedFraction"] == 0.03 && (double?)diff["meanAbsDiff"]?["r"] > 0 && (double?)diff["meanAbsDiff"]?["g"] > 0, "the changed fraction and per-channel means are reported");
        int red = picture.Offset(8, 5);
        int grey = picture.Offset(0, 0);
        checks.Check(picture.Pixels[red] == 255 && picture.Pixels[red + 1] < 100 && picture.Pixels[grey] == picture.Pixels[grey + 1] && picture.Pixels[grey] <= 90,
            "the picture shows changed pixels red on a dimmed grey copy of A");
        checks.Check(ConfigChecks.Failure(() => ImageOps.Diff(a, new RgbaImage(3, 3, false), 12))?.Code == ErrorCodes.Image, "images of different sizes cannot be compared");
        RgbaImage cropped = ImageOps.Crop(a, 2, 3, 5, 4);
        checks.Check(cropped.Width == 5 && cropped.Height == 4 && cropped.Pixels.AsSpan(0, 4).SequenceEqual(a.Pixels.AsSpan(a.Offset(2, 3), 4))
            && cropped.Pixels.AsSpan(cropped.Offset(4, 3), 4).SequenceEqual(a.Pixels.AsSpan(a.Offset(6, 6), 4)), "cropping copies the rectangle");
        checks.Check(ConfigChecks.Failure(() => ImageOps.Crop(a, 18, 0, 5, 1))?.Code == ErrorCodes.Usage, "a rectangle outside the image is a usage error");
    }

    private static void Commands(CheckRunner checks)
    {
        checks.Group("image commands");
        using var project = new TestProject();
        Png.Save(Noise(300, 100, false, 5), project.PathOf("shots/a.png"));
        Png.Save(Noise(300, 100, false, 6), project.PathOf("shots/b.png"));
        var agent = project.Agent();
        JsonObject stats = agent.ImageStats("shots/a.png");
        checks.Check((bool?)stats["ok"] == true && (int?)stats["width"] == 300 && (string?)stats["path"] == project.PathOf("shots/a.png"), "image stats: paths are relative to the current folder");
        JsonObject diff = agent.ImageDiff("shots/a.png", "shots/b.png", "shots/diff.png", 20);
        checks.Check((bool?)diff["ok"] == true && (int?)diff["threshold"] == 20 && Png.Load(project.PathOf("shots/diff.png")).Width == 300, "image diff writes its picture");
        JsonObject crop = agent.ImageCrop("shots/a.png", "10, 20,30,40", "shots/crop.png");
        checks.Check((int?)crop["width"] == 30 && Png.Load(project.PathOf("shots/crop.png")).Height == 40, "image crop takes x,y,w,h");
        JsonObject scaled = agent.ImageScale("shots/a.png", 150, "out/small.png");
        checks.Check((int?)scaled["width"] == 150 && (int?)scaled["height"] == 50 && File.Exists(project.PathOf("out/small.png")), "image scale keeps the aspect ratio and creates the folder");
        checks.Check(ConfigChecks.Failure(() => agent.ImageCrop("shots/a.png", "1,2,3", "x.png"))?.Code == ErrorCodes.Usage, "a malformed rectangle is a usage error");
        checks.Check(ConfigChecks.Failure(() => agent.ImageScale("shots/a.png", 100, "x.jpg"))?.Code == ErrorCodes.Usage, "output files must be .png");
        File.WriteAllText(project.PathOf("shots/not.png"), "text");
        AgentException? notPng = ConfigChecks.Failure(() => agent.ImageStats("shots/not.png"));
        checks.Check(notPng?.Code == ErrorCodes.Image && notPng.Message.Contains("not.png"), "a file that is not a PNG is an image error naming the file");
        checks.Check(ConfigChecks.Failure(() => agent.ImageStats("shots/missing.png"))?.Code == ErrorCodes.NotFound, "a missing file is not_found");
    }
}
