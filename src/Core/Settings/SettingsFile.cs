using System.Text.Json;
using System.Text.Json.Serialization;

namespace FallingStar.Settings;

/// <summary>
/// Reads and writes <see cref="FallingStarSettings"/> as JSON. Loading tolerates missing and unknown fields,
/// unknown enum names and a corrupt file (kept aside as <c>&lt;file&gt;.corrupt</c> and replaced by defaults).
/// Saving is atomic: a temporary file is written completely, then moved over the target.
/// </summary>
public static class SettingsFile
{
    public const string FileName = "settings.json";
    public const string TemporarySuffix = ".tmp";
    public const string CorruptSuffix = ".corrupt";

    private static readonly JsonSerializerOptions Options = CreateOptions();

    /// <summary>
    /// Loads and validates the settings at <paramref name="path"/>. Never throws: a missing file gives defaults;
    /// an unreadable file gives defaults and leaves the file alone; a file that is not valid settings JSON is
    /// moved to <c>path + ".corrupt"</c> (replacing an older one) and a defaults file is written in its place.
    /// </summary>
    /// <param name="notice">A one-line description of anything unusual, for the log; null when all went well.</param>
    public static FallingStarSettings Load(string path, out string? notice)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        notice = null;
        if (!File.Exists(path)) return new FallingStarSettings();

        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            notice = $"Could not read {Path.GetFileName(path)} ({error.Message}); using defaults for this session.";
            return new FallingStarSettings();
        }

        FallingStarSettings? loaded = null;
        string? problem = null;
        try
        {
            loaded = JsonSerializer.Deserialize<FallingStarSettings>(text, Options);
            if (loaded is null) problem = "the file holds no settings object";
        }
        catch (JsonException error)
        {
            problem = error.Message;
        }
        catch (NotSupportedException error)
        {
            problem = error.Message;
        }

        if (loaded is not null)
        {
            loaded.Validate();
            loaded.PreviewEnabled = false;
            return loaded;
        }

        var defaults = new FallingStarSettings();
        string aside = path + CorruptSuffix;
        try
        {
            File.Move(path, aside, overwrite: true);
            Save(defaults, path);
            notice = $"{Path.GetFileName(path)} was unreadable ({problem}); kept it as {Path.GetFileName(aside)} and restored defaults.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            notice = $"{Path.GetFileName(path)} was unreadable ({problem}) and could not be set aside ({error.Message}); using defaults.";
        }

        return defaults;
    }

    /// <summary>Validates <paramref name="settings"/> and writes it atomically (temporary file, then replace).
    /// Throws on I/O failure; the temporary file is removed when the write fails.</summary>
    public static void Save(FallingStarSettings settings, string path)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        settings.Validate();
        string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        string temporary = path + TemporarySuffix;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, settings, Options);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }
    }

    /// <summary>The JSON that <see cref="Save"/> would write.</summary>
    public static string Serialize(FallingStarSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Validate();
        return JsonSerializer.Serialize(settings, Options);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The failed write is reported by the caller; a stray temporary file is harmless.
        }
    }

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            NumberHandling = JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.AllowNamedFloatingPointLiterals,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
        };
        options.Converters.Add(new TolerantEnumConverter<PlasmaQuality>());
        options.Converters.Add(new TolerantEnumConverter<PreviewFlow>());
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    /// <summary>
    /// Writes enum names; reads names (any case) or numbers. Anything else reads as an undefined value, which
    /// <see cref="FallingStarSettings.Validate"/> replaces with the default, so one bad field never discards the file.
    /// </summary>
    private sealed class TolerantEnumConverter<TEnum> : JsonConverter<TEnum>
        where TEnum : struct, Enum
    {
        private static readonly TEnum Unknown = (TEnum)Enum.ToObject(typeof(TEnum), -1);

        public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.String:
                    string? name = reader.GetString();
                    return name is not null && Enum.TryParse(name, ignoreCase: true, out TEnum parsed) ? parsed : Unknown;
                case JsonTokenType.Number:
                    return reader.TryGetInt32(out int number) ? (TEnum)Enum.ToObject(typeof(TEnum), number) : Unknown;
                default:
                    reader.Skip();
                    return Unknown;
            }
        }

        public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options)
        {
            if (Enum.IsDefined(value)) writer.WriteStringValue(value.ToString());
            else writer.WriteNumberValue(Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture));
        }
    }
}
