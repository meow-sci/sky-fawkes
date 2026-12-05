using System.Reflection;
using Brutal.VulkanApi;
using HarmonyLib;
using KSA;

namespace SkyFawkes.Runtime;

/// <summary>
/// Harmony prefixes and postfixes on the game (no transpilers). Every target is resolved before anything is
/// patched, so a missing or changed target patches nothing and fails initialization with its name. Every hook body
/// catches its own exceptions and reports once per site; nothing reaches the game loop.
/// </summary>
/// <remarks>Targets, all verified against the 2026.11.25.5949 decomp:
/// <list type="bullet">
/// <item><c>Program.OnFrameEditor(double dtPlayer)</c>, private instance, KSA/Program.cs:2938: runs every frame
/// (flight and editor) after the simulation hand-off and before rendering. Postfix: frame update.</item>
/// <item><c>Program.UpdateRenderingResources(int frameIndex)</c>, public instance, :4769, called from Render (:2840).
/// Prefix: point lights.</item>
/// <item><c>PartModelGlass.Shared.WriteCommandsColor(CommandBuffer commandBuffer, IViewport viewport, int
/// frameIndex)</c>, public static, KSA/PartModelGlass.cs:346, called once a frame from Program.RenderGame (:5403) for
/// the main view, after the atmosphere, clouds and exhausts and before the window glass. Prefix: the plasma draws of
/// the main view when it is from inside a vehicle (IVA), so that the glass, which writes depth, covers them instead of
/// hiding them.</item>
/// <item><c>SuperMeshRenderSystem.RenderTranslucencyPass(IViewport viewport, CommandBuffer commandBuffer, bool
/// useCustomRenderPass)</c>, public instance, KSA/SuperMeshRenderSystem.cs:456. Postfix: plasma draws of every view
/// but a main view that the glass prefix drew in the same frame.</item>
/// <item><c>Program.OnGameLoaded()</c>, public static, :2970 (called from UncompressedSave.ApplyLoaded). Postfix:
/// forget per-world state.</item>
/// <item><c>Program.Dispose()</c>, public override, :1475. Prefix: GPU teardown while the device still lives.</item>
/// <item><c>SaveSystemRestart.RestartInto(string saveName, string systemId)</c>, public static,
/// KSA/SaveSystemRestart.cs:23 (relaunches through a new process). Prefix: flush settings.</item>
/// </list></remarks>
internal static class GameHooks
{
    internal static ReentryRuntime? Runtime;

    internal static void Install(Harmony harmony)
    {
        ArgumentNullException.ThrowIfNull(harmony);
        MethodInfo frame = Require(typeof(Program), "OnFrameEditor", isStatic: false, typeof(double));
        MethodInfo resources = Require(typeof(Program), nameof(Program.UpdateRenderingResources), isStatic: false, typeof(int));
        MethodInfo glass = Require(typeof(PartModelGlass.Shared), nameof(PartModelGlass.Shared.WriteCommandsColor), isStatic: true,
            typeof(CommandBuffer), typeof(IViewport), typeof(int));
        MethodInfo translucency = Require(typeof(SuperMeshRenderSystem), nameof(SuperMeshRenderSystem.RenderTranslucencyPass),
            isStatic: false, typeof(IViewport), typeof(CommandBuffer), typeof(bool));
        MethodInfo loaded = Require(typeof(Program), nameof(Program.OnGameLoaded), isStatic: true);
        MethodInfo dispose = Require(typeof(Program), nameof(Program.Dispose), isStatic: false);
        MethodInfo restart = Require(typeof(SaveSystemRestart), nameof(SaveSystemRestart.RestartInto), isStatic: true,
            typeof(string), typeof(string));

        harmony.Patch(frame, postfix: Hook(nameof(AfterFrame)));
        harmony.Patch(resources, prefix: Hook(nameof(BeforeRenderingResources)));
        harmony.Patch(glass, prefix: Hook(nameof(BeforeGlass)));
        harmony.Patch(translucency, postfix: Hook(nameof(AfterTranslucencyPass)));
        harmony.Patch(loaded, postfix: Hook(nameof(AfterGameLoaded)));
        harmony.Patch(dispose, prefix: Hook(nameof(BeforeProgramDispose)));
        harmony.Patch(restart, prefix: Hook(nameof(BeforeProcessRestart)));
    }

    private static HarmonyMethod Hook(string name) => new(typeof(GameHooks), name);

    private static MethodInfo Require(Type type, string name, bool isStatic, params Type[] parameters)
    {
        MethodInfo? method = AccessTools.Method(type, name, parameters);
        if (method is null || method.DeclaringType != type || method.IsStatic != isStatic)
        {
            string signature = $"{(isStatic ? "static " : "")}{type.FullName}.{name}({string.Join(", ", parameters.Select(p => p.Name))})";
            throw new MissingMethodException($"sky-fawkes needs {signature}, which this game build does not provide.");
        }

        return method;
    }

    private static void AfterFrame(double dtPlayer)
    {
        try
        {
            Runtime?.Frame(dtPlayer);
        }
        catch (Exception error)
        {
            RuntimeLog.ReportOnce("Frame hook", error);
        }
    }

    private static void BeforeRenderingResources()
    {
        try
        {
            Runtime?.SubmitLights();
        }
        catch (Exception error)
        {
            RuntimeLog.ReportOnce("Light hook", error);
        }
    }

    private static void BeforeGlass(CommandBuffer commandBuffer, IViewport viewport)
    {
        try
        {
            Runtime?.DrawBeforeGlass(viewport, commandBuffer);
        }
        catch (Exception error)
        {
            RuntimeLog.ReportOnce("Draw hook", error);
        }
    }

    private static void AfterTranslucencyPass(IViewport viewport, CommandBuffer commandBuffer, bool useCustomRenderPass)
    {
        try
        {
            Runtime?.Draw(viewport, commandBuffer, useCustomRenderPass);
        }
        catch (Exception error)
        {
            RuntimeLog.ReportOnce("Draw hook", error);
        }
    }

    private static void AfterGameLoaded()
    {
        try
        {
            Runtime?.ResetWorld();
        }
        catch (Exception error)
        {
            RuntimeLog.ReportOnce("World reset", error);
        }
    }

    private static void BeforeProgramDispose()
    {
        try
        {
            Runtime?.Shutdown();
        }
        catch (Exception error)
        {
            RuntimeLog.ReportOnce("Shutdown", error);
        }
    }

    private static void BeforeProcessRestart()
    {
        try
        {
            Runtime?.FlushSettings();
        }
        catch (Exception error)
        {
            RuntimeLog.ReportOnce("Saving settings before restart", error);
        }
    }
}
