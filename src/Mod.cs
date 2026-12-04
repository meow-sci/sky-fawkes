using FallingStar.Runtime;
using HarmonyLib;
using StarMap.API;
using StarMap.API.Services;

namespace FallingStar;

/// <summary>
/// StarMap entry point. Hooks the "all mods loaded" moment itself (a postfix on <c>ModLibrary.LoadAll</c>), then
/// builds the runtime, installs the game hooks and adds the mod's entries to StarMap's Mods menu. Unload releases
/// menu entries, hooks and CPU state only: the GPU is torn down earlier, in the <c>Program.Dispose</c> prefix, while
/// the device still exists.
/// </summary>
[StarMapMod]
public sealed class Mod
{
    private const string ModId = "falling-star";
    private const string HarmonyId = "meow-sci.falling-star";
    private const string LoadHarmonyId = "meow-sci.falling-star.load";

    // The Mods menu is shared by every mod and keyed by label, so the labels carry the mod's name. It draws plain
    // items with no check mark, so the first one is worded as what a click does, not as a state.
    private const string EnabledMenuLabel = "falling-star: Toggle effect";
    private const string SettingsMenuLabel = "falling-star: Settings";

    private readonly IModMenuService _menu;
    private readonly List<IDisposable> _menuItems = new(2);
    private Harmony? _loadHarmony;
    private Harmony? _harmony;
    private ReentryRuntime? _runtime;
    private string _directory = Path.GetDirectoryName(typeof(Mod).Assembly.Location) ?? AppContext.BaseDirectory;

    /// <summary>StarMap (0.5 and later) creates the entry by constructor injection and supplies the menu service.</summary>
    public Mod(IModMenuService menu) => _menu = menu;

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

        if (_runtime is not null) AddMenuItems();
    }

    /// <summary>Adds "Toggle effect" and "Settings" to StarMap's Mods menu. They are added even when initialization
    /// failed, so the settings window that shows the fault can be opened again; "Toggle effect" then does nothing.</summary>
    private void AddMenuItems()
    {
        if (_menuItems.Count > 0) return;
        try
        {
            _menuItems.Add(_menu.AddModMenuItem(EnabledMenuLabel, () => OnMenuItem(static runtime => runtime.ToggleEnabled())));
            _menuItems.Add(_menu.AddModMenuItem(SettingsMenuLabel, () => OnMenuItem(static runtime => runtime.ToggleSettingsWindow())));
        }
        catch (Exception error)
        {
            RuntimeLog.Report("Could not add falling-star to the Mods menu", error);
        }

        if (_runtime is { } runtime) runtime.ModsMenuEntries = _menuItems.Count;
    }

    /// <summary>A Mods menu click. StarMap runs it inside its prefix on the game's menu bar, so nothing may escape.</summary>
    private void OnMenuItem(Action<ReentryRuntime> action)
    {
        try
        {
            if (_runtime is { } runtime) action(runtime);
        }
        catch (Exception error)
        {
            RuntimeLog.ReportOnce("Mods menu", error);
        }
    }

    private void RemoveMenuItems()
    {
        foreach (IDisposable item in _menuItems)
        {
            try
            {
                item.Dispose();
            }
            catch (Exception error)
            {
                RuntimeLog.Report("Removing a Mods menu entry failed", error);
            }
        }

        _menuItems.Clear();
        if (_runtime is { } runtime) runtime.ModsMenuEntries = 0;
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
        RemoveMenuItems();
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
