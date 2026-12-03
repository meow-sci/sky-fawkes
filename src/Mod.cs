using FallingStar.Runtime;
using HarmonyLib;
using StarMap.API;

namespace FallingStar;

/// <summary>
/// StarMap entry point. Hooks the "all mods loaded" moment itself (a postfix on <c>ModLibrary.LoadAll</c>), then
/// builds the runtime and installs the game hooks. Unload releases hooks and CPU state only: the GPU is torn down
/// earlier, in the <c>Program.Dispose</c> prefix, while the device still exists.
/// </summary>
[StarMapMod]
public sealed class Mod
{
    private const string ModId = "falling-star";
    private const string HarmonyId = "meow-sci.falling-star";
    private const string LoadHarmonyId = "meow-sci.falling-star.load";

    private Harmony? _loadHarmony;
    private Harmony? _harmony;
    private ReentryRuntime? _runtime;
    private string _directory = Path.GetDirectoryName(typeof(Mod).Assembly.Location) ?? AppContext.BaseDirectory;

    [StarMapBeforeMain]
    public void BeforeMain()
    {
        if (_loadHarmony is not null) return;
        try
        {
            _loadHarmony = new Harmony(LoadHarmonyId);
            LoadHooks.Install(_loadHarmony, AllModsLoaded);
        }
        catch (Exception error)
        {
            RuntimeLog.Report("Could not hook mod loading; falling-star is inactive", error);
            _loadHarmony?.UnpatchAll(LoadHarmonyId);
        }
    }

    private void AllModsLoaded()
    {
        if (_runtime is not null) return;
        try
        {
            _directory = KSA.ModLibrary.Find(ModId)?.DirectoryPath ?? _directory;
            _runtime = new ReentryRuntime(_directory);
            _harmony = new Harmony(HarmonyId);
            _runtime.Initialize(_harmony);
            RuntimeLog.Info("Ready.");
        }
        catch (Exception error)
        {
            RuntimeLog.Report("Initialization failed", error);
            _runtime?.SetInitializationFault(error.Message);
            _harmony?.UnpatchAll(HarmonyId);
        }
    }

    [StarMapAfterGui]
    public void AfterGui(double dt)
    {
        try
        {
            _runtime?.DrawUi();
        }
        catch (Exception error)
        {
            RuntimeLog.ReportOnce("Settings window", error);
        }
    }

    [StarMapUnload]
    public void Unload()
    {
        try
        {
            _runtime?.Unload();
        }
        catch (Exception error)
        {
            RuntimeLog.Report("Unload cleanup failed", error);
        }
        finally
        {
            GameHooks.Runtime = null;
            _harmony?.UnpatchAll(HarmonyId);
            _loadHarmony?.UnpatchAll(LoadHarmonyId);
            _runtime = null;
            _harmony = null;
            _loadHarmony = null;
        }
    }
}
