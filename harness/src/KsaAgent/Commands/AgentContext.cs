using KsaAgent.Configuration;
using KsaAgent.Deployment;
using KsaAgent.Video;

namespace KsaAgent.Commands;

/// <summary>Where StarMap is started and how: the program, its arguments, folder and environment changes.</summary>
/// <param name="Environment">Changes to the inherited environment; a null value removes the variable.</param>
internal sealed record LaunchPlan(string FileName, IReadOnlyList<string> Arguments, string WorkingDirectory, IReadOnlyDictionary<string, string?> Environment, string HostKind);

internal sealed record LaunchOptions(
    string? Profile = null,
    string? Load = null,
    string Wait = "ready",
    double? TimeoutSeconds = null,
    bool Build = false,
    bool Deploy = false,
    bool Startup = true,
    IReadOnlyList<string>? ExtraArgs = null);

internal sealed record ShotOptions(string? Out = null, bool Ui = false, bool Hud = false, int? Scale = null, int MaxWidth = 1280, int? WarmFrames = null);

internal sealed record LogsOptions(string Source = "all", int Tail = 60, string? Grep = null, bool SinceLaunch = false);

/// <summary>
/// Everything a command needs: the loaded configuration, the paths derived from it, the progress log and the few
/// services that are replaced in the checks (the downloader, the operating system's name, the game search folders
/// and the program that stands in for StarMap).
/// </summary>
internal sealed class AgentContext
{
    public required AgentConfig Config { get; init; }

    public required AgentLayout Layout { get; init; }

    public required ProgressLog Log { get; init; }

    /// <summary>Reads environment variables; the checks pass their own.</summary>
    public required Func<string, string?> Environment { get; init; }

    /// <summary>The folder relative paths on the command line are resolved against.</summary>
    public required string WorkingDirectory { get; init; }

    public IDownloader Downloader { get; init; } = new HttpDownloader();

    public string Os { get; init; } = HostResolver.CurrentOs;

    /// <summary>Folders searched for the game after the walk-up search; null means the operating system's usual ones.</summary>
    public IReadOnlyList<string>? GameFolders { get; init; }

    /// <summary>Rewrites the launch plan just before the process starts; the checks use it to start a stand-in game.</summary>
    public Func<LaunchPlan, LaunchPlan>? PlanOverride { get; init; }

    /// <summary>OBS and ffmpeg on this system; the checks pass a stand-in. Null means the real system.</summary>
    public IVideoHost? VideoHost { get; init; }

    /// <summary>The video commands' way to OBS and ffmpeg.</summary>
    public IVideoHost Video => VideoHost ?? new SystemVideoHost(Os, Environment);

    /// <summary>Loads the configuration found from <paramref name="workingDirectory"/> (or the given file).</summary>
    /// <param name="instance">The <c>--instance</c> option; it wins over the configuration and KSA_AGENT_INSTANCE.</param>
    public static AgentContext Load(string? configFile, string? instance, string workingDirectory, ProgressLog log, Func<string, string?>? environment = null)
    {
        Func<string, string?> env = environment ?? System.Environment.GetEnvironmentVariable;
        AgentConfig config = ConfigLoader.Load(configFile, workingDirectory, env);
        if (!string.IsNullOrWhiteSpace(instance))
        {
            if (!ConfigLoader.IsFolderName(instance.Trim()))
            {
                throw new AgentException(ErrorCodes.Usage, $"--instance \"{instance}\" is not a usable folder name.");
            }

            config = config with { Instance = instance.Trim(), InstanceSource = "--instance" };
        }

        return new AgentContext
        {
            Config = config,
            Layout = new AgentLayout(config),
            Log = log,
            Environment = env,
            WorkingDirectory = workingDirectory,
        };
    }

    /// <summary>A path given by the user, made absolute against <see cref="WorkingDirectory"/>.</summary>
    public string Resolve(string path) => Path.GetFullPath(path, WorkingDirectory);
}
