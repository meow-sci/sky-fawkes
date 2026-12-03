using System.ComponentModel;
using System.Diagnostics;
using KsaAgent.Commands;

namespace KsaAgent.Processes;

/// <summary>How a short-lived child process ended.</summary>
/// <param name="ExitCode">The exit code, or null when it did not finish in time and was killed.</param>
/// <param name="Tail">The last lines of its combined output.</param>
internal sealed record ChildResult(int? ExitCode, IReadOnlyList<string> Tail, double Seconds);

/// <summary>
/// Runs a short-lived tool (a build, <c>dotnet --version</c>) to completion: argument array, no shell, output
/// passed line by line to the progress log and its last lines kept for error messages.
/// </summary>
/// <remarks>
/// The child gets an empty standard input and pipes for its output, never this process's own streams (in the MCP
/// server those carry the protocol). Waiting ends when the child exits, not when its output pipes close: build
/// tools leave server processes running that inherit the pipes, and waiting for end-of-file would hang until they
/// exit. Output still in flight is collected for a short grace period after the exit.
/// </remarks>
internal static class ChildProcess
{
    public static ChildResult Run(IReadOnlyList<string> command, string workingDirectory, ProgressLog log, TimeSpan timeout, int tailLines = 40, bool echo = true)
    {
        var info = new ProcessStartInfo(command[0])
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        // Builds then leave no MSBuild nodes or compiler servers behind holding the output pipes (MSBuild reads
        // environment variables as properties, so UseSharedCompilation reaches the compiler task).
        info.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        info.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        info.Environment["UseSharedCompilation"] = "false";
        foreach (string argument in command.Skip(1))
        {
            info.ArgumentList.Add(argument);
        }

        var tail = new Queue<string>();
        var gate = new object();
        // Not disposed: a lingering holder of the pipes may close them, and raise the end-of-output event, later.
        var outputDone = new ManualResetEventSlim(false);
        var errorDone = new ManualResetEventSlim(false);
        void OnLine(string? line, ManualResetEventSlim done)
        {
            if (line is null)
            {
                done.Set();
                return;
            }

            lock (gate)
            {
                tail.Enqueue(line);
                while (tail.Count > tailLines)
                {
                    tail.Dequeue();
                }
            }

            if (echo)
            {
                log.Child(line);
            }
        }

        var clock = Stopwatch.StartNew();
        using var process = new Process { StartInfo = info };
        process.OutputDataReceived += (_, e) => OnLine(e.Data, outputDone);
        process.ErrorDataReceived += (_, e) => OnLine(e.Data, errorDone);
        try
        {
            process.Start();
        }
        catch (Win32Exception error)
        {
            throw new AgentException(ErrorCodes.BuildFailed, $"'{command[0]}' could not be started ({error.Message}). Is it installed and on PATH?");
        }

        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        bool exited = process.WaitForExit(timeout);
        if (!exited)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception)
            {
                // It exited at the last moment.
            }
        }

        outputDone.Wait(TimeSpan.FromSeconds(2));
        errorDone.Wait(TimeSpan.FromSeconds(2));
        try
        {
            process.CancelOutputRead();
            process.CancelErrorRead();
        }
        catch (InvalidOperationException)
        {
            // Reading had already ended.
        }

        lock (gate)
        {
            return new ChildResult(exited ? process.ExitCode : null, [.. tail], clock.Elapsed.TotalSeconds);
        }
    }
}
