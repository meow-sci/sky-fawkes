using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;

namespace AgentBridge.Core;

/// <summary>
/// Caps the game's frame rate from inside, so a game that is only waiting for the next command does not keep the
/// GPU at full load. There are two caps: one while commands run, and a much lower one after a few seconds without
/// any. The main thread waits at the end of a frame for whatever is left of the frame's time slot; a command
/// arriving ends an idle wait at once, so a low idle rate does not make the next command slow.
/// </summary>
/// <remarks>
/// The game caps the time step it simulates per frame, so below its minimum frame rate (30 by default) the
/// simulation runs slower than the wall clock. At the idle cap that is intended: the scene barely moves on while
/// nothing is looking at it.
/// </remarks>
internal sealed class FramePacer
{
    /// <summary>Frame-rate cap while commands run; 0 means uncapped.</summary>
    public const string ActiveEnv = "KSA_AGENT_FPS";

    /// <summary>Frame-rate cap once no command has run for <see cref="IdleAfterSeconds"/>; 0 means none.</summary>
    public const string IdleEnv = "KSA_AGENT_IDLE_FPS";

    private const double MaxFps = 1000.0;

    private readonly AutoResetEvent _wake = new(false);
    private long _lastActivity = Stopwatch.GetTimestamp();
    private long _frameStart = Stopwatch.GetTimestamp();
    private double _activeFps;
    private double _idleFps;
    private double _idleAfterSeconds = 3.0;
    private volatile bool _idle;
    private long _idleFrames;

    public double ActiveFps
    {
        get => Volatile.Read(ref _activeFps);
        set => Volatile.Write(ref _activeFps, Clean(value));
    }

    public double IdleFps
    {
        get => Volatile.Read(ref _idleFps);
        set => Volatile.Write(ref _idleFps, Clean(value));
    }

    public double IdleAfterSeconds
    {
        get => Volatile.Read(ref _idleAfterSeconds);
        set => Volatile.Write(ref _idleAfterSeconds, double.IsFinite(value) ? Math.Clamp(value, 0.0, 3600.0) : 3.0);
    }

    /// <summary>True when the last frame was paced at the idle rate.</summary>
    public bool Idle => _idle;

    /// <summary>
    /// Asked just before an idle wait: is a command waiting? Closes the gap in which one could arrive between the
    /// frame's command pump and the wait, and then sit there for a whole idle frame.
    /// </summary>
    public Func<bool>? HasWork { get; set; }

    /// <summary>Reads the two caps from the environment; values that are not numbers are ignored.</summary>
    public void ReadEnvironment(Func<string, string?> read)
    {
        if (TryParse(read(ActiveEnv), out double active))
        {
            ActiveFps = active;
        }

        if (TryParse(read(IdleEnv), out double idle))
        {
            IdleFps = idle;
        }
    }

    /// <summary>Any thread: a command arrived. Ends an idle wait and restarts the idle countdown.</summary>
    public void NoteActivity()
    {
        Interlocked.Exchange(ref _lastActivity, Stopwatch.GetTimestamp());
        _wake.Set();
    }

    /// <summary>
    /// Main thread, once at the end of every frame: waits out the rest of the frame's time slot.
    /// </summary>
    /// <param name="busy">A command is queued or running; the idle cap never applies then.</param>
    public void EndFrame(bool busy)
    {
        if (busy)
        {
            Interlocked.Exchange(ref _lastActivity, Stopwatch.GetTimestamp());
        }

        double sinceActivity = Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastActivity)).TotalSeconds;
        double idleFps = IdleFps;
        bool idle = !busy && idleFps > 0.0 && sinceActivity >= IdleAfterSeconds;
        double cap = idle ? idleFps : ActiveFps;
        _idle = idle;
        if (idle)
        {
            _idleFrames++;
        }

        if (cap > 0.0)
        {
            double remaining = 1.0 / cap - Stopwatch.GetElapsedTime(_frameStart).TotalSeconds;
            if (remaining > 0.0005)
            {
                if (idle)
                {
                    // A signal left over from a command that has already been served must not cut this wait short.
                    _wake.Reset();
                    if (!(HasWork?.Invoke() ?? false))
                    {
                        _wake.WaitOne(TimeSpan.FromSeconds(remaining));
                    }
                }
                else
                {
                    Thread.Sleep(TimeSpan.FromSeconds(remaining));
                }
            }
        }

        _frameStart = Stopwatch.GetTimestamp();
    }

    public JsonObject Status() => new()
    {
        ["fps"] = ActiveFps,
        ["idleFps"] = IdleFps,
        ["idleAfterSeconds"] = IdleAfterSeconds,
        ["idle"] = Idle,
        ["idleFrames"] = Interlocked.Read(ref _idleFrames),
    };

    /// <summary>Zero or less means no cap; a cap is kept between 1 and <see cref="MaxFps"/> so the game always visibly runs.</summary>
    private static double Clean(double value) => double.IsFinite(value) && value > 0.0 ? Math.Clamp(value, 1.0, MaxFps) : 0.0;

    private static bool TryParse(string? text, out double value)
    {
        value = 0.0;
        return !string.IsNullOrWhiteSpace(text) &&
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
            double.IsFinite(value) && value >= 0.0;
    }
}
