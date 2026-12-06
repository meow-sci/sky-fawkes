using System.Diagnostics;
using System.Globalization;
using System.Text;
using Brutal.ImGuiApi;
using Brutal.Numerics;
using SkyFawkes.Settings;
using KSA;

namespace SkyFawkes.Runtime;

internal sealed partial class ReentryRuntime
{
    private const string WindowTitle = "Sky Fawkes | Settings";

    /// <summary>The label of the menu StarMap draws for the entries mods register with its menu service.</summary>
    private const string ModsMenuLabel = "Mods";
    private const string MenuLabel = "Sky Fawkes";

    private static readonly float4 ErrorColor = new(1f, 0.3f, 0.3f, 1f);

    private bool _windowVisible;
    private bool _diagnosticsOpen;
    private bool _advancedLookOpen;

    /// <summary>What the controlled vehicle saw this frame, for the diagnostics section. Plain values and references
    /// to existing strings only: filling it never allocates.</summary>
    private struct ControlledDiagnostics
    {
        public bool Valid;
        public bool Preview;
        public FlightStatus Status;
        public bool FromPhysics;
        public IParentBody? Body;
        public string? MixtureId;

        /// <summary>The body the gas was taken from in place of the vehicle's own (the gas-body diagnostic), or null.</summary>
        public string? GasBody;
        public string? GasSource;
        public string? GasFault;
        public double Altitude;
        public double Speed;
        public double Mach;
        public double Density;
        public bool Evaluated;
        public double HeatFlux;
        public double ShockTemperature;
        public double Brightness;
        public double WallTemperature;
        public double Standoff;
        public double DrawnStandoff;
        public double ScrollRate;
        public double LightIntensity;
        public double LightFlickerDepth;
        public System.Numerics.Vector2 LightFactors;
        public double StreakContrast;
        public System.Numerics.Vector3 ShockColor;
        public System.Numerics.Vector3 WakeColor;
        public double TrailRadiance;
        public double Gather;
        public double WakeMajor;
        public double WakeMinor;
        public double WakeStation;
        public double WakeSlopeMajor;
        public double WakeSlopeMinor;
        public double WakeRise;
        public double WakeLength;
        public double TrailCut;
        public double NoseRadius;
        public bool Submitted;
        public bool WakeOnly;
        public double SparkRate;
        public int Sparks;
        public double StreamerLength;
        public double StreamerSpacing;
        public int Streamers;
        public int StreamerWalled;
        public PlasmaMeshState MeshState;
        public int MeshVertices;
        public int MeshTriangles;
        public float MeshPanel;
        public float MeshRounding;
        public double BakeMilliseconds;
        public string? MeshError;
    }

    /// <summary>Frame-hook cost while "Debug timings" is on, ms.</summary>
    private struct FrameTimings
    {
        public double Last;
        public double Average;
        public double Peak;
        public double PeakLastSecond;
        public double WindowStart;

        public void Record(double milliseconds, double nowSeconds)
        {
            Last = milliseconds;
            Average = Average <= 0.0 ? milliseconds : Average + 0.05 * (milliseconds - Average);
            if (milliseconds > Peak) Peak = milliseconds;
            if (nowSeconds - WindowStart < 1.0) return;
            PeakLastSecond = Peak;
            Peak = 0.0;
            WindowStart = nowSeconds;
        }
    }

    /// <summary>
    /// What the hooks that run every frame cost while "Debug timings" is on, beyond the frame hook's time: the time
    /// of the render hooks (the light hook and every view's draw hook, added up over a frame) and the memory all of
    /// them allocate on the main thread. A frame is closed by the next frame hook.
    /// </summary>
    private struct HookCosts
    {
        /// <summary>Render hooks of the last whole frame, ms.</summary>
        public FrameTimings Render;

        /// <summary>Bytes the frame, light and draw hooks allocated in the last whole frame.</summary>
        public long AllocatedLastFrame;

        /// <summary>The same, added up since the timings were switched on, and the frames it was added up over.</summary>
        public long AllocatedTotal;

        public long Frames;
        private long _renderTicks;
        private long _allocated;
        private bool _open;

