using System.Globalization;

namespace AgentBridge.Core;

/// <summary>
/// The bridge's own log: the console (which the game or its launcher may or may not keep), a file in the bridge's
/// state folder (always kept) and a ring of recent lines that the <c>bridge.log</c> command returns.
/// </summary>
internal static class BridgeLog
{
    private const string Prefix = "[agent-bridge] ";
    private const int RingSize = 400;
    private static readonly object Gate = new();
    private static readonly Queue<string> Ring = new();
    private static readonly HashSet<string> Sites = new(StringComparer.Ordinal);
    private static StreamWriter? _file;

    public static void OpenFile(string path)
    {
        lock (Gate)
        {
            try
            {
                _file?.Dispose();
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                _file = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _file = null;
                Console.WriteLine($"{Prefix}could not open {path}: {error.Message}");
            }
        }
    }

    public static void Close()
    {
        lock (Gate)
        {
            _file?.Dispose();
            _file = null;
        }
    }

    public static void Info(string message) => Write("INFO", message);

    public static void Warn(string message) => Write("WARN", message);

    public static void Error(string context, Exception error) => Write("ERROR", $"{context}: {error}");

    /// <summary>Logs the first failure of <paramref name="site"/> only: for code that runs every frame.</summary>
    public static void ErrorOnce(string site, Exception error)
    {
        lock (Gate)
        {
            if (!Sites.Add(site))
            {
                return;
            }
        }

        Write("ERROR", $"{site} failed (further failures here are not logged): {error}");
    }

    public static string[] Recent(int count)
    {
        lock (Gate)
        {
            string[] all = Ring.ToArray();
            return count >= all.Length ? all : all[^count..];
        }
    }

    private static void Write(string level, string message)
    {
        string line = $"{DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)} {level} {message}";
        lock (Gate)
        {
            Ring.Enqueue(line);
            while (Ring.Count > RingSize)
            {
                Ring.Dequeue();
            }

            try
            {
                _file?.WriteLine(line);
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException)
            {
                _file = null;
            }
        }

        Console.WriteLine(Prefix + level + " " + message);
    }
}
