using HarmonyLib;
using KSA;

namespace FallingStar.Runtime;

/// <summary>
/// The "all mods loaded" moment, taken from our own postfix on <c>ModLibrary.LoadAll(IContentLoadProgress?)</c>
/// (KSA/ModLibrary.cs:553, public static) because StarMap up to 0.5.2 cannot forward AllModsLoaded on this build.
/// </summary>
internal static class LoadHooks
{
    private static Action? _complete;
    private static bool _completed;

    internal static void Install(Harmony harmony, Action complete)
    {
        ArgumentNullException.ThrowIfNull(harmony);
        ArgumentNullException.ThrowIfNull(complete);
        var load = AccessTools.Method(typeof(ModLibrary), nameof(ModLibrary.LoadAll), [typeof(IContentLoadProgress)]);
        if (load is null || !load.IsStatic || load.DeclaringType != typeof(ModLibrary))
            throw new MissingMethodException(typeof(ModLibrary).FullName, nameof(ModLibrary.LoadAll));
        _complete = complete;
        _completed = false;
        harmony.Patch(load, postfix: new HarmonyMethod(typeof(LoadHooks), nameof(AfterLoadAll)));
    }

    private static void AfterLoadAll(bool __runOriginal)
    {
        try
        {
            if (!__runOriginal || _completed) return;
            _completed = true;
            _complete?.Invoke();
        }
        catch (Exception error)
        {
            RuntimeLog.Report("All-mods-loaded handler failed", error);
        }
    }
}
