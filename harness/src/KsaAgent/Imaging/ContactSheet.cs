using KsaAgent.Commands;

namespace KsaAgent.Imaging;

/// <summary>One picture of a contact sheet and the text written under it.</summary>
internal sealed record SheetCell(string Label, RgbaImage Image);

/// <summary>
/// Several pictures as one labelled grid, so a set of screenshots can be read in a single look and compared side by
/// side. Pictures are only ever shrunk; each sits above its label on a dark background, in reading order.
/// </summary>
internal static class ContactSheet
{
    public const int DefaultMaxWidth = 1600;
    public const int MaxCells = 64;

    private const int Gap = 6;
    private const int TextScale = 2;
    private const int TextPadding = 4;
    private const int LabelHeight = (TinyFont.GlyphHeight * TextScale) + (2 * TextPadding);
    private const int MinCellWidth = 96;

    private static readonly (byte R, byte G, byte B) Background = (22, 22, 24);
    private static readonly (byte R, byte G, byte B) Text = (232, 232, 232);

    /// <summary>The number of columns that keeps the grid closest to square.</summary>
    public static int DefaultColumns(int count) => Math.Max(1, (int)Math.Ceiling(Math.Sqrt(count)));

    /// <param name="columns">Pictures per row; 0 chooses <see cref="DefaultColumns"/>.</param>
    /// <param name="maxWidth">The sheet is never wider than this.</param>
    public static RgbaImage Build(IReadOnlyList<SheetCell> cells, int columns, int maxWidth)
    {
        if (cells.Count == 0)
        {
            throw new AgentException(ErrorCodes.Usage, "A contact sheet needs at least one picture.");
        }

        if (cells.Count > MaxCells)
        {
            throw new AgentException(ErrorCodes.Usage, $"A contact sheet holds at most {MaxCells} pictures, not {cells.Count}.");
        }

        if (columns < 0 || columns > cells.Count)
        {
            throw new AgentException(ErrorCodes.Usage, $"--columns must be between 1 and the number of pictures ({cells.Count}).");
        }

        columns = columns == 0 ? Math.Min(DefaultColumns(cells.Count), cells.Count) : columns;
        int cellWidth = (maxWidth - ((columns + 1) * Gap)) / columns;
        if (cellWidth < MinCellWidth)
        {
            throw new AgentException(ErrorCodes.Usage,
                $"{columns} columns in {maxWidth} pixels leaves {cellWidth} pixels per picture; use fewer columns or a larger --max-width (at least {MinCellWidth} each).");
        }

        // No picture is enlarged, so a sheet of small pictures is only as wide as they need.
        cellWidth = Math.Min(cellWidth, cells.Max(c => c.Image.Width));
        var scaled = new RgbaImage[cells.Count];
        for (int i = 0; i < cells.Count; i++)
        {
            scaled[i] = ImageOps.FitToWidth(cells[i].Image, cellWidth);
        }

        int rows = (cells.Count + columns - 1) / columns;
        int[] rowHeights = new int[rows];
        for (int i = 0; i < cells.Count; i++)
        {
            rowHeights[i / columns] = Math.Max(rowHeights[i / columns], scaled[i].Height);
        }

        int width = (columns * cellWidth) + ((columns + 1) * Gap);
        int height = Gap + rowHeights.Sum(h => h + LabelHeight + Gap);
        var sheet = new RgbaImage(width, height, hasAlpha: false);
        Fill(sheet, Background);

        int top = Gap;
        for (int row = 0; row < rows; row++)
        {
            for (int column = 0; column < columns && (row * columns) + column < cells.Count; column++)
            {
                int index = (row * columns) + column;
                int left = Gap + (column * (cellWidth + Gap));
                RgbaImage picture = scaled[index];
                Paste(sheet, picture, left + ((cellWidth - picture.Width) / 2), top);
                TinyFont.Draw(sheet, cells[index].Label, left, top + rowHeights[row] + TextPadding, TextScale, cellWidth, Text);
            }

            top += rowHeights[row] + LabelHeight + Gap;
        }

        return sheet;
    }

    private static void Fill(RgbaImage image, (byte R, byte G, byte B) colour)
    {
        byte[] pixels = image.Pixels;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = colour.R;
            pixels[i + 1] = colour.G;
            pixels[i + 2] = colour.B;
            pixels[i + 3] = 255;
        }
    }

    /// <summary>Copies a picture in, flattening any transparency onto the background it lands on.</summary>
    private static void Paste(RgbaImage sheet, RgbaImage picture, int left, int top)
    {
        for (int y = 0; y < picture.Height; y++)
        {
            int from = picture.Offset(0, y);
            int to = sheet.Offset(left, top + y);
            if (!picture.HasAlpha)
            {
                Buffer.BlockCopy(picture.Pixels, from, sheet.Pixels, to, picture.Width * 4);
                continue;
            }

            for (int x = 0; x < picture.Width; x++, from += 4, to += 4)
            {
                int alpha = picture.Pixels[from + 3];
                for (int channel = 0; channel < 3; channel++)
                {
                    sheet.Pixels[to + channel] = (byte)(((picture.Pixels[from + channel] * alpha) + (sheet.Pixels[to + channel] * (255 - alpha)) + 127) / 255);
                }
            }
        }
    }
}

