namespace AgentBridge.Game;

/// <summary>
/// A copy of what the in-game console shows: log lines of every thread and the direct output of terminal
/// commands. The game offers no way to get the output of a command it runs, so the bridge keeps the recent lines
/// and hands out the ones that appeared while a command ran.
/// </summary>
internal static class ConsoleCapture
{
    private const int Capacity = 4000;
    private const int MaxLineLength = 4000;

    private static readonly object Gate = new();
    private static readonly Queue<Line> Lines = new();
    private static long _sequence;

    /// <summary>The number of the newest line; lines added later have higher numbers.</summary>
    internal static long Mark()
    {
        lock (Gate)
        {
            return _sequence;
        }
    }

    internal static void Append(string text)
    {
        if (text.Length > MaxLineLength)
        {
            text = text[..MaxLineLength] + "...";
        }

        int thread = Environment.CurrentManagedThreadId;
        lock (Gate)
        {
            Lines.Enqueue(new Line(++_sequence, thread, text.TrimEnd('\r', '\n', '\0')));
            while (Lines.Count > Capacity)
            {
                Lines.Dequeue();
            }
        }
    }

    /// <summary>Lines added after <paramref name="mark"/>, oldest first.</summary>
    /// <param name="thread">When set, only lines written by that thread: the output of a command just run on it.</param>
    internal static List<string> Since(long mark, int? thread = null)
    {
        var result = new List<string>();
        lock (Gate)
        {
            foreach (Line line in Lines)
            {
                if (line.Sequence > mark && (thread is null || line.Thread == thread))
                {
                    result.Add(line.Text);
                }
            }
        }

        return result;
    }

    internal static List<string> Tail(int count)
    {
        lock (Gate)
        {
            return Lines.Skip(Math.Max(0, Lines.Count - count)).Select(line => line.Text).ToList();
        }
    }

    private readonly record struct Line(long Sequence, int Thread, string Text);
}
