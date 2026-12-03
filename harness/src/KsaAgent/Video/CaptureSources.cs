using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KsaAgent.Common;
using KsaAgent.Configuration;

namespace KsaAgent.Video;

/// <summary>How a capture source names the windows it offers.</summary>
internal enum WindowNames
{
    /// <summary>macOS: "[Application] Title", the value a window id.</summary>
    BracketOwner,

    /// <summary>Windows: "[program.exe]: Title", the value "title:class:program.exe" with ':' written as "#3A".</summary>
    BracketOwnerColon,

    /// <summary>Linux X11: "Title", the value "id\r\ntitle\r\nclass".</summary>
    TitleOnly,
}

/// <summary>
/// One kind of OBS input that captures a single window: its kind id, the list property that offers the windows,
/// the settings it is created with, and the setting that hides the mouse pointer.
/// </summary>
internal sealed record CaptureKind(string Os, string Kind, string WindowProperty, string CreateSettingsJson, string? CursorSetting, WindowNames Names, string Description)
{
    public JsonObject CreateSettings()
    {
        var settings = JsonNode.Parse(CreateSettingsJson)!.AsObject();
        if (CursorSetting is not null)
        {
            settings[CursorSetting] = false;
        }

        return settings;
    }

    /// <summary>The settings that point the source at one window (applied over the creation settings).</summary>
    public JsonObject WindowSettings(WindowCandidate window)
    {
        JsonObject settings = CreateSettings();
        settings[WindowProperty] = window.Value.DeepClone();
        return settings;
    }
}

/// <summary>A window a capture source offers, with its title and the application (or program) that owns it when the source says.</summary>
internal sealed record WindowCandidate(string Name, string Title, string? Owner, JsonNode Value);

/// <summary>The outcome of looking for the game's window: the one chosen, or why none was.</summary>
internal sealed record WindowMatch(WindowCandidate? Window, IReadOnlyList<WindowCandidate> TitleMatches, int Offered, string? Problem);

/// <summary>
/// The capture sources per system, in the order they are preferred, and the rule that picks the game's window from
/// what a source offers. Only kinds OBS actually lists (<c>GetInputKindList</c>) are used.
/// </summary>
/// <remarks>
/// Only the macOS row has been run. Wayland's PipeWire sources are refused: they show a portal dialog in which a
/// person picks the window, which nobody is there to answer.
/// </remarks>
internal static class CaptureSources
{
    public static readonly CaptureKind[] Table =
    [
        new(HostResolver.MacOs, "screen_capture", "window", """{ "type": 1, "show_empty_names": false, "show_hidden_windows": false }""", "show_cursor",
            WindowNames.BracketOwner, "macOS Screen Capture (ScreenCaptureKit) in window mode"),
        new(HostResolver.MacOs, "window_capture", "window", """{ "show_shadow": false }""", null,
            WindowNames.BracketOwner, "macOS Window Capture (the older CGWindow source)"),
        new(HostResolver.Windows, "window_capture", "window", """{ "method": 0, "client_area": true, "priority": 2 }""", "cursor",
            WindowNames.BracketOwnerColon, "Windows Window Capture (client area only, so no title bar)"),
        new(HostResolver.Windows, "game_capture", "window", """{ "capture_mode": "window", "priority": 2 }""", "capture_cursor",
            WindowNames.BracketOwnerColon, "Windows Game Capture of one window"),
        new(HostResolver.Linux, "xcomposite_input", "capture_window", """{ "exclude_alpha": true }""", "show_cursor",
            WindowNames.TitleOnly, "Linux X11 Window Capture (XComposite)"),
    ];

    /// <summary>Kinds that capture a window but need a person to pick it.</summary>
    public static readonly string[] Interactive = ["pipewire-window-capture-source", "pipewire-screen-capture-source", "pipewire-desktop-capture-source"];

    /// <summary>The preferred capture kind this OBS offers on this system, with the kind id as OBS spells it (it may carry a version suffix).</summary>
    public static (CaptureKind? Kind, string? KindId, string? Problem) Choose(string os, IReadOnlyCollection<string> offered)
    {
        foreach (CaptureKind kind in Table.Where(k => k.Os == os))
        {
            string? id = offered.FirstOrDefault(o => SameKind(o, kind.Kind));
            if (id is not null)
            {
                return (kind, id, null);
            }
        }

        string[] interactive = [.. offered.Where(o => Interactive.Any(i => SameKind(o, i)))];
        string wanted = string.Join(", ", Table.Where(k => k.Os == os).Select(k => k.Kind));
        return (null, null, interactive.Length > 0
            ? $"This OBS only offers {string.Join(", ", interactive)} for windows: PipeWire (Wayland) shows a dialog in which a person picks the window, so it cannot be driven unattended. Run the game and OBS in an X11 session."
            : $"This OBS offers none of the window capture sources the harness knows for {os} ({(wanted.Length == 0 ? "none" : wanted)}).");
    }