/// <summary>
/// A 5x7 pixel font for labelling pictures: capitals, digits and the punctuation that file names and readings use.
/// Small letters are drawn as capitals, and anything else as a question mark. Drawn here so the tool needs no font
/// file and no graphics library.
/// </summary>
internal static class TinyFont
{
    public const int GlyphWidth = 5;
    public const int GlyphHeight = 7;

    /// <summary>Columns from one character to the next, in glyph pixels.</summary>
    public const int Advance = GlyphWidth + 1;

    private const string Shapes = """
        A
        .###.
        #...#
        #...#
        #####
        #...#
        #...#
        #...#
        B
        ####.
        #...#
        #...#
        ####.
        #...#
        #...#
        ####.
        C
        .###.
        #...#
        #....
        #....
        #....
        #...#
        .###.
        D
        ####.
        #...#
        #...#
        #...#
        #...#
        #...#
        ####.
        E
        #####
        #....
        #....
        ####.
        #....
        #....
        #####
        F
        #####
        #....
        #....
        ####.
        #....
        #....
        #....
        G
        .###.
        #...#
        #....
        #.###
        #...#
        #...#
        .###.
        H
        #...#
        #...#
        #...#
        #####
        #...#
        #...#
        #...#
        I
        .###.
        ..#..
        ..#..
        ..#..
        ..#..
        ..#..
        .###.
        J
        ..###
        ...#.
        ...#.
        ...#.
        ...#.
        #..#.
        .##..
        K
        #...#
        #..#.
        #.#..
        ##...
        #.#..
        #..#.
        #...#
        L
        #....
        #....
        #....
        #....
        #....
        #....
        #####
        M
        #...#
        ##.##
        #.#.#
        #.#.#
        #...#
        #...#
        #...#
        N
        #...#
        ##..#
        #.#.#
        #..##
        #...#
        #...#
        #...#
        O
        .###.
        #...#
        #...#
        #...#
        #...#
        #...#
        .###.
        P
        ####.
        #...#
        #...#
        ####.
        #....
        #....
        #....
        Q
        .###.
        #...#
        #...#
        #...#
        #.#.#
        #..#.
        .##.#
        R
        ####.
        #...#
        #...#
        ####.
        #.#..
        #..#.
        #...#
        S
        .####
        #....
        #....
        .###.
        ....#
        ....#
        ####.
        T
        #####
        ..#..
        ..#..
        ..#..
        ..#..
        ..#..
        ..#..
        U
        #...#
        #...#
        #...#
        #...#
        #...#
        #...#
        .###.
        V
        #...#
        #...#
        #...#
        #...#
        #...#
        .#.#.
        ..#..
        W
        #...#
        #...#
        #...#
        #.#.#
        #.#.#
        ##.##
        #...#
        X
        #...#
        #...#
        .#.#.
        ..#..
        .#.#.
        #...#
        #...#
        Y
        #...#
        #...#
        .#.#.
        ..#..
        ..#..
        ..#..
        ..#..
        Z
        #####
        ....#
        ...#.
        ..#..
        .#...
        #....
        #####
        0
        .###.
        #...#
        #..##
        #.#.#
        ##..#
        #...#
        .###.
        1
        ..#..
        .##..
        ..#..
        ..#..
        ..#..
        ..#..
        .###.
        2
        .###.
        #...#
        ....#
        ...#.
        ..#..
        .#...
        #####
        3
        ####.
        ....#
        ....#
        .###.
        ....#
        ....#
        ####.
        4
        ...#.
        ..##.
        .#.#.
        #..#.
        #####
        ...#.
        ...#.
        5
        #####
        #....
        ####.
        ....#
        ....#
        #...#
        .###.
        6
        .###.
        #....
        #....
        ####.
        #...#
        #...#
        .###.
        7
        #####
        ....#
        ...#.
        ..#..
        .#...
        .#...
        .#...
        8
        .###.
        #...#
        #...#
        .###.
        #...#
        #...#
        .###.
        9
        .###.
        #...#
        #...#
        .####
        ....#
        ....#
        .###.
        -
        .....
        .....
        .....
        #####
        .....
        .....
        .....
        _
        .....
        .....
        .....
        .....
        .....
        .....
        #####
        .
        .....
        .....
        .....
        .....
        .....
        .##..
        .##..
        ,
        .....
        .....
        .....
        .....
        .##..
        ..#..
        .#...
        :
        .....
        .##..
        .##..
        .....
        .##..
        .##..
        .....
        /
        ....#
        ....#
        ...#.
        ..#..
        .#...
        #....
        #....
        (
        ...#.
        ..#..
        .#...
        .#...
        .#...
        ..#..
        ...#.
        )
        .#...
        ..#..
        ...#.
        ...#.
        ...#.
        ..#..
        .#...
        %
        ##..#
        ##..#
        ...#.
        ..#..
        .#...
        #..##
        #..##
        +
        .....
        ..#..
        ..#..
        #####
        ..#..
        ..#..
        .....
        =
        .....
        .....
        #####
        .....
        #####
        .....
        .....
        #
        .#.#.
        .#.#.
        #####
        .#.#.
        #####
        .#.#.
        .#.#.
        *
        .....
        #.#.#
        .###.
        #####
        .###.
        #.#.#
        .....
        <
        ...#.
        ..#..
        .#...
        #....
        .#...
        ..#..
        ...#.
        >
        .#...
        ..#..
        ...#.
        ....#
        ...#.
        ..#..
        .#...
        !
        ..#..
        ..#..
        ..#..
        ..#..
        ..#..
        .....
        ..#..
        ?
        .###.
        #...#
        ....#
        ...#.
        ..#..
        .....
        ..#..
        """;

