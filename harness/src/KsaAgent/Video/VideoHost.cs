using System.Diagnostics;
using System.Text;
using KsaAgent.Commands;
using KsaAgent.Configuration;
using KsaAgent.Processes;

namespace KsaAgent.Video;

/// <summary>A running OBS: its process id and start time, which together identify it.</summary>
internal sealed record ObsProcess(int Pid, DateTime StartUtc);

/// <summary>
/// What the video commands need from the system besides the WebSocket: finding OBS and its configuration, finding,
/// starting and quitting its process, and finding ffmpeg. The checks replace it with a stand-in that runs a fake
/// obs-websocket server in their own process.
/// </summary>
internal interface IVideoHost
{
    ObsInstallation Locate(string configured);

    /// <summary>The running OBS, or null when none runs.</summary>
    ObsProcess? FindRunning(ObsInstallation obs);

    /// <summary>Starts OBS with the arguments, without waiting for it to be ready; returns its process once it is seen.</summary>
    ObsProcess Start(ObsInstallation obs, IReadOnlyList<string> arguments, string logFile, ProgressLog log);

    /// <summary>
    /// Asks OBS to quit as a person would and waits; kills it only when it is still there after the time limit.
    /// Only the given process is touched, and only after its start time proves it is still that process.
    /// </summary>
    /// <returns>How it ended: "quit", "killed" or "gone" (it was not running any more).</returns>
    string Quit(ObsInstallation obs, ObsProcess process, TimeSpan timeout, ProgressLog log);

    /// <summary>Whether OBS's program knows a command-line option (some exist only in some versions).</summary>
    bool SupportsArgument(ObsInstallation obs, string argument);

    /// <summary>ffmpeg or ffprobe: in the configured folder, on PATH, or in the system's usual folders; null when missing.</summary>
    string? FindTool(string name, string configured);
}

/// <summary>The real system.</summary>
/// <remarks>
/// <para><b>Starting.</b> On macOS OBS is started through Launch Services (<c>open -g -j -a OBS.app --args ...</c>),
/// never by running the program inside the bundle: the system attributes screen-recording permission to the
/// "responsible" process, and a program started directly from a terminal or from this controller would be
/// attributed to its parent, capturing black frames or raising a permission prompt that nobody answers. Elsewhere
/// the program is started detached, in its own folder (OBS on Windows finds its data relative to it).</para>
/// <para><b>Quitting.</b> There is no WebSocket request that quits OBS. On macOS and Linux it gets SIGTERM, which it
/// handles by closing as if its window had been closed (saving its settings and removing its crash marker); on
/// Windows <c>taskkill</c> without <c>/F</c> sends its windows the close message. Killing is the last resort,
/// because a killed OBS shows a "safe mode?" dialog at its next start.</para>
/// </remarks>
internal sealed class SystemVideoHost(string os, Func<string, string?> environment) : IVideoHost
{
    public ObsInstallation Locate(string configured) =>
        ObsLocator.Locate(os, configured, environment, File.Exists, Directory.Exists, ReadTextOrNull);

    public ObsProcess? FindRunning(ObsInstallation obs)
    {
        Process[] processes;
        try
        {
            processes = Process.GetProcessesByName(obs.ProcessName);
        }
        catch (Exception error) when (error is InvalidOperationException or PlatformNotSupportedException)
        {
            return null;
        }

        ObsProcess? found = null;
        foreach (Process process in processes)
        {
            using (process)
            {
                try
                {
                    if (process.HasExited)
                    {
                        continue;
                    }

                    var candidate = new ObsProcess(process.Id, process.StartTime.ToUniversalTime());
                    if (found is null || candidate.StartUtc < found.StartUtc)
                    {
                        found = candidate;
                    }
                }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    // It exited while being looked at, or cannot be read: not one to drive.
                }
            }
        }

        return found;
    }

    public ObsProcess Start(ObsInstallation obs, IReadOnlyList<string> arguments, string logFile, ProgressLog log)
    {
        DateTime asked = DateTime.UtcNow;
        if (os == HostResolver.MacOs && obs.App is not null)
        {
            // -g: do not bring it to the front; -j: launch it hidden.
            ChildResult opened = ChildProcess.Run(["/usr/bin/open", "-g", "-j", "-a", obs.App, "--args", .. arguments], Path.GetTempPath(), log, TimeSpan.FromSeconds(30), echo: false);
            if (opened.ExitCode != 0)
            {
                throw new AgentException(ErrorCodes.LaunchFailed, $"'open -a {obs.App}' failed: {string.Join(" ", opened.Tail)}");
            }
        }
        else
        {
            ProcessLauncher.Start(new LaunchRequest(obs.Executable!, arguments, Path.GetDirectoryName(obs.Executable!)!, new Dictionary<string, string?>(), logFile));
        }

        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(30))
        {
            if (FindRunning(obs) is { } process && process.StartUtc >= asked - ProcessProbe.Tolerance)
            {
                return process;
            }

            Thread.Sleep(200);
        }

        throw new AgentException(ErrorCodes.LaunchFailed, $"OBS was started, but no {obs.ProcessName} process appeared within 30 s.");
    }

    public string Quit(ObsInstallation obs, ObsProcess process, TimeSpan timeout, ProgressLog log)
    {
        if (ProcessProbe.Probe(process.Pid, process.StartUtc) == ProcessState.Gone)
        {
            return "gone";
        }

        string[] ask = os == HostResolver.Windows
            ? [Path.Combine(Environment.SystemDirectory, "taskkill.exe"), "/PID", process.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture)]
            : ["/bin/kill", "-TERM", process.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture)];
        ChildResult asked = ChildProcess.Run(ask, Path.GetTempPath(), log, TimeSpan.FromSeconds(15), echo: false);
        if (asked.ExitCode != 0)
        {
            log.Warn($"asking OBS to quit failed ({string.Join(" ", asked.Tail)}); it is killed if it does not exit");
        }

        if (ProcessProbe.WaitForExit(process.Pid, process.StartUtc, timeout))
        {
            return "quit";
        }

        log.Warn($"OBS did not exit within {timeout.TotalSeconds:0} s; killing it (it will offer safe mode at its next start)");
        string? refused = ProcessProbe.KillTree(process.Pid, process.StartUtc);
        if (refused is not null)
        {
            throw new AgentException(ErrorCodes.KillRefused, $"OBS did not quit and was not killed: {refused}");
        }

        return ProcessProbe.WaitForExit(process.Pid, process.StartUtc, TimeSpan.FromSeconds(10))
            ? "killed"
            : throw new AgentException(ErrorCodes.Timeout, $"OBS (process {process.Pid}) was killed but has not exited after 10 s.");
    }

    public bool SupportsArgument(ObsInstallation obs, string argument)
    {
        if (obs.Executable is null)
        {
            return false;
        }

        try
        {
            byte[] needle = Encoding.ASCII.GetBytes(argument + "\0");
            byte[] program = File.ReadAllBytes(obs.Executable);
            return program.AsSpan().IndexOf(needle) >= 0 || program.AsSpan().IndexOf(Encoding.ASCII.GetBytes(argument + ":")) >= 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public string? FindTool(string name, string configured) => FfmpegTools.Find(name, os, configured, environment, File.Exists);

    private static string? ReadTextOrNull(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