        /// <summary>The memory this thread has allocated so far and the time now: what <see cref="Add"/> measures from.</summary>
        public static (long Ticks, long Bytes) Mark() => (Stopwatch.GetTimestamp(), GC.GetAllocatedBytesForCurrentThread());

        /// <summary>Closes the frame before, at the start of a frame hook.</summary>
        public void NextFrame(double nowSeconds)
        {
            if (_open)
            {
                Render.Record(_renderTicks * 1000.0 / Stopwatch.Frequency, nowSeconds);
                AllocatedLastFrame = _allocated;
                AllocatedTotal += _allocated;
                Frames++;
            }

            _open = true;
            _renderTicks = 0;
            _allocated = 0;
        }

        /// <summary>Adds one hook's cost since <paramref name="mark"/> to the frame.</summary>
        public void Add((long Ticks, long Bytes) mark, bool render)
        {
            _allocated += GC.GetAllocatedBytesForCurrentThread() - mark.Bytes;
            if (render) _renderTicks += Stopwatch.GetTimestamp() - mark.Ticks;
        }
    }

    private void BeginDiagnostics(Vehicle vehicle, FlightStatus status, in FlightSample sample, bool preview)
    {
        _diagnostics = default;
        _diagnostics.Valid = true;
        _diagnostics.Preview = preview;
        _diagnostics.Status = status;
        _diagnostics.FromPhysics = sample.FromPhysics;
        _diagnostics.Body = sample.Body;
        _diagnostics.Altitude = sample.Altitude;
        _diagnostics.Speed = sample.AirSpeed;
        if (status != FlightStatus.NoAtmosphere)
        {
            _diagnostics.Density = sample.Stream.Density;
            _diagnostics.Mach = sample.Stream.SpeedOfSound > 0.0 ? sample.AirSpeed / sample.Stream.SpeedOfSound : 0.0;
        }
    }

    private void EndDiagnostics(VehicleEffect effect)
    {
        _diagnostics.WallTemperature = effect.WallTemperature;
        _diagnostics.MeshState = effect.MeshState;
        _diagnostics.MeshVertices = effect.Mesh?.VertexCount ?? 0;
        _diagnostics.MeshTriangles = effect.Mesh?.TriangleCount ?? 0;
        _diagnostics.MeshPanel = effect.Mesh?.InputPanel ?? 0f;
        _diagnostics.MeshRounding = effect.Mesh?.Rounding ?? 0f;
        _diagnostics.BakeMilliseconds = effect.BakeMilliseconds;
        _diagnostics.MeshError = effect.MeshError;
    }

    // ------------------------------------------------------------------ menu (Program.DrawProgramMenusHook postfix)

    /// <summary>Whether the menu hook is installed. Reported by <c>skyfawkes.state</c> with the two flags below:
    /// nothing else can tell a hidden menu bar from a missing hook.</summary>
    internal bool MenuInstalled { get; set; }

    // Whether the hook ran (the game drew its menu bar) and whether the mod's submenu was open, in the interface
    // pass that has just finished; the "drawn" pair is the pass in progress. DrawUi moves one to the other.
    private bool _menuBarShown;
    private bool _menuOpen;
    private bool _menuBarDrawn;
    private bool _menuOpenDrawn;

    /// <summary>
    /// Mods > Sky Fawkes > Enabled, Settings. StarMap's menu service can only add a plain item to its Mods menu (no
    /// submenu, no check mark), so the submenu is drawn here instead. Dear ImGui appends to a menu that was already
    /// begun this frame under the same label, so it lands in the Mods menu StarMap has drawn for the entries other
    /// mods registered with it, and makes that menu when StarMap has drawn none.
    /// </summary>
    internal void DrawMenu()
    {
        if (_disposed) return;
        _menuBarDrawn = true;
        if (!ImGuiHelper.BeginMenu(ModsMenuLabel)) return;
        try
        {
            // What each of the game's own menus does while it is open: without it a menu bar set to hide itself
            // goes away, and the menu with it, as soon as the pointer moves down onto the entries.
            if (Program.HoveredViewport is IGameViewportLifecycle viewport) viewport.SetMenuBarInUse(true);
            if (!ImGuiHelper.BeginMenu(MenuLabel)) return;
            try
            {
                _menuOpenDrawn = true;
                if (ImGui.MenuItem("Enabled", default(ImString), _settings.Enabled, _ready)) SetEnabled(!_settings.Enabled);
                if (ImGui.MenuItem("Settings", default(ImString), _windowVisible)) _windowVisible = !_windowVisible;
            }
            finally
            {
                ImGui.EndMenu();
            }
        }
        finally
        {
            ImGui.EndMenu();
        }
    }

