namespace FallingStar.Physics;

/// <summary>
/// Element data for formula parsing and ionization sinks: standard atomic weights and first ionization energies.
/// Half-ionization temperatures and pressure slopes come from entry-physics 3.1 where listed (N, O, H, C, He, Ar,
/// Ne, S, Kr, Xe, Na); for the other elements they follow a fit to those rows (ESTIMATE):
/// T_half(1 atm) = 2600 K * E[eV]^0.68 and b = 7.5e-5 / E[eV].
/// </summary>
internal static class Elements
{
    /// <summary>Pseudo-element used for an unparseable formula: a light element ionizing like a typical non-metal.</summary>
    internal const string Unknown = "X";

    private static readonly Dictionary<string, (double Mass, double Ionization)> Table = new(StringComparer.Ordinal)
    {
        ["H"] = (1.008, 13.598), ["D"] = (2.014, 13.602), ["T"] = (3.016, 13.603), ["He"] = (4.0026, 24.587),
        ["Li"] = (6.94, 5.392), ["Be"] = (9.0122, 9.323), ["B"] = (10.81, 8.298), ["C"] = (12.011, 11.260),
        ["N"] = (14.007, 14.534), ["O"] = (15.999, 13.618), ["F"] = (18.998, 17.423), ["Ne"] = (20.180, 21.565),
        ["Na"] = (22.990, 5.139), ["Mg"] = (24.305, 7.646), ["Al"] = (26.982, 5.986), ["Si"] = (28.085, 8.152),
        ["P"] = (30.974, 10.487), ["S"] = (32.06, 10.360), ["Cl"] = (35.45, 12.968), ["Ar"] = (39.948, 15.760),
        ["K"] = (39.098, 4.341), ["Ca"] = (40.078, 6.113), ["Sc"] = (44.956, 6.561), ["Ti"] = (47.867, 6.828),
        ["V"] = (50.942, 6.746), ["Cr"] = (51.996, 6.767), ["Mn"] = (54.938, 7.434), ["Fe"] = (55.845, 7.902),
        ["Co"] = (58.933, 7.881), ["Ni"] = (58.693, 7.640), ["Cu"] = (63.546, 7.726), ["Zn"] = (65.38, 9.394),
        ["Ga"] = (69.723, 5.999), ["Ge"] = (72.630, 7.900), ["As"] = (74.922, 9.789), ["Se"] = (78.971, 9.752),
        ["Br"] = (79.904, 11.814), ["Kr"] = (83.798, 14.000), ["Rb"] = (85.468, 4.177), ["Sr"] = (87.62, 5.695),
        ["Y"] = (88.906, 6.217), ["Zr"] = (91.224, 6.634), ["Nb"] = (92.906, 6.759), ["Mo"] = (95.95, 7.092),
        ["Tc"] = (98.0, 7.28), ["Ru"] = (101.07, 7.361), ["Rh"] = (102.91, 7.459), ["Pd"] = (106.42, 8.337),
        ["Ag"] = (107.87, 7.576), ["Cd"] = (112.41, 8.994), ["In"] = (114.82, 5.786), ["Sn"] = (118.71, 7.344),
        ["Sb"] = (121.76, 8.608), ["Te"] = (127.60, 9.010), ["I"] = (126.90, 10.451), ["Xe"] = (131.29, 12.130),
        ["Cs"] = (132.91, 3.894), ["Ba"] = (137.33, 5.212), ["W"] = (183.84, 7.864), ["Pt"] = (195.08, 8.959),
        ["Au"] = (196.97, 9.226), ["Hg"] = (200.59, 10.438), ["Pb"] = (207.2, 7.417), ["U"] = (238.03, 6.194),
        [Unknown] = (14.0, 12.0),
    };

    // entry-physics 3.1 ionization table: E (eV), T_half at 1 atm (K), b (1/K).
    private static readonly Dictionary<string, (double Energy, double HalfTemperature, double Slope)> Researched = new(StringComparer.Ordinal)
    {
        ["N"] = (14.53, 14745, 5.12e-6),
        ["O"] = (13.62, 15336, 5.14e-6),
        ["H"] = (13.60, 15309, 5.24e-6),
        ["C"] = (11.26, 13036, 6.38e-6),
        ["He"] = (24.59, 22545, 2.99e-6),
        ["Ar"] = (15.76, 14512, 4.65e-6),
        ["Ne"] = (21.56, 18840, 3.42e-6),
        ["S"] = (10.36, 12183, 6.67e-6),
        ["Kr"] = (14.00, 13251, 5.0e-6),
        ["Xe"] = (12.13, 11864, 6.0e-6),
        ["Na"] = (5.14, 7222, 1.0e-5),
    };

