using System.Diagnostics;
using KsaAgent.Commands;

namespace KsaAgent.Processes;

/// <summary>
/// An exclusive lock on one instance, held while a command changes it (deploy, the start of a launch, stop), so
/// that two commands, for example the MCP server and a CLI call, never launch or deploy the same instance at once.
/// It is an open file with no sharing: Windows enforces that directly and .NET on Unix takes an advisory lock for
/// it, and the operating system releases it if the process dies.
/// </summary>
internal sealed class InstanceLock : IDisposable
{
    private readonly FileStream _file;

    private InstanceLock(FileStream file) => _file = file;

    public static InstanceLock Acquire(string path, TimeSpan wait)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new InstanceLock(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
            }
            catch (IOException) when (clock.Elapsed < wait)
            {
                Thread.Sleep(100);
            }
            catch (IOException)
            {
                throw new AgentException(ErrorCodes.Locked,
                    $"Another ksa-agent command is changing this instance (lock file {path}). Try again when it has finished.");
            }
        }
    }

    public void Dispose() => _file.Dispose();
}