    private void SetEnabled(bool enabled)
    {
        _settings.Enabled = enabled;
        if (!enabled) _settings.PreviewEnabled = false;
    }

    // ------------------------------------------------------------------ settings window ([StarMapAfterGui])

    internal void DrawUi()
    {
        // StarMap calls this once a frame after the game has drawn its interface, the menu bar included.
        _menuBarShown = _menuBarDrawn;
        _menuOpen = _menuOpenDrawn;
        _menuBarDrawn = false;
        _menuOpenDrawn = false;
        if (_disposed || !_windowVisible || !Program.DrawUI) return;
        try
        {
            ImGui.SetNextWindowViewport(ImGui.GetMainViewport().ID);
            ImGui.SetNextWindowSize(new float2(430, 520), ImGuiCond.FirstUseEver);
            ImGui.SetNextWindowSizeConstraints(new float2(360, 240), new float2(float.MaxValue));
            bool draw = ImGui.Begin(WindowTitle, ref _windowVisible);
            try
            {
                if (draw) DrawWindowContents();
            }
            finally
            {
                ImGui.End();
            }
        }
        catch (Exception error)
        {
            RuntimeLog.ReportOnce("Settings window", error);
        }
    }

    private void DrawWindowContents()
    {
        if (_fault is not null) ImGui.TextColored(ErrorColor, _fault);
        if (_renderer.Failed) ImGui.TextColored(ErrorColor, "Rendering stopped: " + (_renderer.LastError ?? "unknown error"));
        if (_autosaver.LastError is { } saveError) ImGui.TextColored(ErrorColor, "Could not save settings: " + saveError);

        ImGui.PushStyleVar(ImGuiStyleVar.CellPadding, new float2(6, 6));
        try
        {
            DrawEffectSettings();
            DrawAdvancedLook();
            DrawPreviewSettings();
            DrawDiagnostics();
        }
        finally
        {
            ImGui.PopStyleVar();
        }

        ImGui.Separator();
        if (ImGui.Button("  Reset to defaults  ")) ResetSettings();
        ImGui.SetItemTooltip("Restores every Sky Fawkes setting to its default; saved automatically.");
    }

    private void DrawEffectSettings()
    {
        ImGui.SeparatorText("Effect");
        ImGui.TextDisabled("Drag a value, or double-click it to type one.");
        if (!BeginSettingsTable("##effect")) return;
        try
        {
            bool enabled = _settings.Enabled;
            float intensity = _settings.Intensity;
            float trail = _settings.TrailLength;
            float hullGlow = _settings.HullGlow;
            float debris = _settings.Debris;
            int quality = (int)_settings.Quality;
            bool castLight = _settings.CastLight;
            bool changed = false;

            Row("Enabled", "Draw re-entry plasma on vehicles flying through an atmosphere.");
            if (ImGui.Checkbox("##Enabled", ref enabled)) { SetEnabled(enabled); }

            Row("Intensity", "Brightness of the shock layer and trail. 1 is the calibrated look; 0 to 10.");
            changed |= LookDrag("##Intensity", ref intensity, SkyFawkesSettings.MaxIntensity);

            Row("Trail length", "Length of the glowing wake behind the vehicle. 1 is the calibrated look; 0 to 10.");
            changed |= LookDrag("##TrailLength", ref trail, SkyFawkesSettings.MaxTrailLength);

            Row("Hull glow", "Incandescence of the heated hull. 0 turns it off; 1 is the calibrated look; up to 10.");
            changed |= LookDrag("##HullGlow", ref hullGlow, SkyFawkesSettings.MaxHullGlow);

            Row("Debris streaks", "Bits breaking off the hot windward surfaces and streaking away. 0 turns them off; 1 is the calibrated look; above 1 cooler places shed too and more streaks are drawn, up to 10.");
            changed |= LookDrag("##Debris", ref debris, SkyFawkesSettings.MaxDebris);

            Row("Quality", "Sheath layers, wake tubes, debris streaks and the resolution of the flow-exposure bake. Changing it rebakes vehicle shapes.");
            changed |= ImGui.Combo("##Quality", ref quality, "Low\0Medium\0High\0\0");

            Row("Cast light", "Lets the plasma light up the vehicle and its surroundings.");
            changed |= ImGui.Checkbox("##CastLight", ref castLight);

            if (changed)
            {
                _settings.Intensity = intensity;
                _settings.TrailLength = trail;
                _settings.HullGlow = hullGlow;
                _settings.Debris = debris;
                _settings.Quality = (PlasmaQuality)quality;
                _settings.CastLight = castLight;
                _settings.Validate();
            }
        }
        finally
        {
            ImGui.EndTable();
        }
    }