    /// <summary>True when the symbol is a known element (case-sensitive).</summary>
    internal static bool IsElement(string symbol) => Table.ContainsKey(symbol);

    /// <summary>Atomic mass in g/mol, 0 for an unknown symbol.</summary>
    internal static double Mass(string symbol) => Table.TryGetValue(symbol, out var data) ? data.Mass : 0.0;

    /// <summary>First-ionization sink of an element: energy (eV), half temperature at 1 atm (K), pressure slope.</summary>
    internal static (double Energy, double HalfTemperature, double Slope) Ionization(string symbol)
    {
        if (Researched.TryGetValue(symbol, out var known))
        {
            return known;
        }

        double energy = Table.TryGetValue(symbol, out var data) ? data.Ionization : 12.0;
        return (energy, 2600.0 * Math.Pow(energy, 0.68), 7.5e-5 / energy);
    }
}

/// <summary>Chemical-formula parsing for species outside the species table.</summary>
internal static class ChemicalFormula
{
    /// <summary>
    /// Canonical form of a formula: whitespace removed and a trailing phase tag such as "(g)", "(l)", "(s)" or
    /// "(aq)" stripped. Null becomes the empty string.
    /// </summary>
    internal static string Canonical(string? formula)
    {
        if (string.IsNullOrWhiteSpace(formula))
        {
            return string.Empty;
        }

        Span<char> buffer = formula.Length <= 256 ? stackalloc char[formula.Length] : new char[formula.Length];
        int length = 0;
        foreach (char c in formula)
        {
            if (!char.IsWhiteSpace(c))
            {
                buffer[length++] = c;
            }
        }

        ReadOnlySpan<char> text = buffer[..length];
        while (text.Length > 2 && text[^1] == ')')
        {
            int open = text.LastIndexOf('(');
            if (open <= 0)
            {
                break;
            }

            ReadOnlySpan<char> tag = text[(open + 1)..^1];
            bool phase = tag.Length > 0;
            foreach (char c in tag)
            {
                phase &= char.IsLower(c);
            }

            if (!phase)
            {
                break;
            }

            text = text[..open];
        }

        return text.ToString();
    }

    /// <summary>
    /// Parses element symbols with counts, including parenthesised groups ("C2H6", "N2O", "Ca(OH)2"). Charge signs
    /// and a phase tag are ignored. Returns an empty array when the text holds an unknown symbol or is malformed.
    /// </summary>
    internal static (string Element, int Count)[] Parse(string? formula)
    {
        string text = Canonical(formula);
        var counts = new List<(string Element, int Count)>();
        var groupStarts = new Stack<int>();
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c is '(' or '[')
            {
                groupStarts.Push(counts.Count);
                i++;
                continue;
            }

            if (c is ')' or ']')
            {
                if (groupStarts.Count == 0)
                {
                    return [];
                }

                i++;
                int multiplier = ReadCount(text, ref i);
                int start = groupStarts.Pop();
                for (int k = start; k < counts.Count; k++)
                {
                    counts[k] = (counts[k].Element, SafeMultiply(counts[k].Count, multiplier));
                }

                continue;
            }

            if (c is '+' or '-')
            {
                i++;
                continue;
            }

            if (!char.IsUpper(c))
            {
                return [];
            }

            int symbolStart = i++;
            while (i < text.Length && char.IsLower(text[i]))
            {
                i++;
            }

            string symbol = text[symbolStart..i];
            if (!Elements.IsElement(symbol) || symbol == Elements.Unknown)
            {
                return [];
            }

            counts.Add((symbol, ReadCount(text, ref i)));
        }

        if (groupStarts.Count != 0 || counts.Count == 0)
        {
            return [];
        }

        // Merge repeated elements, keeping first-appearance order.
        var merged = new List<(string Element, int Count)>();
        foreach ((string element, int count) in counts)
        {
            int index = merged.FindIndex(e => e.Element == element);
            if (index < 0)
            {
                merged.Add((element, count));
            }
            else
            {
                merged[index] = (element, SafeMultiply(merged[index].Count + count, 1));
            }
        }

        return merged.ToArray();
    }

    private static int ReadCount(string text, ref int i)
    {
        int value = 0;
        bool any = false;
        while (i < text.Length && char.IsAsciiDigit(text[i]))
        {
            value = Math.Min(value * 10 + (text[i] - '0'), 10000);
            any = true;
            i++;
        }

        return any ? Math.Max(value, 0) : 1;
    }

    private static int SafeMultiply(int a, int b) => (int)Math.Min((long)a * b, 10000L);
}
