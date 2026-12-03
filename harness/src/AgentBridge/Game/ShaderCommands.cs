using System.Collections;
using System.Reflection;
using System.Text.Json.Nodes;
using AgentBridge.Core;
using Brutal.VulkanApi;
using HarmonyLib;
using KSA;
using KsaAgent.Protocol;
using static AgentBridge.Game.GameAccess;

namespace AgentBridge.Game;

/// <summary>
/// Recompiling shader assets while the game runs. A mod's shaders are compiled once, when the game loads its
/// assets, so without this every change to a shader costs a restart; with it, a change costs about a second and the
/// scene stays exactly as it was, which is what makes before-and-after pictures comparable.
/// </summary>
/// <remarks>
/// The game recompiles a shader asset in <c>ShaderReference.DoLoad</c>: compile the file, replace the module, destroy
/// the old one. A compile error throws before anything is replaced, so the old shader keeps drawing. The game's own
/// file watcher does the same but cannot resolve a mod's path, so it never serves a mod. Pipelines that were built
/// from the old module stay valid (Vulkan allows the module to go first) and keep drawing the old code: the owner of
/// the pipelines has to notice that the asset's module changed and rebuild them.
/// </remarks>
internal static class ShaderCommands
{
    private const int MostListed = 400;
    private const int SettleFrames = 2;

    private static readonly FieldInfo? AllFiles = AccessTools.Field(typeof(ModLibrary), "AllFiles");
    private static readonly MethodInfo? DoLoad = AccessTools.Method(typeof(ShaderReference), "DoLoad");

    private const string ModParam = "mod:string - only shader assets of this mod (its folder name, e.g. the id in its mod.toml)";
    private const string PrefixParam = "prefix:string - only shader assets whose id starts with this";
    private const string IdsParam = "ids:array - exactly these shader asset ids";

    [BridgeCommand(
        "shader.list",
        "The game's shader assets: id, mod, file, stage and whether a module is compiled. Filter by mod, id prefix or ids; unfiltered it lists the first few hundred of the game's own.",
        Params = [ModParam, PrefixParam, IdsParam])]
    public static object List(CommandContext context)
    {
        List<ShaderReference> shaders = Select(context, requireFilter: false);
        var list = new JsonArray();
        foreach (ShaderReference shader in shaders.Take(MostListed))
        {
            list.Add(Describe(shader));
        }

        return new JsonObject { ["count"] = shaders.Count, ["listed"] = list.Count, ["shaders"] = list };
    }

    [BridgeCommand(
        "shader.reload",
        "Recompiles shader assets from their files on disk, without restarting the game. A filter is required. A shader that does not compile keeps its old module and comes back with the compiler's message (file, line, error). Copy the changed files into the installed mod first ('ksa-agent deploy --build --force'). The game's own passes pick a new module up when they next build a pipeline; a mod that builds its own pipelines must rebuild them when the asset's module changes. Answers two frames later, so a picture taken next shows the result.",
        Params = [ModParam, PrefixParam, IdsParam])]
    public static IEnumerator<object?> Reload(CommandContext context)
    {
        LoadedSystem();
        if (DoLoad is null)
        {
            throw new BridgeException(BridgeProtocol.Errors.Failed, "This game build has no ShaderReference.DoLoad; shaders cannot be recompiled in place.");
        }

        List<ShaderReference> shaders = Select(context, requireFilter: true);
        if (shaders.Count == 0)
        {
            throw new BridgeException(BridgeProtocol.Errors.InvalidParams, "No shader asset matches. shader.list shows the ids and mods.");
        }

        var results = new JsonArray();
        int reloaded = 0;
        int failed = 0;
        foreach (ShaderReference shader in shaders)
        {
            JsonObject entry = Describe(shader);
            nint before = shader.Shader?.VkHandle ?? 0;
            string? error = Recompile(shader);
            nint after = shader.Shader?.VkHandle ?? 0;
            entry["ok"] = error is null;
            entry["changed"] = after != before;
            entry["compiled"] = after != 0;
            if (error is null)
            {
                reloaded++;
            }
            else
            {
                failed++;
                entry["error"] = error;
            }

            results.Add(entry);
        }

        for (int i = 0; i < SettleFrames; i++)
        {
            yield return null;
        }

        context.Result = new JsonObject { ["reloaded"] = reloaded, ["failed"] = failed, ["shaders"] = results };
    }