    /// <summary>The advanced look settings (DESIGN 5.3), collapsed until opened. Each is 1 for the calibrated look.</summary>
    private void DrawAdvancedLook()
    {
        bool open = ImGui.CollapsingHeader("Advanced look");
        _advancedLookOpen = open;
        if (!open) return;
        ImGui.TextDisabled("Each is 1 for the calibrated look.");
        if (BeginSettingsTable("##advancedLook"))
        {
            try
            {
                float saturation = _settings.Saturation;
                float trailBrightness = _settings.TrailBrightness;
                float shockThickness = _settings.ShockThickness;
                float streakiness = _settings.Streakiness;
                float flowSpeed = _settings.FlowSpeed;
                float lightStrength = _settings.LightStrength;
                float sparkBrightness = _settings.SparkBrightness;
                float sparkLength = _settings.SparkLength;
                float sparkSize = _settings.SparkSize;
                bool changed = false;

                Row("Colour saturation", "Colour of the shock layer, the trail and the light: 0 is white at the same brightness, 1 the gas's own colour, up to 3 more vivid.");
                changed |= RangeDrag("##Saturation", ref saturation, 0f, SkyFawkesSettings.MaxSaturation);

                Row("Trail brightness", "Brightness of the wake and the streamers behind the vehicle against the glow at its front. 0 turns them off; up to 10.");
                changed |= LookDrag("##TrailBrightness", ref trailBrightness, SkyFawkesSettings.MaxTrailBrightness);

                Row("Shock layer", "How far the glowing shock layer stands off the hull: 0.5 hugs it, up to 2 is a thick halo.");
                changed |= RangeDrag("##ShockThickness", ref shockThickness, SkyFawkesSettings.MinShockThickness, SkyFawkesSettings.MaxShockThickness);

                Row("Streakiness", "0 is an even glow, 1 the streaks the air gives, 2 fully streaked, with dark gaps, in any air.");
                changed |= RangeDrag("##Streakiness", ref streakiness, 0f, SkyFawkesSettings.MaxStreakiness);

                Row("Flow speed", "How fast the gas streams past, and so the pace of every motion of the effect, debris streaks included. 0 stops it; up to 4.");
                changed |= RangeDrag("##FlowSpeed", ref flowSpeed, 0f, SkyFawkesSettings.MaxFlowSpeed);

                Row("Light strength", "How strongly the plasma lights the vehicle and its surroundings, with Cast light on. 0 to 10.");
                changed |= LookDrag("##LightStrength", ref lightStrength, SkyFawkesSettings.MaxLightStrength);

                Row("Spark brightness", "Brightness of the debris streaks. 0 hides them; up to 10.");
                changed |= LookDrag("##SparkBrightness", ref sparkBrightness, SkyFawkesSettings.MaxSparkBrightness);

                Row("Spark length", "Length of the debris streaks' tails. 0 makes them dots; up to 10.");
                changed |= LookDrag("##SparkLength", ref sparkLength, SkyFawkesSettings.MaxSparkLength);

                Row("Spark size", "Width of the debris streaks, never thinner than about a pixel. Up to 10.");
                changed |= LookDrag("##SparkSize", ref sparkSize, SkyFawkesSettings.MaxSparkSize);

                if (changed)
                {
                    _settings.Saturation = saturation;
                    _settings.TrailBrightness = trailBrightness;
                    _settings.ShockThickness = shockThickness;
                    _settings.Streakiness = streakiness;
                    _settings.FlowSpeed = flowSpeed;
                    _settings.LightStrength = lightStrength;
                    _settings.SparkBrightness = sparkBrightness;
                    _settings.SparkLength = sparkLength;
                    _settings.SparkSize = sparkSize;
                    _settings.Validate();
                }
            }
            finally
            {
                ImGui.EndTable();
            }
        }

        ImGui.BeginDisabled(_settings.AdvancedLookIsDefault);
        if (ImGui.Button("  Reset advanced look  ")) _settings.ResetAdvancedLook();
        ImGui.EndDisabled();
        ImGui.SetItemTooltip("Puts these back to the calibrated look; the settings above stay as they are.");
    }

