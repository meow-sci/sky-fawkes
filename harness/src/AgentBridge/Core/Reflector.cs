using System.Collections;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KsaAgent.Protocol;

namespace AgentBridge.Core;

/// <summary>
/// Reads, writes and calls anything in the game process by a dotted path, so a controller can inspect or poke state
/// that no dedicated command covers yet.
/// </summary>
/// <remarks>
/// A path starts with a full type name and continues with members:
/// <c>KSA.Program.ControlledVehicle.Orbit.Periapsis</c>, <c>KSA.Universe.CurrentSystem.Vehicles[0].Id</c>,
/// <c>KSA.GameSettings.Current.Graphics.Clouds</c>, <c>Some.Type.Method(1, "text")</c>. Members of any visibility
/// resolve, static ones on a type and both kinds on a value. Arguments and indices are JSON literals; a string
/// argument that starts with <c>@</c> is itself a path whose value is passed (<c>"@KSA.Program.ControlledVehicle"</c>).
/// </remarks>
internal static class Reflector
{
    private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.FlattenHierarchy;

    private readonly record struct Segment(string Name, string? Arguments, string[] Indices);

    /// <summary>The value at <paramref name="path"/>; a path that names a type gives its <see cref="Type"/>.</summary>
    public static object? Evaluate(string path)
    {
        (object? value, Type? named) = Resolve(path);
        return named ?? value;
    }

    /// <summary>
    /// Follows <paramref name="path"/>. <c>Named</c> is set when the whole path names a type (so members that
    /// follow would be static ones); otherwise <c>Value</c> is what the path leads to, which may itself be a
    /// <see cref="Type"/> object held in some member.
    /// </summary>
    private static (object? Value, Type? Named) Resolve(string path)
    {
        List<Segment> segments = Parse(path);
        (Type type, int next) = ResolveType(segments, path);
        object? value = null;
        Type current = type;
        bool isType = true;
        for (int i = next; i < segments.Count; i++)
        {
            Segment segment = segments[i];
            if (isType && segment.Arguments is null && current.GetNestedType(segment.Name, BindingFlags.Public | BindingFlags.NonPublic) is { } nested &&
                FindMember(current, segment.Name, null) is null)
            {
                current = nested;
                continue;
            }

            object? target = isType ? null : value ?? throw Fail($"'{Prefix(segments, i)}' is null, so '{segment.Name}' cannot be read.");
            Type owner = isType ? current : target!.GetType();
            value = segment.Arguments is null
                ? Read(owner, target, segment.Name)
                : Invoke(owner, target, segment.Name, ParseList(segment.Arguments));
            foreach (string index in segment.Indices)
            {
                value = Index(value ?? throw Fail($"'{segment.Name}' is null, so it cannot be indexed."), ParseLiteral(index));
            }

            isType = false;
        }

        return isType ? (null, current) : (value, null);
    }

    /// <summary>Assigns <paramref name="json"/> to the field or property at <paramref name="path"/>; returns the new value.</summary>
    public static object? Assign(string path, JsonNode? json)
    {
        List<Segment> segments = Parse(path);
        if (segments.Count < 2 || segments[^1].Arguments is not null)
        {
            throw Fail("The path to set must end in a field or property.");
        }

        Segment last = segments[^1];
        string parentPath = path[..FindLastSegmentStart(path)].TrimEnd('.');
        (object? target, Type? named) = Resolve(parentPath);
        Type owner = named ?? (target ?? throw Fail($"'{parentPath}' is null.")).GetType();

        if (last.Indices.Length > 0)
        {
            object? container = Read(owner, target, last.Name);
            for (int i = 0; i < last.Indices.Length - 1; i++)
            {
                container = Index(container ?? throw Fail("null container"), ParseLiteral(last.Indices[i]));
            }

            return SetIndex(container ?? throw Fail("null container"), ParseLiteral(last.Indices[^1]), json);
        }

        MemberInfo member = FindMember(owner, last.Name, target) ?? throw Fail($"{owner.FullName} has no field or property '{last.Name}'.");
        if (owner.IsValueType && target is not null)
        {
            throw Fail($"'{parentPath}' is a struct ({owner.Name}): setting a member would change a copy. Set the whole value on its owner instead.");
        }

