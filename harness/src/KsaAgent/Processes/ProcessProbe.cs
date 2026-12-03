using System.ComponentModel;
using System.Diagnostics;

namespace KsaAgent.Processes;

internal enum ProcessState
{
    /// <summary>The process runs and its start time matches the recorded one.</summary>
    Alive,

    /// <summary>No process has the id, or a different process now has it.</summary>
    Gone,

    /// <summary>A process has the id but its start time cannot be read, so it cannot be proven to be ours.</summary>
    Unknown,
}

/// <summary>
/// Liveness and identity of a recorded process. A process id alone is not an identity: ids are reused. The
/// controller records the process start time when it launches, and only treats a process as its own when the id
/// and the start time both match. Every call into <see cref="Process"/> is guarded, because reading another
/// process can throw on any operating system (access denied, the process exiting in between).
/// </summary>
internal static class ProcessProbe
{
    /// <summary>How far apart two readings of the same process's start time may be.</summary>
    public static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(2);

    /// <summary>The process's start time in UTC, or null when it is not running or the time cannot be read.</summary>
    public static DateTime? StartTimeUtc(int pid)
    {
        using Process? process = Open(pid);
        return process is null ? null : TryStartTime(process);
    }

    public static ProcessState Probe(int pid, DateTime recordedStartUtc)
    {
        if (pid <= 0)
        {
            return ProcessState.Gone;
        }

        if (ProcessLauncher.TryGetStarted(pid, out Process? own) && own is not null)
        {
            // Started by this process: the runtime knows exactly when it exits (and has reaped it).
            try
            {
                if (own.HasExited)
                {
                    return ProcessState.Gone;
                }
            }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception)
            {
                // Fall through to the general check.
            }
        }

        using Process? process = Open(pid);
        if (process is null)
        {
            return ProcessState.Gone;
        }

        try
        {
            if (process.HasExited)
            {
                return ProcessState.Gone;
            }
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // Not allowed to wait on it: decide by the start time alone.
        }

        DateTime? started = TryStartTime(process);
        if (started is null)
        {
            return ProcessState.Unknown;
        }

        return (started.Value - recordedStartUtc).Duration() <= Tolerance ? ProcessState.Alive : ProcessState.Gone;
    }

    /// <summary>True when a process with this id exists at all (used for endpoint files, which record no start time).</summary>
    public static bool Exists(int pid)
    {
        if (pid <= 0)
        {
            return false;
        }

        using Process? process = Open(pid);
        if (process is null)
        {
            return false;
        }

        try
        {
            return !process.HasExited;
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return true;
        }
    }

    /// <summary>
    /// Kills the process and its descendants, but only after proving it is the recorded process.
    /// </summary>
    /// <returns>Null on success (or when it was already gone); otherwise why it was not killed.</returns>
    public static string? KillTree(int pid, DateTime recordedStartUtc)
    {
        ProcessState state = Probe(pid, recordedStartUtc);
        if (state == ProcessState.Gone)
        {
            return null;
        }

        if (state == ProcessState.Unknown)
        {
            return $"process {pid} exists but its start time cannot be read, so it cannot be proven to be the game this instance launched; it was left alone";
        }

        using Process? process = Open(pid);
        if (process is null)
        {
            return null;
        }

        try
        {
            process.Kill(entireProcessTree: true);
            return null;
        }
        catch (InvalidOperationException)
        {
            // It exited between the check and the kill.
            return null;
        }
        catch (Exception error) when (error is Win32Exception or NotSupportedException or AggregateException)
        {
            return $"process {pid} could not be killed: {error.Message}";
        }
    }

    /// <summary>Waits until the recorded process is gone. True when it is gone within <paramref name="timeout"/>.</summary>
    public static bool WaitForExit(int pid, DateTime recordedStartUtc, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            if (Probe(pid, recordedStartUtc) == ProcessState.Gone)
            {
                return true;
            }

            if (clock.Elapsed >= timeout)
            {
                return false;
            }

            Thread.Sleep(100);
        }
    }

    private static Process? Open(int pid)
    {
        try
        {
            return Process.GetProcessById(pid);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    private static DateTime? TryStartTime(Process process)
    {
        try
        {
            return process.StartTime.ToUniversalTime();
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return null;
        }
    }
}