    private void DrawPreviewSettings()
    {
        ImGui.SeparatorText("Preview");
        ImGui.TextDisabled("Shows the plasma on the controlled vehicle as if it were entering at the speed and air density below. Never saved as on.");
        if (!BeginSettingsTable("##preview")) return;
        try
        {
            bool preview = _settings.PreviewEnabled;
            float speed = _settings.PreviewSpeedKms;
            float density = _settings.PreviewDensity;
            int flow = (int)_settings.PreviewFlow;
            bool changed = false;

            Row("Preview", "Overrides the controlled vehicle's flight state. Uses the current body's air, or Earth air where there is none; the hull is shown at its steady temperature.");
            ImGui.BeginDisabled(!_settings.Enabled);
            changed |= ImGui.Checkbox("##Preview", ref preview);
            ImGui.EndDisabled();

            Row("Speed", "Air speed, km/s (LEO return about 7.8, lunar return about 11, Galileo at Jupiter about 47).");
            changed |= LogDrag("##PreviewSpeed", ref speed, SkyFawkesSettings.MinPreviewSpeedKms, SkyFawkesSettings.MaxPreviewSpeedKms, "%.1f km/s");

            Row("Air density", "Free-stream density, kg/m^3 (Earth: about 1e-6 at 100 km, 1e-4 at 65 km, 1.2 at sea level).");
            changed |= LogDrag("##PreviewDensity", ref density, SkyFawkesSettings.MinPreviewDensity, SkyFawkesSettings.MaxPreviewDensity, "%.2e kg/m^3");

            Row("Direction", "Where the air comes from. The vehicle's +X axis is taken as its nose and +Z as its belly. Along velocity falls back to nose first below 5 m/s.");
            changed |= ImGui.Combo("##PreviewFlow", ref flow, "Along velocity\0Tail first\0Nose first\0Belly first\0\0");

            if (changed)
            {
                _settings.PreviewEnabled = preview && _settings.Enabled;
                _settings.PreviewSpeedKms = speed;
                _settings.PreviewDensity = density;
                _settings.PreviewFlow = (PreviewFlow)flow;
                _settings.Validate();
            }
        }
        finally
        {
            ImGui.EndTable();
        }
    }