    /// <summary>"window_capture" matches "window_capture" and versioned ids such as "window_capture_v2".</summary>
    public static bool SameKind(string offered, string kind) =>
        offered == kind || (offered.StartsWith(kind + "_v", StringComparison.Ordinal) && offered[(kind.Length + 2)..].All(char.IsAsciiDigit) && offered.Length > kind.Length + 2);

    /// <summary>A list item (<c>itemName</c>, <c>itemValue</c>) as a window with title and owner; null for placeholders.</summary>
    public static WindowCandidate? Parse(CaptureKind kind, string name, JsonNode? value)
    {
        if (value is null)
        {
            return null;
        }

        // The first item of a window list is often a placeholder: window id 0, or an empty string.
        if ((JsonText.TryNumber(value, out double id) && id == 0) || (value is JsonValue text && text.TryGetValue(out string? s) && string.IsNullOrEmpty(s)))
        {
            return null;
        }

        switch (kind.Names)
        {
            case WindowNames.BracketOwner:
            {
                Match match = Regex.Match(name, @"^\[(.*?)\] (.*)$", RegexOptions.Singleline);
                return match.Success ? new WindowCandidate(name, match.Groups[2].Value, match.Groups[1].Value, value) : new WindowCandidate(name, name.Trim(), null, value);
            }

            case WindowNames.BracketOwnerColon:
            {
                Match match = Regex.Match(name, @"^\[(.*?)\]: (.*)$", RegexOptions.Singleline);
                return match.Success ? new WindowCandidate(name, match.Groups[2].Value, match.Groups[1].Value, value) : new WindowCandidate(name, name.Trim(), null, value);
            }

            default:
            {
                JsonNode node = value;
                string[] parts = (node is JsonValue text2 && text2.TryGetValue(out string? joined) ? joined : string.Empty).Split("\r\n");
                return new WindowCandidate(name, parts.Length >= 2 ? parts[1] : name, null, node);
            }
        }
    }

    /// <summary>
    /// The game's window among what the source offers: its title starts with <paramref name="titlePrefix"/>, and,
    /// where the source names each window's application, that application is the game's process
    /// (<paramref name="owners"/>, compared without ".exe" and ignoring case). Exactly one window must qualify:
    /// none, or several, is an error rather than a guess, so no other application's window is ever recorded.
    /// </summary>
    public static WindowMatch FindGameWindow(CaptureKind kind, IReadOnlyList<(string Name, JsonNode? Value)> items, string titlePrefix, IReadOnlyCollection<string> owners)
    {
        List<WindowCandidate> windows = [.. items.Select(i => Parse(kind, i.Name, i.Value)).OfType<WindowCandidate>()];
        List<WindowCandidate> titled = [.. windows.Where(w => w.Title.StartsWith(titlePrefix, StringComparison.OrdinalIgnoreCase))];
        HashSet<string> wanted = [.. owners.Where(o => o.Trim().Length > 0).Select(Normal)];
        List<WindowCandidate> chosen = [.. titled.Where(w => w.Owner is null || (wanted.Count > 0 && wanted.Contains(Normal(w.Owner))))];
        if (chosen.Count == 1)
        {
            return new WindowMatch(chosen[0], titled, windows.Count, null);
        }

        string problem;
        if (titled.Count == 0)
        {
            problem = $"None of the {windows.Count} windows OBS can capture has a title starting with \"{titlePrefix}\". Is the game running and its window open " +
                "(not minimised, and on the current desktop)? video.window in ksa-agent.json sets the title to look for.";
        }
        else if (chosen.Count == 0)
        {
            problem = wanted.Count == 0
                ? $"A window titled \"{titled[0].Title}\" belongs to \"{titled[0].Owner}\", and the game's own process is not known (is the game running under 'ksa-agent launch'?), so it is not recorded."
                : $"The window(s) titled \"{titlePrefix}...\" belong to {string.Join(", ", titled.Select(w => $"\"{w.Owner}\""))}, not to the game's process " +
                  $"({string.Join(", ", owners.Select(o => $"\"{o}\""))}); another application's window is never recorded.";
        }
        else
        {
            problem = $"{chosen.Count} windows qualify ({string.Join("; ", chosen.Select(w => w.Name))}); close the others so exactly one game window is open.";
        }

        return new WindowMatch(null, titled, windows.Count, problem);
    }

    private static string Normal(string owner)
    {
        string name = owner.Trim();
        return (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name).ToLowerInvariant();
    }
}