        switch (member)
        {
            case FieldInfo field:
                field.SetValue(target, Convert(json, field.FieldType));
                return field.GetValue(target);
            case PropertyInfo property when property.SetMethod is not null:
                property.SetValue(target, Convert(json, property.PropertyType));
                return property.GetMethod is null ? null : property.GetValue(target);
            default:
                throw Fail($"'{last.Name}' on {owner.FullName} is read-only.");
        }
    }

    /// <summary>Calls <paramref name="method"/> on the value or type at <paramref name="path"/>.</summary>
    public static object? Call(string path, string method, JsonArray arguments)
    {
        (object? target, Type? named) = Resolve(path);
        JsonNode?[] list = [.. arguments.Select(a => a?.DeepClone())];
        return named is not null
            ? Invoke(named, null, method, list)
            : Invoke((target ?? throw Fail($"'{path}' is null.")).GetType(), target, method, list);
    }

    /// <summary>Types whose full name contains <paramref name="text"/>, shortest names first.</summary>
    public static string[] FindTypes(string text, int limit)
    {
        var found = new List<string>();
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            foreach (Type type in SafeTypes(assembly))
            {
                if (type.FullName is { } name && name.Contains(text, StringComparison.OrdinalIgnoreCase) && !name.Contains('<'))
                {
                    found.Add($"{name} ({assembly.GetName().Name})");
                }
            }
        }

