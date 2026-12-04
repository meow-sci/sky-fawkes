using HarmonyLib;
using KSA;

namespace SkyFawkes.Runtime;

/// <summary>
/// The mod's menu, drawn from a postfix on <c>Program.DrawProgramMenusHook()</c> (KSA/Program.cs:4479, public
/// instance, empty): the game calls it inside its menu bar after its own menus, as the place for mods to add
/// theirs, and StarMap draws its Mods menu from a prefix on the same method. The hook has a Harmony id of its own,
/// so it stays when the game hooks are removed after a failed initialization and the settings window that shows
/// the fault can still be opened.
/// </summary>
internal static class MenuHooks
{
    internal static ReentryRuntime? Runtime;

    internal static void Install(Harmony harmony)
    {
        ArgumentNullException.ThrowIfNull(harmony);
        var menus = AccessTools.Method(typeof(Program), nameof(Program.DrawProgramMenusHook), Type.EmptyTypes);
        if (menus is null || menus.IsStatic || menus.DeclaringType != typeof(Program))
            throw new MissingMethodException(typeof(Program).FullName, nameof(Program.DrawProgramMenusHook));
        harmony.Patch(menus, postfix: new HarmonyMethod(typeof(MenuHooks), nameof(AfterProgramMenus)));
    }

    private static void AfterProgramMenus()
    {
        try
        {
            Runtime?.DrawMenu();
        }
        catch (Exception error)
        {
            RuntimeLog.ReportOnce("Menu hook", error);
        }
    }
}
