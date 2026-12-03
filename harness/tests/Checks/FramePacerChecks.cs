using System.Diagnostics;
using AgentBridge.Core;

namespace KsaAgent.Checks;

/// <summary>The frame-rate caps, timed against the real clock with wide margins.</summary>
public static class FramePacerChecks
{
    public static void Run(CheckRunner checks)
    {
        var pacer = new FramePacer();
        checks.Equal(pacer.ActiveFps, 0.0, "pacer: no cap until one is set");

        pacer.ActiveFps = -5;
        checks.Equal(pacer.ActiveFps, 0.0, "pacer: a negative cap means none");
        pacer.ActiveFps = double.NaN;
        checks.Equal(pacer.ActiveFps, 0.0, "pacer: a cap that is not a number means none");
        pacer.ActiveFps = 0.2;
        checks.Equal(pacer.ActiveFps, 1.0, "pacer: a cap is at least one frame a second");

        var values = new Dictionary<string, string?> { [FramePacer.ActiveEnv] = "50", [FramePacer.IdleEnv] = "2" };
        pacer.ReadEnvironment(name => values.GetValueOrDefault(name));
        checks.Check(pacer.ActiveFps == 50.0 && pacer.IdleFps == 2.0, "pacer: reads both caps from the environment");
        values[FramePacer.ActiveEnv] = "fast";
        values[FramePacer.IdleEnv] = null;
        pacer.ReadEnvironment(name => values.GetValueOrDefault(name));
        checks.Check(pacer.ActiveFps == 50.0 && pacer.IdleFps == 2.0, "pacer: ignores environment values that are not numbers");

        // Working cap: five frames at 50 a second span at least four 20 ms slots.
        pacer.IdleAfterSeconds = 3600;
        pacer.EndFrame(busy: true);
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < 4; i++)
        {
            pacer.EndFrame(busy: true);
        }

        double paced = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        checks.Check(paced is >= 70 and < 1000, "pacer: the working cap spaces frames out", $"4 frames took {paced:0} ms");
        checks.Check(!pacer.Idle, "pacer: frames with work are never idle frames");

        // Idle cap: applies once nothing has happened for the idle delay, and a command ends the wait at once.
        pacer.IdleAfterSeconds = 0;
        pacer.EndFrame(busy: false);
        var waker = new Thread(() =>
        {
            Thread.Sleep(60);
            pacer.NoteActivity();
        });
        start = Stopwatch.GetTimestamp();
        waker.Start();
        pacer.EndFrame(busy: false);
        double woken = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        waker.Join();
        checks.Check(pacer.Idle, "pacer: an idle frame is reported as idle");
        checks.Check(woken is >= 40 and < 400, "pacer: a command ends an idle wait early", $"waited {woken:0} ms of a 500 ms slot");

        // A command that is already waiting must not be made to wait for an idle slot.
        pacer.HasWork = () => true;
        pacer.EndFrame(busy: false);
        start = Stopwatch.GetTimestamp();
        pacer.EndFrame(busy: false);
        double skipped = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        checks.Check(skipped < 200, "pacer: no idle wait while a command is queued", $"waited {skipped:0} ms");

        // No caps: no waiting at all.
        pacer.HasWork = null;
        pacer.ActiveFps = 0;
        pacer.IdleFps = 0;
        start = Stopwatch.GetTimestamp();
        for (int i = 0; i < 20; i++)
        {
            pacer.EndFrame(busy: i % 2 == 0);
        }

        checks.Check(Stopwatch.GetElapsedTime(start).TotalMilliseconds < 100, "pacer: without caps frames are not delayed");
        checks.Check(!pacer.Idle, "pacer: without an idle cap nothing is idle");
    }
}
