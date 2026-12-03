using System.Globalization;

namespace KsaAgent.Commands;

/// <summary>
/// Human-readable progress and diagnostics. It always writes to standard error (or a writer the caller supplies),
/// never to standard output: standard output carries exactly one JSON document in the CLI and only protocol
/// messages in the MCP server.
/// </summary>
internal sealed class ProgressLog
{
    private readonly TextWriter _writer;
    private readonly object _gate = new();

    public ProgressLog(TextWriter writer, bool quiet)
    {
        _writer = writer;
        Quiet = quiet;
    }

    /// <summary>A log that discards everything; for callers that only want the JSON result.</summary>
    public static ProgressLog Silent { get; } = new(TextWriter.Null, quiet: true);

    public bool Quiet { get; }

    public void Info(string message) => Write("", message, force: false);

    public void Warn(string message) => Write("warning: ", message, force: false);

    /// <summary>Errors are shown even with <c>--quiet</c>, because the JSON on standard output may not be read by a person.</summary>
    public void Error(string message) => Write("error: ", message, force: true);

    /// <summary>Passes through a line of a child process's output (a build), indented so it reads as nested.</summary>
    public void Child(string line) => Write("  | ", line, force: false);

    private void Write(string prefix, string message, bool force)
    {
        if (Quiet && !force)
        {
            return;
        }

        lock (_gate)
        {
            try
            {
                _writer.WriteLine(string.Create(CultureInfo.InvariantCulture, $"ksa-agent: {prefix}{message}"));
                _writer.Flush();
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException)
            {
                // A closed standard error must never fail the command itself.
            }
        }
    }
}
