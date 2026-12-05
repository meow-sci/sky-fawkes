using SkyFawkes.CoreChecks;
using SkyFawkes.Physics;
using SkyFawkes.Settings;

namespace SkyFawkes.Checks;

/// <summary>Checks for src/Core/Settings: defaults, validation, JSON round trip, tolerant loading, atomic save
/// and the debounced autosaver.</summary>
public static class SettingsChecks
{
    public static void Run(CheckRunner checks)
    {
        string root = Path.Combine(Path.GetTempPath(), "sky-fawkes-settings-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            checks.Group("settings: defaults", () => Defaults(checks));
            checks.Group("settings: validation", () => Validation(checks));
            checks.Group("settings: advanced look", () => AdvancedLook(checks, root));
            checks.Group("settings: round trip", () => RoundTrip(checks, root));
            checks.Group("settings: missing and partial files", () => PartialFiles(checks, root));
            checks.Group("settings: corrupt files", () => CorruptFiles(checks, root));
            checks.Group("settings: atomic save", () => AtomicSave(checks, root));
            checks.Group("settings: autosaver", () => Autosaver(checks, root));
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // Best effort: the OS cleans the temp folder eventually.
            }
        }
    }

    private static void Defaults(CheckRunner checks)
    {
        var s = new SkyFawkesSettings();
        checks.Check(s.Enabled, "enabled by default");
        checks.Check(s.Intensity == 1f && s.TrailLength == 1f && s.HullGlow == 1f, "intensity, trail length and hull glow default to 1");
        checks.Check(s.Debris == 1f && SkyFawkesSettings.DefaultDebris == 1f, "debris streaks default to 1");
        checks.Check(s.Quality == PlasmaQuality.Medium, "quality defaults to Medium");
        checks.Check(s.CastLight, "cast light defaults to on");
        checks.Check(!s.DebugTimings, "debug timings default to off");
        checks.Check(!s.PreviewEnabled, "preview defaults to off");
        checks.Check(s.PreviewFlow == PreviewFlow.Velocity, "preview flow defaults to along the velocity");
        checks.Check(s.PreviewSpeedKms is >= SkyFawkesSettings.MinPreviewSpeedKms and <= SkyFawkesSettings.MaxPreviewSpeedKms,
            "preview speed default is in range");
        checks.Check(s.PreviewDensity is >= SkyFawkesSettings.MinPreviewDensity and <= SkyFawkesSettings.MaxPreviewDensity,
            "preview density default is in range");

        checks.Check(QualityProfile.For(PlasmaQuality.Low) == new QualityProfile(4, 3, 64, 48, 128), "Low is 4 layers, 3 tubes, bake 64, 48 sparks, 128 streamers");
        checks.Check(QualityProfile.For(PlasmaQuality.Medium) == new QualityProfile(6, 4, 96, 96, 256), "Medium is 6 layers, 4 tubes, bake 96, 96 sparks, 256 streamers");
        checks.Check(QualityProfile.For(PlasmaQuality.High) == new QualityProfile(8, 5, 128, 192, 384), "High is 8 layers, 5 tubes, bake 128, 192 sparks, 384 streamers");
        checks.Check(QualityProfile.For((PlasmaQuality)42) == QualityProfile.For(PlasmaQuality.Medium), "an unknown quality profiles as Medium");

        var untouched = new SkyFawkesSettings();
        untouched.Validate();
        checks.Check(untouched.PersistedEquals(new SkyFawkesSettings()), "defaults survive Validate unchanged");
    }

    private static void Validation(CheckRunner checks)
    {
        var s = new SkyFawkesSettings
        {
            Intensity = 19f,
            TrailLength = -1f,
            HullGlow = 12.5f,
            Debris = 17f,
            PreviewSpeedKms = 0.1f,
            PreviewDensity = 5f,
        };
        s.Validate();
        checks.Check(SkyFawkesSettings.MaxIntensity == 10f && SkyFawkesSettings.MaxTrailLength == 10f
                     && SkyFawkesSettings.MaxHullGlow == 10f && SkyFawkesSettings.MaxDebris == 10f,
            "intensity, trail length, hull glow and debris go up to 10");
        checks.Check(s.Debris == SkyFawkesSettings.MaxDebris, $"debris clamps to 10 (got {s.Debris})");
        var none = new SkyFawkesSettings { Debris = -0.5f };
        none.Validate();
        checks.Check(none.Debris == 0f, $"debris clamps to 0 (got {none.Debris})");
        checks.Check(s.Intensity == SkyFawkesSettings.MaxIntensity, $"intensity clamps to 10 (got {s.Intensity})");
        checks.Check(s.TrailLength == 0f, $"trail length clamps to 0 (got {s.TrailLength})");
        checks.Check(s.HullGlow == SkyFawkesSettings.MaxHullGlow, $"hull glow clamps to 10 (got {s.HullGlow})");
        var within = new SkyFawkesSettings { Intensity = 6.5f, TrailLength = 9.75f, HullGlow = 3f, Debris = 4f };
        within.Validate();
        checks.Check(within.Intensity == 6.5f && within.TrailLength == 9.75f && within.HullGlow == 3f && within.Debris == 4f,
            "values above the old maximums (3, 3, 2, 2) are kept");
        checks.Check(s.PreviewSpeedKms == SkyFawkesSettings.MinPreviewSpeedKms, $"preview speed clamps to 0.5 km/s (got {s.PreviewSpeedKms})");
        checks.Check(s.PreviewDensity == SkyFawkesSettings.MaxPreviewDensity, $"preview density clamps to 1 (got {s.PreviewDensity})");

        var bad = new SkyFawkesSettings
        {
            Intensity = float.NaN,
            TrailLength = float.PositiveInfinity,
            HullGlow = float.NegativeInfinity,
            Debris = float.NaN,
            PreviewSpeedKms = float.NaN,
            PreviewDensity = float.NaN,
            Quality = (PlasmaQuality)7,
            PreviewFlow = (PreviewFlow)(-3),
        };
        bad.Validate();
        checks.Check(bad.Intensity == SkyFawkesSettings.DefaultIntensity
                     && bad.TrailLength == SkyFawkesSettings.DefaultTrailLength
                     && bad.HullGlow == SkyFawkesSettings.DefaultHullGlow
                     && bad.Debris == SkyFawkesSettings.DefaultDebris,
            "non-finite look values fall back to their defaults");
        checks.Check(bad.PreviewSpeedKms == SkyFawkesSettings.DefaultPreviewSpeedKms
                     && bad.PreviewDensity == SkyFawkesSettings.DefaultPreviewDensity,
            "non-finite preview values fall back to their defaults");
        checks.Check(bad.Quality == PlasmaQuality.Medium, "an unknown quality becomes Medium");
        checks.Check(bad.PreviewFlow == PreviewFlow.Velocity, "an unknown preview flow becomes Velocity");

        var reset = new SkyFawkesSettings { Enabled = false, Intensity = 2f, PreviewEnabled = true, Quality = PlasmaQuality.High, GasBody = "Mars" };
        reset.ResetToDefaults();
        checks.Check(reset.PersistedEquals(new SkyFawkesSettings()) && !reset.PreviewEnabled && reset.GasBody is null,
            "reset restores every default, preview off, each vehicle's own gas");

        var gas = new SkyFawkesSettings { GasBody = "  Mars " };
        gas.Validate();
        var blank = new SkyFawkesSettings { GasBody = "   " };
        blank.Validate();
        checks.Check(gas.GasBody == "Mars" && blank.GasBody is null, "the gas body is trimmed, and a blank one means each vehicle's own");
        checks.Check(gas.Clone().GasBody == "Mars", "the gas body is copied with the rest");
        checks.Check(!SettingsFile.Serialize(gas).Contains("Mars", StringComparison.Ordinal), "the gas body is never written to disk");
    }

    private static void AdvancedLook(CheckRunner checks, string root)
    {
        var s = new SkyFawkesSettings();
        checks.Check(s.Saturation == 1f && s.TrailBrightness == 1f && s.ShockThickness == 1f && s.Streakiness == 1f && s.FlowSpeed == 1f
                     && s.LightStrength == 1f && s.SparkBrightness == 1f && s.SparkLength == 1f && s.SparkSize == 1f && s.AdvancedLookIsDefault,
            "every advanced look setting defaults to 1, the calibrated look");
        checks.Check(s.Look == LookSettings.Default, "at the defaults the look the solver gets is LookSettings.Default");

        var high = new SkyFawkesSettings
        {
            Saturation = 5f, TrailBrightness = 12f, ShockThickness = 9f, Streakiness = 3f, FlowSpeed = 7f,
            LightStrength = 11f, SparkBrightness = 40f, SparkLength = 10.5f, SparkSize = 100f,
        };
        high.Validate();
        checks.Check(high.Saturation == 3f && high.TrailBrightness == 10f && high.ShockThickness == 2f && high.Streakiness == 2f
                     && high.FlowSpeed == 4f && high.LightStrength == 10f && high.SparkBrightness == 10f && high.SparkLength == 10f
                     && high.SparkSize == 10f,
            "the maximums: saturation 3, shock thickness 2, streakiness 2, flow speed 4, the rest 10");
        var low = new SkyFawkesSettings
        {
            Saturation = -1f, TrailBrightness = -1f, ShockThickness = 0.1f, Streakiness = -1f, FlowSpeed = -2f,
            LightStrength = -1f, SparkBrightness = -1f, SparkLength = -1f, SparkSize = -1f,
        };
        low.Validate();
        checks.Check(low.Saturation == 0f && low.TrailBrightness == 0f && low.ShockThickness == 0.5f && low.Streakiness == 0f
                     && low.FlowSpeed == 0f && low.LightStrength == 0f && low.SparkBrightness == 0f && low.SparkLength == 0f && low.SparkSize == 0f,
            "the minimums: shock thickness 0.5, the rest 0");
        var bad = new SkyFawkesSettings
        {
            Saturation = float.NaN, TrailBrightness = float.PositiveInfinity, ShockThickness = float.NaN, Streakiness = float.NegativeInfinity,
            FlowSpeed = float.NaN, LightStrength = float.NaN, SparkBrightness = float.NaN, SparkLength = float.NaN, SparkSize = float.NaN,
        };
        bad.Validate();
        checks.Check(bad.AdvancedLookIsDefault, "non-finite advanced look values fall back to 1");

        var look = new SkyFawkesSettings
        {
            Intensity = 2f, Saturation = 0.5f, TrailBrightness = 2f, ShockThickness = 1.5f, Streakiness = 1.75f, FlowSpeed = 0.25f,
            LightStrength = 3f, SparkBrightness = 4f, SparkLength = 5f, SparkSize = 6f,
        };
        checks.Check(look.Look == new LookSettings(2f, 1f, 1f, 1f, 0.5f, 2f, 1.5f, 1.75f, 0.25f, 3f, 4f, 5f, 6f),
            "each setting goes to its own place in the look the solver gets");
        checks.Check(!look.AdvancedLookIsDefault, "a changed advanced look is not the default");

        string path = Path.Combine(root, "advanced", SettingsFile.FileName);
        SettingsFile.Save(look, path);
        SkyFawkesSettings loaded = SettingsFile.Load(path, out _);
        checks.Check(loaded.PersistedEquals(look) && loaded.Look == look.Look, "the advanced look is saved and loaded exactly");
        foreach (Action<SkyFawkesSettings> change in new Action<SkyFawkesSettings>[]
                 {
                     x => x.Saturation = 2f, x => x.TrailBrightness = 2f, x => x.ShockThickness = 2f, x => x.Streakiness = 2f,
                     x => x.FlowSpeed = 2f, x => x.LightStrength = 2f, x => x.SparkBrightness = 2f, x => x.SparkLength = 2f,
                     x => x.SparkSize = 2f,
                 })
        {
            var changed = new SkyFawkesSettings();
            change(changed);
            var copied = new SkyFawkesSettings();
            copied.CopyFrom(changed);
            checks.Check(!changed.PersistedEquals(new SkyFawkesSettings()) && copied.PersistedEquals(changed) && !changed.AdvancedLookIsDefault,
                "each advanced look setting is compared, copied and counted as a change");
        }

        string older = Path.Combine(root, "advanced", "older.json");
        File.WriteAllText(older, "{ \"Intensity\": 2.5, \"Debris\": 3 }");
        SkyFawkesSettings fromOlder = SettingsFile.Load(older, out string? notice);
        checks.Check(notice is null && fromOlder.Intensity == 2.5f && fromOlder.AdvancedLookIsDefault,
            "a settings file from before the advanced look loads with it at the calibrated look");

        look.ResetAdvancedLook();
        checks.Check(look.AdvancedLookIsDefault && look.Intensity == 2f, "resetting the advanced look leaves the other settings as they are");
        var all = new SkyFawkesSettings { Saturation = 0f, SparkSize = 3f };
        all.ResetToDefaults();
        checks.Check(all.AdvancedLookIsDefault, "reset to defaults resets the advanced look too");
    }

    private static void RoundTrip(CheckRunner checks, string root)
    {
        string path = Path.Combine(root, "round-trip", SettingsFile.FileName);
        var s = new SkyFawkesSettings
        {
            Enabled = false,
            Intensity = 2.25f,
            TrailLength = 0.5f,
            HullGlow = 1.75f,
            Debris = 0.25f,
            Quality = PlasmaQuality.High,
            CastLight = false,
            DebugTimings = true,
            PreviewEnabled = true,
            PreviewSpeedKms = 11.5f,
            PreviewDensity = 3.5e-6f,
            PreviewFlow = PreviewFlow.BellyFirst,
        };
        SettingsFile.Save(s, path);
        checks.Check(File.Exists(path), "save creates the folder and the file");
        string text = File.ReadAllText(path);
        checks.Check(!text.Contains("PreviewEnabled", StringComparison.Ordinal), "the preview switch is never written");
        checks.Check(text.Contains("\"High\"", StringComparison.Ordinal) && text.Contains("\"BellyFirst\"", StringComparison.Ordinal),
            "enums are written by name");

        SkyFawkesSettings loaded = SettingsFile.Load(path, out string? notice);
        checks.Check(notice is null, $"a clean file loads without a notice ({notice})");
        checks.Check(loaded.PersistedEquals(s), "every saved value round-trips exactly");
        checks.Check(!loaded.PreviewEnabled, "preview loads as off");
        checks.Check(loaded.Debris == 0.25f && !new SkyFawkesSettings { Debris = 0.5f }.PersistedEquals(new SkyFawkesSettings()),
            "debris is saved, loaded and compared");
        var copy = new SkyFawkesSettings();
        copy.CopyFrom(s);
        checks.Check(copy.Debris == 0.25f, "debris is copied");
    }

    private static void PartialFiles(CheckRunner checks, string root)
    {
        string folder = Path.Combine(root, "partial");
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, SettingsFile.FileName);

        SkyFawkesSettings missing = SettingsFile.Load(path, out string? notice);
        checks.Check(missing.PersistedEquals(new SkyFawkesSettings()) && notice is null, "a missing file gives defaults quietly");
        checks.Check(!File.Exists(path), "loading a missing file does not create one");

        File.WriteAllText(path, "{ \"Intensity\": 2.5, \"SomethingFromTheFuture\": { \"x\": [1, 2] } }");
        SkyFawkesSettings partial = SettingsFile.Load(path, out notice);
        checks.Check(partial.Intensity == 2.5f, "a partial file keeps the values it has");
        checks.Check(partial.TrailLength == 1f && partial.Quality == PlasmaQuality.Medium && partial.Enabled,
            "a partial file fills the rest with defaults");
        checks.Check(notice is null && !File.Exists(path + SettingsFile.CorruptSuffix), "unknown fields are ignored, not treated as corruption");

        File.WriteAllText(path, "{ \"quality\": \"ultra\", \"PreviewFlow\": 99, \"HullGlow\": 0.25, \"Intensity\": 40 }");
        SkyFawkesSettings repaired = SettingsFile.Load(path, out notice);
        checks.Check(repaired.Quality == PlasmaQuality.Medium, "an unknown quality name loads as Medium");
        checks.Check(repaired.PreviewFlow == PreviewFlow.Velocity, "an unknown preview flow number loads as Velocity");
        checks.Check(repaired.HullGlow == 0.25f, "other fields survive a bad enum (case-insensitive names)");
        checks.Check(repaired.Intensity == SkyFawkesSettings.MaxIntensity, "out-of-range values are clamped on load");
        checks.Check(notice is null, "repairable values are not reported as corruption");

        File.WriteAllText(path, "{ \"Intensity\": \"NaN\", \"TrailLength\": \"2\", \"quality\": \"low\" }");
        SkyFawkesSettings named = SettingsFile.Load(path, out _);
        checks.Check(named.Intensity == SkyFawkesSettings.DefaultIntensity, "a NaN value loads as its default");
        checks.Check(named.TrailLength == 2f, "numbers written as strings are accepted");
        checks.Check(named.Quality == PlasmaQuality.Low, "enum names are case-insensitive");
    }

    private static void CorruptFiles(CheckRunner checks, string root)
    {
        string folder = Path.Combine(root, "corrupt");
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, SettingsFile.FileName);

        const string garbage = "{ \"Intensity\": 2.0, \"Enab";
        File.WriteAllText(path, garbage);
        SkyFawkesSettings loaded = SettingsFile.Load(path, out string? notice);
        checks.Check(loaded.PersistedEquals(new SkyFawkesSettings()), "a truncated file gives defaults");
        checks.Check(notice is not null, "a truncated file is reported");
        string aside = path + SettingsFile.CorruptSuffix;
        checks.Check(File.Exists(aside) && File.ReadAllText(aside) == garbage, "the truncated file is kept aside unchanged");
        checks.Check(File.Exists(path) && SettingsFile.Load(path, out string? second).PersistedEquals(new SkyFawkesSettings()) && second is null,
            "a clean defaults file replaces it");

        File.WriteAllText(path, "[1, 2, 3]");
        SkyFawkesSettings array = SettingsFile.Load(path, out notice);
        checks.Check(array.PersistedEquals(new SkyFawkesSettings()) && notice is not null, "a JSON array is treated as corrupt");
        checks.Check(File.ReadAllText(aside) == "[1, 2, 3]", "a newer corrupt file replaces the older kept copy");

        File.WriteAllText(path, "null");
        checks.Check(SettingsFile.Load(path, out notice).PersistedEquals(new SkyFawkesSettings()) && notice is not null,
            "a JSON null is treated as corrupt");

        File.WriteAllText(path, "");
        checks.Check(SettingsFile.Load(path, out notice).PersistedEquals(new SkyFawkesSettings()) && notice is not null,
            "an empty file is treated as corrupt");

        File.WriteAllText(path, "{ \"Intensity\": { \"nested\": true } }");
        checks.Check(SettingsFile.Load(path, out notice).PersistedEquals(new SkyFawkesSettings()) && notice is not null,
            "a wrongly typed value is treated as corrupt");
        checks.Check(!File.Exists(path + SettingsFile.TemporarySuffix), "recovery leaves no temporary file");
    }

    private static void AtomicSave(CheckRunner checks, string root)
    {
        string folder = Path.Combine(root, "atomic");
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, SettingsFile.FileName);
        string temporary = path + SettingsFile.TemporarySuffix;

        File.WriteAllText(temporary, "left over from a crash");
        SettingsFile.Save(new SkyFawkesSettings { Intensity = 0.75f }, path);
        checks.Check(!File.Exists(temporary), "save leaves no temporary file (and clears a stale one)");
        checks.Check(SettingsFile.Load(path, out _).Intensity == 0.75f, "the saved file holds the new values");

        SettingsFile.Save(new SkyFawkesSettings { Intensity = 1.5f }, path);
        checks.Check(SettingsFile.Load(path, out _).Intensity == 1.5f && !File.Exists(temporary), "save replaces an existing file");
        checks.Check(Directory.GetFiles(folder).Length == 1, "only the settings file remains in the folder");

        var invalid = new SkyFawkesSettings { Intensity = float.NaN, Quality = (PlasmaQuality)9 };
        SettingsFile.Save(invalid, path);
        SkyFawkesSettings repaired = SettingsFile.Load(path, out _);
        checks.Check(repaired.Intensity == SkyFawkesSettings.DefaultIntensity && repaired.Quality == PlasmaQuality.Medium,
            "save validates before writing");

        string blocked = Path.Combine(folder, "blocked");
        Directory.CreateDirectory(blocked);
        bool threw = false;
        try
        {
            SettingsFile.Save(new SkyFawkesSettings(), blocked);
        }
        catch (IOException)
        {
            threw = true;
        }
        catch (UnauthorizedAccessException)
        {
            threw = true;
        }

        checks.Check(threw, "saving over a directory throws");
        checks.Check(!File.Exists(blocked + SettingsFile.TemporarySuffix), "a failed save removes its temporary file");
    }

    private static void Autosaver(CheckRunner checks, string root)
    {
        string folder = Path.Combine(root, "autosave");
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, SettingsFile.FileName);
        var settings = new SkyFawkesSettings();
        var saver = new SettingsAutosaver(path, settings);

        checks.Check(!saver.Observe(settings, 0.0) && !File.Exists(path), "nothing is written while nothing changed");

        settings.Intensity = 2f;
        checks.Check(!saver.Observe(settings, 10.0), "a fresh change is not written at once");
        checks.Check(saver.HasPendingChanges, "the change is pending");
        settings.Intensity = 2.5f;
        checks.Check(!saver.Observe(settings, 10.8), "a further change restarts the quiet period");
        checks.Check(!saver.Observe(settings, 11.5), "still inside the quiet period after the last change");
        checks.Check(saver.Observe(settings, 11.9) && File.Exists(path), "written once the change has been quiet for a second");
        checks.Check(SettingsFile.Load(path, out _).Intensity == 2.5f, "the latest value was written");
        checks.Check(!saver.Observe(settings, 20.0) && saver.SaveCount == 1, "no second write without a change");

        settings.TrailLength = 0.5f;
        saver.Observe(settings, 30.0);
        settings.TrailLength = 1f;
        checks.Check(!saver.Observe(settings, 30.2) && !saver.HasPendingChanges, "a change undone before saving is not written");

        settings.PreviewEnabled = true;
        checks.Check(!saver.Observe(settings, 40.0) && !saver.HasPendingChanges, "the session-only preview switch never triggers a write");

        settings.HullGlow = 0.5f;
        saver.Observe(settings, 50.0);
        checks.Check(saver.Flush(settings) && SettingsFile.Load(path, out _).HullGlow == 0.5f, "flush writes a pending change at once");
        checks.Check(saver.Flush(settings) && saver.SaveCount == 2, "flush without a change does not write");
        checks.Check(!File.Exists(path + SettingsFile.TemporarySuffix), "autosave leaves no temporary file");

        // Steady state: observing an unchanged object must not allocate (it runs every frame).
        saver.Observe(settings, 60.0);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) saver.Observe(settings, 61.0 + i);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        checks.Check(allocated == 0, $"observing unchanged settings allocates nothing (got {allocated} bytes)");

        string blocked = Path.Combine(folder, "blocked");
        Directory.CreateDirectory(blocked);
        var failing = new SettingsAutosaver(blocked, new SkyFawkesSettings());
        var changed = new SkyFawkesSettings { Intensity = 0.25f };
        failing.Observe(changed, 0.0);
        checks.Check(!failing.Observe(changed, 2.0) && failing.LastError is not null, "a failed write is reported, not thrown");
        checks.Check(!failing.Observe(changed, 3.0), "a failed write waits before retrying");
        checks.Check(!failing.Flush(changed) && failing.HasPendingChanges, "flush reports the failure and keeps the change pending");
    }
}