    private static readonly Dictionary<char, byte[]> Glyphs = Parse();

    /// <summary>True when the character has a shape of its own (after small letters become capitals).</summary>
    public static bool Has(char c) => c == ' ' || Glyphs.ContainsKey(char.ToUpperInvariant(c));

    /// <summary>The characters with a shape of their own, for checks.</summary>
    public static IEnumerable<char> Known => Glyphs.Keys;

    /// <summary>The seven rows of a character, five bits each, the leftmost pixel in bit 4.</summary>
    public static ReadOnlySpan<byte> Rows(char c)
    {
        if (c == ' ')
        {
            return Blank;
        }

        return Glyphs.TryGetValue(char.ToUpperInvariant(c), out byte[]? rows) ? rows : Glyphs['?'];
    }

    /// <summary>How many characters of a line fit into <paramref name="width"/> pixels at <paramref name="scale"/>.</summary>
    public static int Fits(int width, int scale) => Math.Max(0, (width + scale) / (Advance * scale));

    /// <summary>
    /// Writes one line with its top-left corner at (<paramref name="left"/>, <paramref name="top"/>). Text that does
    /// not fit into <paramref name="maxWidth"/> is cut and ends in two dots; pixels outside the image are skipped.
    /// </summary>
    public static void Draw(RgbaImage image, string text, int left, int top, int scale, int maxWidth, (byte R, byte G, byte B) colour)
    {
        int room = Fits(maxWidth, scale);
        if (text.Length > room)
        {
            text = room >= 3 ? text[..(room - 2)] + ".." : text[..room];
        }

        for (int i = 0; i < text.Length; i++)
        {
            ReadOnlySpan<byte> rows = Rows(text[i]);
            int x0 = left + (i * Advance * scale);
            for (int row = 0; row < GlyphHeight; row++)
            {
                for (int column = 0; column < GlyphWidth; column++)
                {
                    if ((rows[row] & (1 << (GlyphWidth - 1 - column))) == 0)
                    {
                        continue;
                    }

                    for (int dy = 0; dy < scale; dy++)
                    {
                        for (int dx = 0; dx < scale; dx++)
                        {
                            int x = x0 + (column * scale) + dx;
                            int y = top + (row * scale) + dy;
                            if (x >= 0 && y >= 0 && x < image.Width && y < image.Height)
                            {
                                image.Set(x, y, colour.R, colour.G, colour.B);
                            }
                        }
                    }
                }
            }
        }
    }

    private static readonly byte[] Blank = new byte[GlyphHeight];

    private static Dictionary<char, byte[]> Parse()
    {
        var glyphs = new Dictionary<char, byte[]>();
        string[] lines = Shapes.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (int i = 0; i < lines.Length; i += GlyphHeight + 1)
        {
            if (lines[i].Length != 1 || i + GlyphHeight >= lines.Length)
            {
                throw new InvalidOperationException($"font table: expected a character at line {i + 1}, found \"{lines[i]}\"");
            }

            byte[] rows = new byte[GlyphHeight];
            for (int row = 0; row < GlyphHeight; row++)
            {
                string line = lines[i + 1 + row];
                if (line.Length != GlyphWidth || line.Any(c => c is not ('#' or '.')))
                {
                    throw new InvalidOperationException($"font table: row {row + 1} of '{lines[i]}' is \"{line}\"");
                }

                for (int column = 0; column < GlyphWidth; column++)
                {
                    if (line[column] == '#')
                    {
                        rows[row] |= (byte)(1 << (GlyphWidth - 1 - column));
                    }
                }
            }

            if (!glyphs.TryAdd(lines[i][0], rows))
            {
                throw new InvalidOperationException($"font table: '{lines[i]}' appears twice");
            }
        }

        return glyphs;
    }
}
