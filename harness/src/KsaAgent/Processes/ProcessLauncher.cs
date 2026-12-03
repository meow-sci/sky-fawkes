using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using KsaAgent.Commands;
using KsaAgent.Configuration;

namespace KsaAgent.Processes;

/// <summary>What to start, where, with which environment, and where its output goes.</summary>
/// <param name="Environment">Changes to the inherited environment; a null value removes the variable.</param>
internal sealed record LaunchRequest(
    string FileName,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    IReadOnlyDictionary<string, string?> Environment,
    string OutputLog);

/// <summary>A started process.</summary>
/// <param name="Pid">The started process. On Unix it is the game itself; on Windows it is cmd.exe.</param>
/// <param name="GameIsPid">True when <see cref="Pid"/> is the game's own process.</param>
/// <param name="Strategy">How it was started, for the run record.</param>
internal sealed record LaunchedProcess(int Pid, DateTime StartUtc, bool GameIsPid, string Strategy, IReadOnlyList<string> CommandLine);

/// <summary>
/// Starts the game so that it outlives the controller, writes its standard output and error to a log file, reads
/// an empty standard input, and never holds the controller's own standard streams. The last point matters: an
/// agent runs the controller with captured pipes and waits until every holder of those pipes has closed them, so
/// a game that inherited them would block the agent until the game exits. This is the only place where the
/// platforms differ.
/// </summary>
/// <remarks>
/// <para><b>Unix (Linux and macOS).</b> <c>/bin/sh -c 'exec "$0" "$@" &gt;"$KSA_AGENT_STDOUT" 2&gt;&amp;1 &lt;/dev/null' host args...</c>.
/// The program and its arguments are positional parameters and the log path travels in the environment, so
/// nothing is quoted by hand. <c>exec</c> replaces the shell, so the started process id is the game's. The shell
/// is given pipes to this process (closed immediately) rather than this process's own streams, so even during the
/// moment before <c>exec</c> nothing holds the caller's pipes. On Linux, when <c>setsid</c> is on PATH it is put in
/// front of the program: the game then runs in its own session, so closing the terminal that ran the controller
/// does not send it SIGHUP (setsid does not fork here, because the shell is not a process group leader, so the
/// process id stays the game's). macOS has no setsid program and the game simply stays in the controller's
/// process group, which is harmless once the controller has exited.</para>
/// <para><b>Windows.</b> <c>cmd.exe /d /e:on /v:off /s /c ""host" "arg" ... &gt;"log" 2&gt;&amp;1 &lt;NUL"</c>, quoted by
/// <see cref="WindowsCommandLine"/>, with no console window. cmd.exe's own standard streams are pipes to this
/// process, closed immediately. Windows children inherit every inheritable handle, not just the three standard
/// ones, so this process's own standard handles are first marked not inheritable; otherwise cmd.exe and then the
/// game would hold the caller's pipes. The recorded process id is cmd.exe's; the game's id comes later from the
/// bridge's endpoint file.</para>
/// </remarks>
internal static class ProcessLauncher
{
    /// <summary>The Unix script: exec the program with all three standard streams redirected.</summary>
    public const string UnixScript = "exec \"$0\" \"$@\" >\"$KSA_AGENT_STDOUT\" 2>&1 </dev/null";

    public const string OutputVariable = "KSA_AGENT_STDOUT";

    /// <summary>
    /// Processes started by this process, kept referenced so the runtime keeps watching them: it then reaps them when
    /// they exit, and an exited child never lingers as a zombie that would look alive to <see cref="ProcessProbe"/>.
    /// </summary>
    private static readonly ConcurrentDictionary<int, Process> Started = new();