    /// <summary>Null on success, else why the shader was not replaced.</summary>
    private static string? Recompile(ShaderReference shader)
    {
        string path;
        try
        {
            path = shader.ModPath;
        }
        catch (Exception error)
        {
            return error.Message;
        }

        // Checked here because the game's own check throws a bare NullReferenceException, and an asset without a
        // file must never reach the step that destroys the old module.
        if (!File.Exists(path))
        {
            return $"The file {path} does not exist.";
        }

        try
        {
            DoLoad!.Invoke(shader, null);
            return shader.Shader is null ? "The compiler returned no module." : null;
        }
        catch (TargetInvocationException error) when (error.InnerException is { } inner)
        {
            return $"{inner.GetType().Name}: {inner.Message}";
        }
        catch (Exception error)
        {
            return $"{error.GetType().Name}: {error.Message}";
        }
    }

    private static List<ShaderReference> Select(CommandContext context, bool requireFilter)
    {
        string? mod = context.Str("mod");
        string? prefix = context.Str("prefix");
        List<string>? ids = Ids(context);
        if (requireFilter && mod is null && prefix is null && ids is null)
        {
            throw new BridgeException(BridgeProtocol.Errors.InvalidParams, "Give 'mod', 'prefix' or 'ids': recompiling every shader of the game is never what a test wants.");
        }

        var selected = new List<ShaderReference>();
        if (ids is not null)
        {
            foreach (string id in ids)
            {
                if (!ModLibrary.TryGet(id, out ShaderReference? shader) || shader is null)
                {
                    throw new BridgeException(BridgeProtocol.Errors.InvalidParams, $"There is no shader asset '{id}'.");
                }

                selected.Add(shader);
            }
        }
        else
        {
            selected.AddRange(All());
        }

        return
        [
            .. selected
                .Where(s => mod is null || string.Equals(s.Mod?.Id, mod, StringComparison.OrdinalIgnoreCase))
                .Where(s => prefix is null || s.Id.StartsWith(prefix, StringComparison.Ordinal))
                .OrderBy(s => s.Id, StringComparer.Ordinal),
        ];
    }

    /// <summary>Every shader asset the game has registered. The collection is internal, hence the reflection.</summary>
    private static IEnumerable<ShaderReference> All()
    {
        object? files = AllFiles?.GetValue(null);
        if (files?.GetType().GetMethod("GetList", Type.EmptyTypes)?.Invoke(files, null) is not IEnumerable list)
        {
            throw new BridgeException(BridgeProtocol.Errors.Failed, "This game build does not expose its asset list; name the shaders with 'ids' instead.");
        }

        // Copied: the game may register assets while a command spans frames.
        return [.. list.OfType<ShaderReference>()];
    }

    private static List<string>? Ids(CommandContext context)
    {
        switch (context.Node("ids"))
        {
            case null:
                return null;
            case JsonArray array when array.Count > 0 && array.All(item => item is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text)):
                return [.. array.Select(item => item!.GetValue<string>())];
            default:
                throw CommandContext.Invalid("ids", "a non-empty array of shader asset ids");
        }
    }

    private static JsonObject Describe(ShaderReference shader)
    {
        string? path = null;
        try
        {
            path = shader.ModPath;
        }
        catch (Exception)
        {
            // An asset without a mod has no path; it is listed with what it has.
        }

        return new JsonObject
        {
            ["id"] = shader.Id,
            ["mod"] = shader.Mod?.Id,
            ["path"] = path,
            ["stage"] = shader.Stage == default(VkShaderStageFlags) ? null : shader.Stage.ToString(),
            ["compiled"] = shader.Shader is not null,
        };
    }
}
