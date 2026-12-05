using SkyFawkes.Runtime;
using HarmonyLib;
using StarMap.API;

namespace SkyFawkes;

/// <summary>
/// StarMap entry point. Hooks the "all mods loaded" moment itself (a postfix on <c>ModLibrary.LoadAll</c>), then
/// builds the runtime and installs the game hooks and the menu hook. Unload releases hooks and CPU state only: the
/// GPU is torn down earlier, in the <c>Program.Dispose</c> prefix, while the device still exists.
/// </summary>
[StarMapMod]
public sealed class Mod
{
    private const string ModId = "sky-fawkes";
    private const string HarmonyId = "meow-sci.sky-fawkes";
    private const string LoadHarmonyId = "meow-sci.sky-fawkes.load";
    private const string MenuHarmonyId = "meow-sci.sky-fawkes.menu";

    private Harmony? _loadHarmony;
    private Harmony? _harmony;
    private Harmony? _menuHarmony;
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
            RuntimeLog.Report("Could not hook mod loading; sky-fawkes is inactive", error);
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

        if (_runtime is not null) InstallMenu(_runtime);
    }

    /// <summary>Hooks the mod's menu into the game's menu bar. It is installed even when initialization failed, so
    /// the settings window that shows the fault can be opened again; "Enabled" is then greyed out.</summary>
    private void InstallMenu(ReentryRuntime runtime)
    {
        if (_menuHarmony is not null) return;
        try
        {
            _menuHarmony = new Harmony(MenuHarmonyId);
            MenuHooks.Install(_menuHarmony);
            MenuHooks.Runtime = runtime;
            runtime.MenuInstalled = true;
        }
        catch (Exception error)
        {
            RuntimeLog.Report("Could not add the Sky Fawkes menu", error);
            _menuHarmony?.UnpatchAll(MenuHarmonyId);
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
            MenuHooks.Runtime = null;
            _harmony?.UnpatchAll(HarmonyId);
            _menuHarmony?.UnpatchAll(MenuHarmonyId);
            _loadHarmony?.UnpatchAll(LoadHarmonyId);
            _runtime = null;
            _harmony = null;
            _menuHarmony = null;
            _loadHarmony = null;
        }
    }
}
