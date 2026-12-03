using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using KsaAgent.Protocol;

namespace AgentBridge.Core;

/// <summary>One callable command, built in or contributed by another mod.</summary>
internal sealed class CommandInfo
{
    public required string Name { get; init; }
    public required string Summary { get; init; }
    public required string[] Params { get; init; }
    public required bool MainThread { get; init; }

    /// <summary>The assembly that provides the command.</summary>
    public required string Source { get; init; }

    public required Func<CommandContext, object?> Invoke { get; init; }
}

/// <summary>
/// Every command the bridge can run. Built-in commands are static methods of the bridge marked
/// <see cref="BridgeCommandAttribute"/>. Any other mod adds commands without referencing the bridge: see
/// <see cref="AddExtensions"/>.
/// </summary>
internal sealed class CommandRegistry
{
    /// <summary>Simple name of the attribute other mods declare themselves to mark their commands.</summary>
    public const string ExtensionAttributeName = "AgentCommandAttribute";

    private readonly ConcurrentDictionary<string, CommandInfo> _commands = new(StringComparer.Ordinal);
    private readonly HashSet<Assembly> _scanned = [];

    public int Count => _commands.Count;

    public bool TryGet(string name, out CommandInfo info) => _commands.TryGetValue(name, out info!);

    public CommandInfo[] All()
    {
        CommandInfo[] all = [.. _commands.Values];
        Array.Sort(all, (a, b) => string.CompareOrdinal(a.Name, b.Name));
        return all;
    }

    /// <summary>Registers the bridge's own commands.</summary>
    public void AddBuiltIns(Assembly assembly)
    {
        foreach (Type type in assembly.GetTypes())
        {
            foreach (MethodInfo method in type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                BridgeCommandAttribute? mark = method.GetCustomAttribute<BridgeCommandAttribute>();
                if (mark is null)
                {
                    continue;
                }

                ParameterInfo[] parameters = method.GetParameters();
                if (parameters.Length != 1 || parameters[0].ParameterType != typeof(CommandContext))
                {
                    throw new InvalidOperationException($"{type.Name}.{method.Name}: a bridge command takes one CommandContext.");
                }

                MethodInfo target = method;
                Add(new CommandInfo
                {
                    Name = mark.Name,
                    Summary = mark.Summary,
                    Params = mark.Params,
                    MainThread = mark.MainThread,
                    Source = assembly.GetName().Name ?? "bridge",
                    Invoke = context => Call(target, [context]),
                });
            }
        }
    }

    /// <summary>
    /// Finds commands in other mods by convention, so a mod needs no reference to the bridge. The mod declares its
    /// own attribute class named <c>AgentCommandAttribute</c> (any namespace) with a string property <c>Name</c>
    /// and, optionally, a string <c>Summary</c> and a string[] <c>Params</c>, and puts it on static methods that
    /// take nothing or one string (the call's parameters as JSON text) and return anything: a string holding JSON
    /// is passed through as JSON, any other value is serialised. They run on the game's main thread. An
    /// <see cref="ArgumentException"/> they throw is reported as <c>invalid_params</c>, anything else as
    /// <c>failed</c>.
    /// </summary>
    /// <returns>The number of commands added.</returns>
    public int AddExtensions(IEnumerable<Assembly> assemblies, Assembly bridge)
    {
        int added = 0;
        foreach (Assembly assembly in assemblies)
        {
            if (assembly == bridge || assembly.IsDynamic || !_scanned.Add(assembly))
            {
                continue;
            }

            Type[] types;
            try
            {
                types = assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException error)
            {
                types = [.. error.Types.Where(t => t is not null)!];
            }
            catch (Exception)
            {
                continue;
            }

            foreach (Type type in types)
            {
                MethodInfo[] methods;
                try
                {
                    methods = type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                }
                catch (Exception)
                {
                    continue;
                }

                foreach (MethodInfo method in methods)
                {
                    try
                    {
                        if (TryDescribeExtension(assembly, type, method) is { } info)
                        {
                            Add(info);
                            added++;
                        }
                    }
                    catch (Exception error)
                    {
                        BridgeLog.Warn($"skipped command candidate {type.FullName}.{method.Name}: {error.Message}");
                    }
                }
            }
        }

        return added;
    }

    private static CommandInfo? TryDescribeExtension(Assembly assembly, Type type, MethodInfo method)
    {
        object? mark = null;
        foreach (object attribute in method.GetCustomAttributes(inherit: false))
        {
            if (attribute.GetType().Name == ExtensionAttributeName)
            {
                mark = attribute;
                break;
            }
        }

        if (mark is null)
        {
            return null;
        }

        Type markType = mark.GetType();
        string? name = markType.GetProperty("Name")?.GetValue(mark) as string;
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new InvalidOperationException("its attribute has no Name");
        }

        ParameterInfo[] parameters = method.GetParameters();
        bool takesJson = parameters.Length == 1 && parameters[0].ParameterType == typeof(string);
        if (parameters.Length != 0 && !takesJson)
        {
            throw new InvalidOperationException("an agent command takes no arguments or one string (its parameters as JSON)");
        }

        return new CommandInfo
        {
            Name = name,
            Summary = markType.GetProperty("Summary")?.GetValue(mark) as string ?? string.Empty,
            Params = markType.GetProperty("Params")?.GetValue(mark) as string[] ?? [],
            MainThread = true,
            Source = assembly.GetName().Name ?? "mod",
            Invoke = context =>
            {
                try
                {
                    object? result = Call(method, takesJson ? [context.Params.ToJsonString()] : []);
                    return result is string text ? ParseOrText(text) : result;
                }
                catch (ArgumentException error)
                {
                    // The one way a mod without a reference to the bridge can say "your parameters are wrong".
                    throw new BridgeException(BridgeProtocol.Errors.InvalidParams, error.Message);
                }
            },
        };
    }

    private static object? ParseOrText(string text)
    {
        string trimmed = text.TrimStart();
        if (trimmed.Length > 0 && (trimmed[0] == '{' || trimmed[0] == '['))
        {
            try
            {
                return JsonNode.Parse(text);
            }
            catch (JsonException)
            {
                // Not JSON after all: hand it over as text.
            }
        }

        return text;
    }

    private static object? Call(MethodInfo method, object?[] arguments)
    {
        try
        {
            return method.Invoke(null, arguments);
        }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
    }

    private void Add(CommandInfo info)
    {
        if (!_commands.TryAdd(info.Name, info))
        {
            throw new InvalidOperationException($"the command '{info.Name}' is already provided by {_commands[info.Name].Source}");
        }
    }
}
