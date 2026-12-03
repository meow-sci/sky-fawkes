using System.Text.Json.Nodes;
using KSA;

namespace AgentBridge.Game;

/// <summary>
/// Optional indestructibility for test runs. A test of what an entry looks like wants the vehicle to survive loads
/// that would normally break it up; a test of the break-up wants the opposite, so this is off until asked for.
/// Events that were held back are kept so a run can still tell that the vehicle would have been lost.
/// </summary>
internal static class Protection
{
    private const int Remembered = 32;

    /// <summary>The game raises a failing part's event again every step; repeats this close together are one entry.</summary>
    private const double SameEventSeconds = 2.0;

    private static readonly object Gate = new();
    private static readonly List<Entry> Prevented = [];

    internal static volatile bool Enabled;

    /// <summary>Called from the game's destruction and part-failure events; false stops the event.</summary>
    internal static bool Allow(Vehicle? vehicle, string what)
    {
        if (!Enabled)
        {
            return true;
        }

        string id = vehicle?.Id ?? "?";
        double now = Universe.GetElapsedSeconds();
        lock (Gate)
        {
            for (int i = Prevented.Count - 1; i >= 0; i--)
            {
                Entry known = Prevented[i];
                if (known.Vehicle == id && known.Event == what && Math.Abs(now - known.Last) <= SameEventSeconds)
                {
                    known.Count++;
                    known.Last = now;
                    return false;
                }
            }

            Prevented.Add(new Entry { Vehicle = id, Event = what, First = now, Last = now, Count = 1 });
            if (Prevented.Count > Remembered)
            {
                Prevented.RemoveAt(0);
            }
        }

        return false;
    }

    internal static JsonArray PreventedEvents(bool clear)
    {
        lock (Gate)
        {
            var list = new JsonArray();
            foreach (Entry entry in Prevented)
            {
                list.Add(new JsonObject
                {
                    ["vehicle"] = entry.Vehicle,
                    ["event"] = entry.Event,
                    ["count"] = entry.Count,
                    ["firstSimTime"] = Math.Round(entry.First, 3),
                    ["lastSimTime"] = Math.Round(entry.Last, 3),
                });
            }

            if (clear)
            {
                Prevented.Clear();
            }

            return list;
        }
    }

    private sealed class Entry
    {
        public required string Vehicle { get; init; }

        public required string Event { get; init; }

        public double First { get; init; }

        public double Last { get; set; }

        public int Count { get; set; }
    }
}