    private void DrawDiagnostics()
    {
        bool open = ImGui.CollapsingHeader("Diagnostics");
        _diagnosticsOpen = open;
        ImGui.SameLine();
        ImGui.TextDisabled("(?)");
        ImGui.SetItemTooltip("The controlled vehicle's entry state as Sky Fawkes computes it, plus renderer counters.");
        if (!open) return;

        bool timings = _settings.DebugTimings;
        if (ImGui.Checkbox("Debug timings", ref timings))
        {
            _settings.DebugTimings = timings;
            _timings = default;
            _hookCosts = default;
        }

        ImGui.SetItemTooltip("Measures the per-frame update (sampling, physics, mesh upkeep), the hooks that record lights and draws, and what they allocate.");
        if (_settings.DebugTimings)
        {
            ImGui.Text($"Frame hook: {_timings.Last:F3} ms last, {_timings.Average:F3} ms average, {_timings.PeakLastSecond:F3} ms peak (1 s)");
            ImGui.Text($"Render hooks: {_hookCosts.Render.Last:F3} ms last, {_hookCosts.Render.Average:F3} ms average, {_hookCosts.Render.PeakLastSecond:F3} ms peak (1 s)");
            ImGui.Text($"Allocated by the hooks: {_hookCosts.AllocatedLastFrame} bytes last frame, {_hookCosts.AllocatedTotal} over {_hookCosts.Frames} frames");
        }

        DrawGasBody();

        if (!BeginSettingsTable("##diagnostics")) return;
        try
        {
            ref readonly ControlledDiagnostics d = ref _diagnostics;
            if (!d.Valid)
            {
                Value("Vehicle", "no controlled vehicle in view");
            }
            else
            {
                Value("Body", d.Body?.Id ?? "none");
                Value("Atmosphere", d.MixtureId ?? (d.Status == FlightStatus.NoAtmosphere ? "none here" : "not modelled"));
                Value("State", d.Preview ? "preview" : d.Status == FlightStatus.InAtmosphere ? "free flight in air"
                    : d.Status == FlightStatus.GroundContact ? "touching the ground" : "outside the atmosphere");
                Row("Altitude", null); ImGui.Text($"{d.Altitude / 1000.0:F2} km");
                Row("Speed", null); ImGui.Text($"{d.Speed:F0} m/s");
                Row("Mach", null); ImGui.Text($"{d.Mach:F2}");
                Row("Density", d.FromPhysics ? "From the flight solver." : "From the atmosphere model.");
                ImGui.Text($"{d.Density:G3} kg/m^3");
                if (d.Evaluated)
                {
                    Row("Heating", "Stagnation-point convective heating."); ImGui.Text($"{d.HeatFlux * 1e-4:F1} W/cm^2");
                    Row("Shock temperature", null); ImGui.Text($"{d.ShockTemperature:F0} K");
                    Row("Brightness B", null); ImGui.Text($"{d.Brightness:F3}");
                    Row("Standoff", "Physical shock standoff, and as drawn."); ImGui.Text($"{d.Standoff:G3} m (drawn {d.DrawnStandoff:G3} m)");
                    Row("Nose radius", null); ImGui.Text($"{d.NoseRadius:F2} m");
                    Value("Drawn", d.Submitted ? (d.WakeOnly ? "wake only (no shape yet)" : "sheath and wake") : "nothing (too faint)");
                    Row("Debris streaks", "Share of spark slots alive, and spark instances submitted."); ImGui.Text($"rate {d.SparkRate:F2}, {d.Sparks} sparks");
                }

                Row("Wall temperature", null); ImGui.Text($"{d.WallTemperature:F0} K");
                Row("Shock gas", d.GasFault); ImGui.Text($"{d.GasSource ?? "-"}");
                Row("Mesh", d.MeshError); ImGui.Text($"{MeshStateName(d.MeshState)}: {d.MeshVertices} verts, {d.MeshTriangles} tris, bake {d.BakeMilliseconds:F0} ms");
            }

            Row("Effects tracked", null); ImGui.Text($"{_effects.Count} (bakes: {_meshes.Waiting} queued, {_meshes.Running} running)");
            Row("Draws last frame", null); ImGui.Text($"{_renderer.DrawsLastFrame} ({_submittedThisFrame} submitted)");
            Row("Pipelines", null); ImGui.Text($"{_renderer.PipelineCount}");
            Row("Last error", null);
            string? lastError = _renderer.LastError ?? RuntimeLog.LastError;
            if (lastError is null) ImGui.TextDisabled("none");
            else ImGui.TextWrapped(lastError);
        }
        finally
        {
            ImGui.EndTable();
        }

        if (ImGui.Button("  Copy diagnostics  ")) ImGui.SetClipboardText(DiagnosticsText());
    }

