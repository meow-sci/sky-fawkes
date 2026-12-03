using System.Text;

namespace KsaAgent.Processes;

/// <summary>
/// Builds the command line that <c>cmd.exe</c> runs to start the game with its output redirected to a file. Pure
/// string functions, so they are checked on every operating system.
/// </summary>
/// <remarks>
/// Two parsers read the text. cmd.exe reads it first: it expands <c>%NAME%</c> everywhere (quotes do not stop
/// it), treats <c>&amp; | &lt; &gt; ( ) ^</c> as operators outside double quotes, and toggles its quoted state at
/// every <c>"</c>. Then the started program splits its command line into arguments by the Microsoft C runtime rules
/// (backslashes are literal unless they precede a quote). The construction below is safe for both:
/// <list type="number">
/// <item>Every argument is wrapped in double quotes, so every cmd operator character is inside quotes.</item>
/// <item>Arguments may not contain <c>"</c>: an embedded quote would flip cmd's quoted state and expose the rest of
/// the line to it. Windows paths cannot contain <c>"</c>, so this only refuses exotic game arguments. Line breaks
/// and NUL cannot pass through cmd at all and are refused too.</item>
/// <item>Backslashes before the closing quote are doubled, so <c>C:\dir\</c> arrives as <c>C:\dir\</c>.</item>
/// <item>Every <c>%</c> becomes <c>%%cd:~,%</c>: cmd reads <c>%%</c> as a literal percent sign followed by
/// <c>%cd:~,%</c>, an empty substring of the always-defined CD variable, so no variable can be expanded (the same
/// technique the Rust standard library uses). This needs command extensions, so cmd is started with <c>/e:on</c>;
/// delayed expansion (<c>!NAME!</c>) is switched off with <c>/v:off</c>.</item>
/// </list>
/// </remarks>
internal static class WindowsCommandLine
{
    /// <summary>The arguments given to cmd.exe: options, then the whole command in one pair of outer quotes for /s.</summary>
    public static string CmdArguments(string program, IReadOnlyList<string> arguments, string outputLog) =>
        "/d /e:on /v:off /s /c \"" + CmdCommand(program, arguments, outputLog) + "\"";

    /// <summary>
    /// The command cmd.exe runs: the program and its arguments, standard output and error to
    /// <paramref name="outputLog"/>, standard input from NUL.
    /// </summary>
    public static string CmdCommand(string program, IReadOnlyList<string> arguments, string outputLog)
    {
        var line = new StringBuilder();
        line.Append(ForCmd(program));
        foreach (string argument in arguments)
        {
            line.Append(' ').Append(ForCmd(argument));
        }

        line.Append(" >").Append(ForCmd(outputLog)).Append(" 2>&1 <NUL");
        return line.ToString();
    }

    /// <summary>One argument quoted for the C runtime's parser (always quoted, even when it has no spaces).</summary>
    public static string Quote(string argument)
    {
        var quoted = new StringBuilder(argument.Length + 2);
        quoted.Append('"');
        int backslashes = 0;
        foreach (char c in argument)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }

            if (c == '"')
            {
                // Each backslash before a quote must be doubled, and the quote itself escaped.
                quoted.Append('\\', backslashes * 2 + 1).Append('"');
            }
            else
            {
                quoted.Append('\\', backslashes).Append(c);
            }

            backslashes = 0;
        }

        // Backslashes before the closing quote are doubled so they do not escape it.
        quoted.Append('\\', backslashes * 2).Append('"');
        return quoted.ToString();
    }

    /// <summary>An argument as it must appear on a cmd.exe command line.</summary>
    /// <exception cref="ArgumentException">The argument contains a double quote, a line break or NUL.</exception>
    public static string ForCmd(string argument)
    {
        if (argument.IndexOfAny(['"', '\r', '\n', '\0']) >= 0)
        {
            throw new ArgumentException(
                $"The argument '{argument.ReplaceLineEndings(" ")}' cannot be passed through cmd.exe safely: it contains a double quote, a line break or NUL.");
        }

        return Quote(argument).Replace("%", "%%cd:~,%", StringComparison.Ordinal);
    }
}