        found.Sort((a, b) => a.Length != b.Length ? a.Length.CompareTo(b.Length) : string.CompareOrdinal(a, b));
        return [.. found.Take(limit)];
    }

    /// <summary>Signatures of the members of the type (or of the value's type) at <paramref name="path"/>.</summary>
    public static JsonObject Members(string path, string? filter, bool declaredOnly)
    {
        (object? value, Type? named) = Resolve(path);
        Type type = named ?? (value ?? throw Fail($"'{path}' is null.")).GetType();
        BindingFlags flags = Any | (declaredOnly ? BindingFlags.DeclaredOnly : 0);
        var fields = new JsonArray();
        var properties = new JsonArray();
        var methods = new JsonArray();
        bool Keep(string name) => filter is null || name.Contains(filter, StringComparison.OrdinalIgnoreCase);
        foreach (FieldInfo field in type.GetFields(flags).OrderBy(f => f.Name))
        {
            if (Keep(field.Name) && !field.Name.Contains('<'))
            {
                fields.Add($"{(field.IsStatic ? "static " : "")}{TypeName(field.FieldType)} {field.Name}");
            }
        }

        foreach (PropertyInfo property in type.GetProperties(flags).OrderBy(p => p.Name))
        {
            if (Keep(property.Name))
            {
                bool isStatic = (property.GetMethod ?? property.SetMethod)?.IsStatic ?? false;
                string access = (property.GetMethod is null ? "" : "get;") + (property.SetMethod is null ? "" : "set;");
                properties.Add($"{(isStatic ? "static " : "")}{TypeName(property.PropertyType)} {property.Name} {{{access}}}");
            }
        }

        foreach (MethodInfo method in type.GetMethods(flags).OrderBy(m => m.Name))
        {
            if (Keep(method.Name) && !method.IsSpecialName && !method.Name.Contains('<'))
            {
                string parameters = string.Join(", ", method.GetParameters().Select(p => $"{TypeName(p.ParameterType)} {p.Name}"));
                methods.Add($"{(method.IsStatic ? "static " : "")}{TypeName(method.ReturnType)} {method.Name}({parameters})");
            }
        }

        return new JsonObject
        {
            ["type"] = type.FullName,
            ["base"] = type.BaseType?.FullName,
            ["fields"] = fields,
            ["properties"] = properties,
            ["methods"] = methods,
        };
    }

    /// <summary>
    /// A JSON picture of <paramref name="value"/>: scalars as themselves, sequences as arrays of at most
    /// <paramref name="limit"/> items, other objects as their fields and properties down to <paramref name="depth"/>
    /// levels and as their type and text below that.
    /// </summary>
    public static JsonNode? Describe(object? value, int depth, int limit)
    {
        switch (value)
        {
            case null:
                return null;
            case string text:
                return JsonValue.Create(text);
            case bool flag:
                return JsonValue.Create(flag);
            case char character:
                return JsonValue.Create(character.ToString());
            case float single:
                return JsonUtil.Number(single);
            case double number:
                return JsonUtil.Number(number);
            case decimal money:
                return JsonValue.Create(money);
            case sbyte or byte or short or ushort or int or uint or long:
                return JsonValue.Create(System.Convert.ToInt64(value));
            case ulong big:
                return JsonValue.Create(big);
            case Enum:
                return JsonValue.Create(value.ToString());
            case Type type:
                return JsonValue.Create("type " + type.FullName);
            case JsonNode node:
                return node.DeepClone();
            case IntPtr or UIntPtr or Delegate or MemberInfo or Pointer:
                return JsonValue.Create(Text(value));
        }

        Type valueType = value.GetType();
        if (value is IDictionary dictionary)
        {
            var map = new JsonObject { ["$type"] = TypeName(valueType), ["$count"] = dictionary.Count };
            int taken = 0;
            foreach (DictionaryEntry entry in dictionary)
            {
                if (taken++ >= limit)
                {
                    break;
                }

                map[Text(entry.Key)] = Describe(entry.Value, depth - 1, limit);
            }

            return map;
        }

        if (value is IEnumerable sequence)
        {
            var array = new JsonArray();
            int taken = 0;
            foreach (object? item in sequence)
            {
                if (taken++ >= limit)
                {
                    array.Add($"... more than {limit} items");
                    break;
                }

                array.Add(Describe(item, depth - 1, limit));
            }

            return array;
        }

        if (depth <= 0)
        {
            return new JsonObject { ["$type"] = TypeName(valueType), ["$text"] = Text(value) };
        }

        var result = new JsonObject { ["$type"] = TypeName(valueType) };
        foreach (FieldInfo field in valueType.GetFields(BindingFlags.Public | BindingFlags.Instance))
        {
            result[field.Name] = Guarded(() => Describe(field.GetValue(value), depth - 1, limit));
        }

        foreach (PropertyInfo property in valueType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetMethod is null || property.GetIndexParameters().Length > 0 || property.PropertyType.IsByRefLike || result.ContainsKey(property.Name))
            {
                continue;
            }

            result[property.Name] = Guarded(() => Describe(property.GetValue(value), depth - 1, limit));
        }

        return result;
    }

    /// <summary>Converts a JSON argument to <paramref name="target"/>; a string starting with <c>@</c> is a path.</summary>
    public static object? Convert(JsonNode? json, Type target)
    {
        if (json is JsonValue textValue && textValue.TryGetValue(out string? text) && text.StartsWith('@'))
        {
            if (!text.StartsWith("@@", StringComparison.Ordinal))
            {
                object? referenced = Evaluate(text[1..]);
                if (referenced is not null && !target.IsInstanceOfType(referenced))
                {
                    throw Fail($"'{text}' is a {referenced.GetType().Name}, not a {target.Name}.");
                }

                return referenced;
            }

            json = JsonValue.Create(text[1..]);
        }

        Type bare = Nullable.GetUnderlyingType(target) ?? target;
        if (json is null)
        {
            return target.IsValueType && Nullable.GetUnderlyingType(target) is null
                ? throw Fail($"null is not a {target.Name}.")
                : null;
        }

        if (bare == typeof(object))
        {
            return json is JsonValue scalar
                ? scalar.TryGetValue(out string? s) ? s : scalar.TryGetValue(out bool b) ? b : scalar.TryGetValue(out double d) ? d : scalar.ToString()
                : json;
        }

        if (bare.IsEnum && json is JsonValue enumValue && enumValue.TryGetValue(out string? enumName))
        {
            return Enum.Parse(bare, enumName, ignoreCase: true);
        }

        try
        {
            return json.Deserialize(bare, JsonUtil.Options);
        }
        catch (Exception error) when (error is JsonException or NotSupportedException or InvalidOperationException)
        {
            throw Fail($"{json.ToJsonString()} cannot become a {TypeName(target)}: {error.Message}");
        }
    }

    public static string TypeName(Type type)
    {
        if (!type.IsGenericType)
        {
            return type.Name;
        }

        string name = type.Name;
        int tick = name.IndexOf('`');
        return (tick < 0 ? name : name[..tick]) + "<" + string.Join(", ", type.GetGenericArguments().Select(TypeName)) + ">";
    }

    private static object? Read(Type owner, object? target, string name)
    {
        MemberInfo member = FindMember(owner, name, target) ??
            throw Fail($"{owner.FullName} has no {(target is null ? "static " : "")}field or property '{name}'. 'reflect.members' lists what it has.");
        try
        {
            return member switch
            {
                FieldInfo field => field.GetValue(field.IsStatic ? null : target),
                PropertyInfo property => property.GetValue(property.GetMethod!.IsStatic ? null : target),
                _ => null,
            };
        }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        {
            throw Fail($"reading {owner.Name}.{name} threw {error.InnerException.GetType().Name}: {error.InnerException.Message}");
        }
    }

    private static MemberInfo? FindMember(Type owner, string name, object? target)
    {
        for (Type? type = owner; type is not null; type = type.BaseType)
        {
            BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly | BindingFlags.Static | (target is null ? 0 : BindingFlags.Instance);
            if (type.GetField(name, flags) is { } field)
            {
                return field;
            }

            foreach (PropertyInfo property in type.GetProperties(flags))
            {
                if (property.Name == name && property.GetMethod is not null && property.GetIndexParameters().Length == 0)
                {
                    return property;
                }
            }
        }

        if (target is null)
        {
            return null;
        }

        // Explicit interface implementations and interface default members.
        foreach (Type contract in owner.GetInterfaces())
        {
            if (contract.GetProperty(name) is { GetMethod: not null } property)
            {
                return property;
            }
        }

        return null;
    }

    private static object? Invoke(Type owner, object? target, string name, JsonNode?[] arguments)
    {
        var candidates = new List<MethodInfo>();
        for (Type? type = owner; type is not null; type = type.BaseType)
        {
            BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly | BindingFlags.Static | (target is null ? 0 : BindingFlags.Instance);
            candidates.AddRange(type.GetMethods(flags).Where(m => m.Name == name && !m.IsGenericMethodDefinition));
        }

        if (candidates.Count == 0)
        {
            throw Fail($"{owner.FullName} has no {(target is null ? "static " : "")}method '{name}'.");
        }

        string? mismatch = null;
        foreach (MethodInfo method in candidates)
        {
            ParameterInfo[] parameters = method.GetParameters();
            int required = parameters.Count(p => !p.HasDefaultValue);
            if (arguments.Length < required || arguments.Length > parameters.Length || parameters.Any(p => p.ParameterType.IsByRef || p.ParameterType.IsByRefLike || p.ParameterType.IsPointer))
            {
                continue;
            }

            var values = new object?[parameters.Length];
            try
            {
                for (int i = 0; i < parameters.Length; i++)
                {
                    values[i] = i < arguments.Length ? Convert(arguments[i], parameters[i].ParameterType) : parameters[i].DefaultValue;
                }
            }
            catch (Exception error) when (error is BridgeException or ArgumentException or FormatException)
            {
                mismatch = error.Message;
                continue;
            }

            try
            {
                return method.Invoke(method.IsStatic ? null : target, values);
            }
            catch (TargetInvocationException error) when (error.InnerException is not null)
            {
                throw Fail($"{owner.Name}.{name} threw {error.InnerException.GetType().Name}: {error.InnerException.Message}");
            }
        }

        string signatures = string.Join("; ", candidates.Select(m => $"{name}({string.Join(", ", m.GetParameters().Select(p => TypeName(p.ParameterType)))})"));
        throw Fail($"No overload of {owner.Name}.{name} takes those {arguments.Length} argument(s){(mismatch is null ? "" : $" ({mismatch})")}. Overloads: {signatures}. " +
            "Overloads with ref, out, pointer or span parameters cannot be called this way.");
    }

    private static object? Index(object container, JsonNode? index)
    {
        if (container is Array array && array.Rank == 1)
        {
            return array.GetValue(WholeNumber(index));
        }

        if (container is IDictionary dictionary)
        {
            Type keyType = DictionaryKeyType(container.GetType());
            object key = Convert(index, keyType) ?? throw Fail("A dictionary key cannot be null.");
            return dictionary.Contains(key) ? dictionary[key] : throw Fail($"No entry with key {index?.ToJsonString()}.");
        }

        if (container is IList list)
        {
            return list[WholeNumber(index)];
        }

        foreach (PropertyInfo property in container.GetType().GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
        {
            ParameterInfo[] parameters = property.GetIndexParameters();
            if (parameters.Length == 1 && property.GetMethod is not null)
            {
                try
                {
                    return property.GetValue(container, [Convert(index, parameters[0].ParameterType)]);
                }
                catch (BridgeException)
                {
                    // Try the next indexer.
                }
            }
        }

        if (container is IEnumerable sequence)
        {
            int wanted = WholeNumber(index);
            int position = 0;
            foreach (object? item in sequence)
            {
                if (position++ == wanted)
                {
                    return item;
                }
            }

            throw Fail($"Index {wanted} is past the end ({position} items).");
        }

        throw Fail($"A {TypeName(container.GetType())} cannot be indexed.");
    }

    private static object? SetIndex(object container, JsonNode? index, JsonNode? json)
    {
        Type type = container.GetType();
        if (container is Array array && array.Rank == 1)
        {
            int position = WholeNumber(index);
            array.SetValue(Convert(json, type.GetElementType()!), position);
            return array.GetValue(position);
        }

        if (container is IDictionary dictionary)
        {
            Type[] arguments = type.IsGenericType ? type.GetGenericArguments() : [];
            object key = Convert(index, DictionaryKeyType(type)) ?? throw Fail("A dictionary key cannot be null.");
            dictionary[key] = Convert(json, arguments.Length == 2 ? arguments[1] : typeof(object));
            return dictionary[key];
        }

        if (container is IList list)
        {
            int position = WholeNumber(index);
            Type element = type.IsGenericType ? type.GetGenericArguments()[0] : typeof(object);
            list[position] = Convert(json, element);
            return list[position];
        }

        throw Fail($"An item of a {TypeName(type)} cannot be set.");
    }

    private static Type DictionaryKeyType(Type type)
    {
        foreach (Type contract in type.GetInterfaces().Append(type))
        {
            if (contract.IsGenericType && contract.GetGenericTypeDefinition() == typeof(IDictionary<,>))
            {
                return contract.GetGenericArguments()[0];
            }
        }

        return typeof(object);
    }

    private static int WholeNumber(JsonNode? index) =>
        index is JsonValue value && value.TryGetValue(out int number) ? number : throw Fail($"{index?.ToJsonString() ?? "null"} is not a whole-number index.");

    private static (Type Type, int Next) ResolveType(List<Segment> segments, string path)
    {
        int plain = 0;
        while (plain < segments.Count && segments[plain].Arguments is null && segments[plain].Indices.Length == 0)
        {
            plain++;
        }

        // A method call or indexed member cannot be part of the type name, but a plain final member can't either
        // unless nothing follows, so try the longest prefix first.
        int longest = Math.Min(plain, segments.Count);
        for (int count = longest; count >= 1; count--)
        {
            string name = string.Join('.', segments.Take(count).Select(s => s.Name));
            if (FindType(name) is { } type)
            {
                return (type, count);
            }
        }

        throw Fail($"No type found at the start of '{path}'. Paths begin with a full type name, such as KSA.Program; 'reflect.types' searches for names.");
    }

    private static Type? FindType(string fullName)
    {
        Type? found = null;
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type? type;
            try
            {
                type = assembly.GetType(fullName, throwOnError: false);
            }
            catch (Exception)
            {
                continue;
            }

            if (type is null)
            {
                continue;
            }

            // The same name can be loaded twice (a mod carrying its own copy); prefer the game's.
            if (found is null || assembly.GetName().Name == "KSA")
            {
                found = type;
            }
        }

        return found;
    }

    private static IEnumerable<Type> SafeTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException error)
        {
            return error.Types.Where(t => t is not null)!;
        }
        catch (Exception)
        {
            return [];
        }
    }

    private static List<Segment> Parse(string path)
    {
        var segments = new List<Segment>();
        int i = 0;
        path = path.Trim();
        while (i < path.Length)
        {
            int start = i;
            while (i < path.Length && path[i] is not ('.' or '(' or '['))
            {
                i++;
            }

            string name = path[start..i].Trim();
            if (name.Length == 0)
            {
                throw Fail($"'{path}' has an empty name at position {start}.");
            }

            string? arguments = null;
            if (i < path.Length && path[i] == '(')
            {
                int close = Matching(path, i, '(', ')');
                arguments = path[(i + 1)..close];
                i = close + 1;
            }

            var indices = new List<string>();
            while (i < path.Length && path[i] == '[')
            {
                int close = Matching(path, i, '[', ']');
                indices.Add(path[(i + 1)..close]);
                i = close + 1;
            }

            segments.Add(new Segment(name, arguments, [.. indices]));
            if (i < path.Length)
            {
                if (path[i] != '.')
                {
                    throw Fail($"'{path}': expected '.' at position {i}.");
                }

                i++;
            }
        }

        if (segments.Count == 0)
        {
            throw Fail("The path is empty.");
        }

        return segments;
    }

    private static int FindLastSegmentStart(string path)
    {
        int depth = 0;
        bool quoted = false;
        int last = 0;
        for (int i = 0; i < path.Length; i++)
        {
            char c = path[i];
            if (c == '"' && (i == 0 || path[i - 1] != '\\'))
            {
                quoted = !quoted;
            }
            else if (!quoted && c is '(' or '[')
            {
                depth++;
            }
            else if (!quoted && c is ')' or ']')
            {
                depth--;
            }
            else if (!quoted && depth == 0 && c == '.')
            {
                last = i + 1;
            }
        }

        return last;
    }

    private static int Matching(string path, int open, char opener, char closer)
    {
        int depth = 0;
        bool quoted = false;
        for (int i = open; i < path.Length; i++)
        {
            char c = path[i];
            if (c == '"' && path[i - 1] != '\\')
            {
                quoted = !quoted;
            }
            else if (!quoted && c == opener)
            {
                depth++;
            }
            else if (!quoted && c == closer && --depth == 0)
            {
                return i;
            }
        }

        throw Fail($"'{path}': '{opener}' at position {open} is never closed.");
    }

    private static JsonNode?[] ParseList(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        try
        {
            return JsonNode.Parse("[" + text + "]") is JsonArray array ? [.. array.Select(a => a?.DeepClone())] : [];
        }
        catch (JsonException error)
        {
            throw Fail($"Arguments ({text}) are not JSON literals: {error.Message}");
        }
    }

    private static JsonNode? ParseLiteral(string text)
    {
        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            // A bare word is taken as a string key, so [Earth] works as well as ["Earth"].
            return JsonValue.Create(text.Trim());
        }
    }

    private static string Prefix(List<Segment> segments, int count)
    {
        var text = new StringBuilder();
        for (int i = 0; i < count; i++)
        {
            if (i > 0)
            {
                text.Append('.');
            }

            text.Append(segments[i].Name);
        }

        return text.ToString();
    }

    private static JsonNode? Guarded(Func<JsonNode?> read)
    {
        try
        {
            return read();
        }
        catch (Exception error)
        {
            Exception cause = error is TargetInvocationException { InnerException: not null } wrapped ? wrapped.InnerException! : error;
            return JsonValue.Create($"<{cause.GetType().Name}: {cause.Message}>");
        }
    }

    private static string Text(object? value)
    {
        try
        {
            return value?.ToString() ?? "null";
        }
        catch (Exception error)
        {
            return $"<{error.GetType().Name}>";
        }
    }

    private static BridgeException Fail(string message) => new(BridgeProtocol.Errors.InvalidParams, message);
}