    /// <summary>The gas-body diagnostic: which body's atmosphere every effect takes its gas from. Session only.</summary>
    private void DrawGasBody()
    {
        if (!BeginSettingsTable("##gas")) return;
        try
        {
            Row("Gas from", "Takes the gas (composition, colour, heating) of every effect from this body's atmosphere instead of the one each vehicle flies through; speed, density and temperature stay the vehicle's own. For trying the looks of other atmospheres. Not saved.");
            string? chosen = _settings.GasBody;
            if (ImGui.BeginCombo("##GasBody", chosen ?? OwnGasLabel))
            {
                try
                {
                    if (ImGui.Selectable(OwnGasLabel, chosen is null)) SetGasBody(null);
                    foreach (string id in GasBodies())
                    {
                        if (ImGui.Selectable(id, id == chosen)) SetGasBody(id);
                    }
                }
                finally
                {
                    ImGui.EndCombo();
                }
            }
        }
        finally
        {
            ImGui.EndTable();
        }

        if (_settings.GasBody is not null && _gasBodyFault is not null) ImGui.TextColored(ErrorColor, "Gas from: " + _gasBodyFault);
    }

    private const string OwnGasLabel = "Each vehicle's own body";

    private void SetGasBody(string? id)
    {
        _settings.GasBody = id;
        _settings.Validate();
    }

    /// <summary>A look multiplier: drag it, or double-click (or Ctrl+click) it to type a value, 0 to
    /// <paramref name="max"/>.</summary>
    private static bool LookDrag(string id, ref float value, float max) => RangeDrag(id, ref value, 0f, max);

    /// <summary>A look value from <paramref name="min"/> to <paramref name="max"/>, dragged or typed.</summary>
    private static bool RangeDrag(string id, ref float value, float min, float max) =>
        ImGui.DragFloat(id, ref value, LookDragSpeed, min, max, "%.2f", ImGuiSliderFlags.AlwaysClamp);

    /// <summary>Change of a look multiplier per pixel dragged: 0 to 10 over a thousand pixels.</summary>
    private const float LookDragSpeed = 0.01f;

    /// <summary>A value over several decades, dragged along a logarithmic scale (500 pixels end to end) or typed.</summary>
    private static bool LogDrag(string id, ref float value, float min, float max, string format) =>
        ImGui.DragFloat(id, ref value, (max - min) / 500f, min, max, format, ImGuiSliderFlags.AlwaysClamp | ImGuiSliderFlags.Logarithmic);

    private static bool BeginSettingsTable(string id)
    {
        if (!ImGui.BeginTable(id, 2, ImGuiTableFlags.NoPadOuterX)) return false;
        ImGui.TableSetupColumn("##label", ImGuiTableColumnFlags.WidthFixed, ImGui.GetFontSize() * 9f);
        ImGui.TableSetupColumn("##value", ImGuiTableColumnFlags.WidthStretch);
        return true;
    }

    /// <summary>Starts a table row with a label (and an optional tooltip on it) and moves to the value column.</summary>
    private static void Row(string label, string? tooltip)
    {
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        ImGui.Text(label);
        if (tooltip is not null && ImGui.IsItemHovered())
        {
            ImGui.BeginTooltip();
            ImGui.PushTextWrapPos(ImGui.GetFontSize() * 26f);
            ImGui.Text(tooltip);
            ImGui.PopTextWrapPos();
            ImGui.EndTooltip();
        }

        ImGui.TableNextColumn();
        ImGui.SetNextItemWidth(-1f);
    }

    private static void Value(string label, string value)
    {
        Row(label, null);
        ImGui.Text(value);
    }

    private static string MeshStateName(PlasmaMeshState state) => state switch
    {
        PlasmaMeshState.Baking => "baking",
        PlasmaMeshState.Ready => "ready",
        PlasmaMeshState.Empty => "empty (no colliders)",
        PlasmaMeshState.Failed => "failed",
        _ => "none",
    };