    public static LaunchedProcess Start(LaunchRequest request)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(request.OutputLog)!);
        return OperatingSystem.IsWindows() ? StartWindows(request) : StartUnix(request);
    }

    internal static bool TryGetStarted(int pid, out Process? process) => Started.TryGetValue(pid, out process);

    private static LaunchedProcess StartUnix(LaunchRequest request)
    {
        var info = new ProcessStartInfo("/bin/sh") { WorkingDirectory = request.WorkingDirectory };
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add(UnixScript);
        string? setsid = OperatingSystem.IsLinux()
            ? HostResolver.FindOnPath("setsid", HostResolver.Linux, Environment.GetEnvironmentVariable, File.Exists)
            : null;
        var commandLine = new List<string>();
        if (setsid is not null)
        {
            commandLine.Add(setsid);
        }

        commandLine.Add(request.FileName);
        commandLine.AddRange(request.Arguments);
        foreach (string argument in commandLine)
        {
            info.ArgumentList.Add(argument);
        }

        ApplyEnvironment(info, request.Environment);
        info.Environment[OutputVariable] = request.OutputLog;
        Process process = StartDetached(info);
        return new LaunchedProcess(process.Id, StartTime(process), true, setsid is null ? "sh-exec" : "sh-exec-setsid", commandLine);
    }

    private static LaunchedProcess StartWindows(LaunchRequest request)
    {
        string cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        string arguments;
        try
        {
            arguments = WindowsCommandLine.CmdArguments(request.FileName, request.Arguments, request.OutputLog);
        }
        catch (ArgumentException error)
        {
            throw new AgentException(ErrorCodes.LaunchFailed, error.Message);
        }

        var info = new ProcessStartInfo(cmd)
        {
            // Passed verbatim: cmd.exe does not parse its command line by the C runtime rules that ArgumentList targets.
            Arguments = arguments,
            WorkingDirectory = request.WorkingDirectory,
            CreateNoWindow = true,
        };
        ApplyEnvironment(info, request.Environment);
        KeepStandardHandlesFromChildren();
        Process process = StartDetached(info);
        return new LaunchedProcess(process.Id, StartTime(process), false, "cmd-redirect", [cmd, arguments]);
    }

    /// <summary>Starts with pipes for all three standard streams and closes this side of them at once.</summary>
    private static Process StartDetached(ProcessStartInfo info)
    {
        info.UseShellExecute = false;
        info.RedirectStandardInput = true;
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        Process process;
        try
        {
            process = Process.Start(info) ?? throw new AgentException(ErrorCodes.LaunchFailed, $"{info.FileName} did not start.");
        }
        catch (Win32Exception error)
        {
            throw new AgentException(ErrorCodes.LaunchFailed, $"{info.FileName} could not be started: {error.Message}");
        }

        process.StandardInput.Close();
        process.StandardOutput.Close();
        process.StandardError.Close();
        Started[process.Id] = process;
        return process;
    }

    private static void ApplyEnvironment(ProcessStartInfo info, IReadOnlyDictionary<string, string?> changes)
    {
        foreach ((string name, string? value) in changes)
        {
            if (value is null)
            {
                info.Environment.Remove(name);
            }
            else
            {
                info.Environment[name] = value;
            }
        }
    }

    private static DateTime StartTime(Process process)
    {
        try
        {
            return process.StartTime.ToUniversalTime();
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return DateTime.UtcNow;
        }
    }

    /// <summary>Marks this process's standard handles as not inheritable (Windows only; see the class remarks).</summary>
    private static void KeepStandardHandlesFromChildren()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        foreach (int which in new[] { StdInputHandle, StdOutputHandle, StdErrorHandle })
        {
            IntPtr handle = GetStdHandle(which);
            if (handle != IntPtr.Zero && handle != new IntPtr(-1))
            {
                // Failure (for example a console handle that cannot be changed) leaves the handle as it was.
                _ = SetHandleInformation(handle, HandleFlagInherit, 0);
            }
        }
    }

    private const int StdInputHandle = -10;
    private const int StdOutputHandle = -11;
    private const int StdErrorHandle = -12;
    private const uint HandleFlagInherit = 0x00000001;

    // Blittable signatures (the BOOL result as int), so no marshalling code and no unsafe code is needed.
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int which);

    [DllImport("kernel32.dll")]
    private static extern int SetHandleInformation(IntPtr handle, uint mask, uint flags);
}
