using System.Globalization;
using KsaAgent.Commands;

namespace KsaAgent.Cli;

/// <summary>What a command accepts: options that take a value, flags, and how many words follow its name.</summary>
internal sealed record CommandSpec(
    string Name,
    string Usage,
    string Summary,
    string Details,
    string[] ValueOptions,
    string[] Flags,
    int MinWords = 0,
    int MaxWords = 0,
    bool AllowRest = false);

/// <summary>
/// A parsed command line. Global options (<c>--config</c>, <c>--instance</c>, <c>--json</c>, <c>--quiet</c>,
/// <c>--help</c>) may stand anywhere; a command's own options come after its name. <c>--name value</c> and
/// <c>--name=value</c> both work; everything after <c>--</c> is passed through (to the game, for launch).
/// </summary>
internal sealed class CliArgs
{
    public static readonly string[] GlobalValueOptions = ["config", "instance"];
    public static readonly string[] GlobalFlags = ["json", "quiet", "help"];

    public string? Config { get; private set; }

    public string? Instance { get; private set; }

    public bool Json { get; private set; }

    public bool Quiet { get; private set; }

    public bool Help { get; private set; }

    /// <summary>The command's spec; null when no command was given.</summary>
    public CommandSpec? Spec { get; private set; }

    public List<string> Words { get; } = [];

    public List<string> Rest { get; } = [];

    private Dictionary<string, List<string>> Values { get; } = new(StringComparer.Ordinal);

    private HashSet<string> SetFlags { get; } = new(StringComparer.Ordinal);

    /// <summary>Parses the command line; throws a usage <see cref="AgentException"/> naming the first problem.</summary>
    public static CliArgs Parse(IReadOnlyList<string> args)
    {
        var parsed = new CliArgs();
        string? group = null;
        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];
            if (arg == "--")
            {
                if (parsed.Spec?.AllowRest != true)
                {
                    throw Usage(parsed.Spec is null ? "'--' needs a command before it." : $"'{parsed.Spec.Name}' takes no arguments after '--'.");
                }

                parsed.Rest.AddRange(args.Skip(i + 1));
                break;
            }

            if (arg is "-h" or "-?")
            {
                parsed.Help = true;
                continue;
            }

            if (arg.StartsWith("--", StringComparison.Ordinal) && arg.Length > 2)
            {
                string name = arg[2..];
                string? inline = null;
                int equals = name.IndexOf('=');
                if (equals >= 0)
                {
                    inline = name[(equals + 1)..];
                    name = name[..equals];
                }

                if (GlobalValueOptions.Contains(name) || parsed.Spec?.ValueOptions.Contains(name) == true)
                {
                    string value = inline ?? (i + 1 < args.Count ? args[++i] : throw Usage($"--{name} needs a value."));
                    parsed.Store(name, value);
                    continue;
                }

                if (GlobalFlags.Contains(name) || parsed.Spec?.Flags.Contains(name) == true)
                {
                    if (inline is not null)
                    {
                        throw Usage($"--{name} is a flag and takes no value.");
                    }

                    parsed.Flag(name);
                    continue;
                }

                throw Usage(parsed.Spec is null
                    ? $"Unknown option --{name}; a command's options go after the command's name."
                    : $"'{parsed.Spec.Name}' has no option --{name}. See 'ksa-agent {parsed.Spec.Name} --help'.");
            }

            if (parsed.Spec is null)
            {
                string name = group is null ? arg : group + " " + arg;
                if (group is null && HelpText.Groups.Contains(arg))
                {
                    group = arg;
                    continue;
                }

                parsed.Spec = HelpText.Find(name) ?? (parsed.Help ? null : throw Usage(group is null
                    ? $"Unknown command '{arg}'. Run 'ksa-agent --help' for the list."
                    : $"Unknown command '{name}'. Run 'ksa-agent {group} --help' for the list."));
                if (parsed.Spec is null)
                {
                    // "ksa-agent --help nonsense": show the general help.
                    break;
                }

                continue;
            }

            parsed.Words.Add(arg);
        }

        if (group is not null && parsed.Spec is null && !parsed.Help)
        {
            throw Usage($"'{group}' needs a sub-command: {string.Join(", ", HelpText.Commands.Where(c => c.Name.StartsWith(group + " ", StringComparison.Ordinal)).Select(c => c.Name[(group.Length + 1)..]))}.");
        }

        parsed.Group = group;
        if (parsed.Spec is { } spec && !parsed.Help)
        {
            if (parsed.Words.Count < spec.MinWords)
            {
                throw Usage($"Usage: {spec.Usage}");
            }

            if (parsed.Words.Count > spec.MaxWords)
            {
                throw Usage($"'{spec.Name}' does not take \"{parsed.Words[spec.MaxWords]}\". Usage: {spec.Usage}");
            }
        }

        return parsed;
    }

    /// <summary>"image" when only the group was named (for its help).</summary>
    public string? Group { get; private set; }

    public string? Value(string name) => Values.TryGetValue(name, out List<string>? list) ? list[^1] : null;

    /// <summary>Every value of an option that may be repeated; comma-separated values are split too.</summary>
    public List<string> List(string name) =>
        Values.TryGetValue(name, out List<string>? list)
            ? [.. list.SelectMany(v => v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))]
            : [];

    public bool Has(string name) => SetFlags.Contains(name);

    public int? Int(string name)
    {
        string? text = Value(name);
        if (text is null)
        {
            return null;
        }

        return int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int value)
            ? value
            : throw Usage($"--{name} must be a whole number, not \"{text}\".");
    }

    public double? Number(string name)
    {
        string? text = Value(name);
        if (text is null)
        {
            return null;
        }

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && double.IsFinite(value)
            ? value
            : throw Usage($"--{name} must be a number, not \"{text}\".");
    }

    public static AgentException Usage(string message) => new(ErrorCodes.Usage, message);

    private void Store(string name, string value)
    {
        switch (name)
        {
            case "config":
                Config = value;
                return;
            case "instance":
                Instance = value;
                return;
        }

        if (!Values.TryGetValue(name, out List<string>? list))
        {
            Values[name] = list = [];
        }

        list.Add(value);
    }

    private void Flag(string name)
    {
        switch (name)
        {
            case "json":
                Json = true;
                return;
            case "quiet":
                Quiet = true;
                return;
            case "help":
                Help = true;
                return;
        }

        SetFlags.Add(name);
    }
}