    private void ResetSettings()
    {
        _settings.ResetToDefaults();
        _settings.PreviewEnabled = false;
        _settings.Validate();
        _timings = default;
        _hookCosts = default;
    }

    /// <summary>Plain-text diagnostics for the clipboard (allocates; only on request).</summary>
    private string DiagnosticsText()
    {
        CultureInfo c = CultureInfo.InvariantCulture;
        ref readonly ControlledDiagnostics d = ref _diagnostics;
        var text = new StringBuilder(1024);
        text.Append(c, $"Sky Fawkes {typeof(ReentryRuntime).Assembly.GetName().Version}; KSA {typeof(Vehicle).Assembly.GetName().Version}\n");
        text.Append(c, $"Settings: {SettingsFile.Serialize(_settings).ReplaceLineEndings(" ")}\n");
        if (d.Valid)
        {
            text.Append(c, $"Body {d.Body?.Id ?? "none"}, atmosphere {d.MixtureId ?? "none"}{(d.GasBody is null ? "" : " (gas from " + d.GasBody + ")")}, state {d.Status}{(d.Preview ? " (preview)" : "")}, ")
                .Append(c, $"values from {(d.FromPhysics ? "flight solver" : "atmosphere model")}\n");
            text.Append(c, $"Altitude {d.Altitude:F0} m, speed {d.Speed:F1} m/s, Mach {d.Mach:F3}, density {d.Density:G4} kg/m^3\n");
            if (d.Evaluated)
            {
                text.Append(c, $"Heating {d.HeatFlux * 1e-4:F2} W/cm^2, shock {d.ShockTemperature:F0} K, B {d.Brightness:F4}, ")
                    .Append(c, $"standoff {d.Standoff:G4} m (drawn {d.DrawnStandoff:G4} m), nose radius {d.NoseRadius:F3} m, ")
                    .Append(c, $"drawn {(d.Submitted ? d.WakeOnly ? "wake only" : "sheath and wake" : "nothing")}, ")
                    .Append(c, $"spark rate {d.SparkRate:F3}, {d.Sparks} sparks\n");
            }

            text.Append(c, $"Wall {d.WallTemperature:F0} K; shock gas: {d.GasSource ?? "-"}{(d.GasFault is null ? "" : " (" + d.GasFault + ")")}\n");
            text.Append(c, $"Mesh {MeshStateName(d.MeshState)}: {d.MeshVertices} verts, {d.MeshTriangles} tris, bake {d.BakeMilliseconds:F1} ms")
                .Append(d.MeshError is null ? "\n" : "; " + d.MeshError + "\n");
        }
        else
        {
            text.Append("No controlled vehicle in view.\n");
        }

        text.Append(c, $"Effects {_effects.Count}, bakes queued {_meshes.Waiting}, running {_meshes.Running}, uploaded {_meshes.Uploaded}; ")
            .Append(c, $"draws last frame {_renderer.DrawsLastFrame}, submitted {_submittedThisFrame}, pipelines {_renderer.PipelineCount}; ")
            .Append(c, $"atmospheres cached {_atmospheres.Count}\n");
        if (_settings.DebugTimings)
        {
            text.Append(c, $"Frame hook {_timings.Last:F3} ms last, {_timings.Average:F3} ms average, {_timings.PeakLastSecond:F3} ms peak\n")
                .Append(c, $"Render hooks {_hookCosts.Render.Last:F3} ms last, {_hookCosts.Render.Average:F3} ms average, {_hookCosts.Render.PeakLastSecond:F3} ms peak; ")
                .Append(c, $"hooks allocated {_hookCosts.AllocatedLastFrame} bytes last frame, {_hookCosts.AllocatedTotal} over {_hookCosts.Frames} frames\n");
        }
        text.Append("Renderer: ").Append(_renderer.Failed ? "failed" : "ok").Append(", last error: ").Append(_renderer.LastError ?? "none").Append('\n');
        text.Append("Last error: ").Append(RuntimeLog.LastError ?? "none").Append('\n');
        if (_fault is not null) text.Append(_fault).Append('\n');
        return text.ToString();
    }
}
