using System.Text.Json.Nodes;
using SkyFawkes.Physics;
using SkyFawkes.Rendering;
using SkyFawkes.Settings;
using KSA;

namespace SkyFawkes.Runtime;

/// <summary>The runtime's answers to <see cref="AgentCommands"/>. Main thread, like everything else here.</summary>
internal sealed partial class ReentryRuntime
{
    internal string AgentState()
    {
        var effects = new JsonArray();
        for (int i = 0; i < _effects.Count; i++)
        {
            VehicleEffect effect = _effects[i];
            effects.Add(new JsonObject
            {
                ["vehicle"] = effect.Vehicle.Id,
                ["wallTemperature"] = Number(effect.WallTemperature, 1),
                ["preview"] = effect.WasPreview,
                ["meshState"] = effect.MeshState.ToString(),
                ["meshVertices"] = effect.Mesh?.VertexCount ?? 0,
                ["meshTriangles"] = effect.Mesh?.TriangleCount ?? 0,
                // Spark emitters appended to the uploaded mesh (0 without a baked mesh).
                ["emitters"] = effect.GpuMesh?.EmitterCount ?? 0,
                // Streamer roots appended after them (0 without a baked mesh).
                ["streamerRoots"] = effect.GpuMesh?.StreamerCount ?? 0,
                ["bakeMilliseconds"] = Number(effect.BakeMilliseconds, 1),
                ["meshError"] = effect.MeshError,
                ["secondsSinceNeeded"] = Number(_realTime - effect.LastSeen, 2),
            });
        }

        ControlledDiagnostics d = _diagnostics;
        JsonObject? controlled = null;
        if (d.Valid)
        {
            controlled = new JsonObject
            {
                ["vehicle"] = Program.ControlledVehicle?.Id,
                ["preview"] = d.Preview,
                ["flight"] = d.Status.ToString(),
                ["airFromPhysics"] = d.FromPhysics,
                ["body"] = d.Body?.Id,
                ["mixture"] = d.MixtureId,
                ["gasBody"] = d.GasBody,
                ["gasSource"] = d.GasSource,
                ["gasFault"] = d.GasFault,
                ["altitude"] = Number(d.Altitude, 1),
                ["speed"] = Number(d.Speed, 2),
                ["mach"] = Number(d.Mach, 3),
                ["density"] = Number(d.Density, 12),
                // False: too slow and too cold for an effect, or no model for this atmosphere; the rest is then zero.
                ["evaluated"] = d.Evaluated,
                ["heatFlux"] = Number(d.HeatFlux, 1),
                ["shockTemperature"] = Number(d.ShockTemperature, 1),
                ["brightness"] = Number(d.Brightness, 6),
                ["wallTemperature"] = Number(d.WallTemperature, 1),
                ["standoff"] = Number(d.Standoff, 4),
                // The sheath's standoff as drawn: with the shock-thickness setting.
                ["drawnStandoff"] = Number(d.DrawnStandoff, 4),
                ["noseRadius"] = Number(d.NoseRadius, 4),
                // What the look settings make of this state: the streaming speed that drives every motion (body radii
                // a second, before the game's speed; flow speed), the light's level (light strength; 0 without Cast
                // light), the streak contrast (streakiness), the colours of the shock layer and the wake as drawn,
                // each divided by its largest channel (saturation), and the peak radiance of the wake column and the
                // streamers (trail brightness).
                ["scrollRate"] = Number(d.ScrollRate, 3),
                ["lightIntensity"] = Number(d.LightIntensity, 4),
                // How the lights flicker: the most either way (0 at the onset of the glow, which is steady), and this
                // frame's multipliers on the shock light and the wake light (their mean over time is 1).
                ["lightFlicker"] = Number(d.LightFlickerDepth, 4),
                ["lightFactors"] = new JsonArray(Number(d.LightFactors.X, 4), Number(d.LightFactors.Y, 4)),
                ["streakContrast"] = Number(d.StreakContrast, 4),
                ["shockColor"] = Color(d.ShockColor),
                ["wakeColor"] = Color(d.WakeColor),
                ["trailRadiance"] = Number(d.TrailRadiance, 4),
                // The wake column: its cross-section's semi-axes (m), where along the flow no wake starts behind (m
                // from the mesh's centre, downstream positive), the tilt of the plane it leaves the body on (metres
                // along the flow per metre across, along each axis; 0 flying along an axis of symmetry), how far
                // upstream of that station the plane passes the centre (m), how strongly the sheltered side's
                // streamers are drawn together (1 for a compact hull, 0 for a sprawling craft), the length of the
                // longest wisps as drawn (m) and the share of the trail that a trail-length setting below 1 cuts
                // off (0 at 1 or more; the streamers' length below is cut by the same share).
                ["wake"] = new JsonObject
                {
                    ["major"] = Number(d.WakeMajor, 3),
                    ["minor"] = Number(d.WakeMinor, 3),
                    ["station"] = Number(d.WakeStation, 3),
                    ["slopeMajor"] = Number(d.WakeSlopeMajor, 4),
                    ["slopeMinor"] = Number(d.WakeSlopeMinor, 4),
                    ["rise"] = Number(d.WakeRise, 3),
                    ["gather"] = Number(d.Gather, 4),
                    ["length"] = Number(d.WakeLength, 2),
                    ["cut"] = Number(d.TrailCut, 4),
                },
                // The streamers: roots submitted at most (those on surfaces facing upstream shed nothing), their mean
                // spacing on the hull (m), how many of the mesh's roots lie on a wall that the hull carries on beside
                // (they shed nothing in a flow along that wall: StreamerRoots) and the length of the longest (m).
                ["streamers"] = new JsonObject
                {
                    ["roots"] = d.Streamers,
                    ["spacing"] = Number(d.StreamerSpacing, 3),
                    ["walled"] = d.StreamerWalled,
                    ["length"] = Number(d.StreamerLength, 2),
                },
                ["submitted"] = d.Submitted,
                ["wakeOnly"] = d.WakeOnly,
                // Share of spark slots alive (0..1), and spark instances submitted (a view may draw fewer).
                ["sparkRate"] = Number(d.SparkRate, 4),
                ["sparks"] = d.Sparks,
                ["meshState"] = d.MeshState.ToString(),
                ["meshVertices"] = d.MeshVertices,
                ["meshTriangles"] = d.MeshTriangles,
                // How wide the aero mesh's panels were before refinement (m), and how strongly the mesh was rounded
                // for it (0: it stands for the hull as it is; 1: wide panels, a rounded envelope).
                ["meshPanel"] = Number(d.MeshPanel, 3),
                ["meshRounding"] = Number(d.MeshRounding, 3),
                ["bakeMilliseconds"] = Number(d.BakeMilliseconds, 1),
                ["meshError"] = d.MeshError,
            };
        }

        return new JsonObject
        {
            ["ready"] = _ready,
            ["fault"] = _fault,
            ["lastError"] = RuntimeLog.LastError,
            ["enabled"] = _settings.Enabled,
            // The Mods > Sky Fawkes menu: whether its hook is installed, and in the last frame whether the hook ran
            // (the game drew its menu bar) and whether the submenu was open; then whether the settings window is open.
            ["menu"] = new JsonObject
            {
                ["installed"] = MenuInstalled,
                ["barShown"] = _menuBarShown,
                ["open"] = _menuOpen,
            },
            ["settingsWindow"] = _windowVisible,
            // Whether the window's Diagnostics section was open when the window was last drawn.
            ["diagnosticsOpen"] = _diagnosticsOpen,
            // The same for its Advanced look section.
            ["advancedLookOpen"] = _advancedLookOpen,
            ["inEditor"] = InEditor,
            // Values of the frame that was last drawn.
            ["drawsSubmitted"] = _submittedThisFrame,
            // The motion's clock (AnimationClock): its speed in the last frame and measured over the last second of
            // real time, in multiples of real time, beside the speed the game is set to and the share of it reached.
            ["animation"] = new JsonObject
            {
                ["speed"] = Number(_clock.Speed, 4),
                ["measuredRate"] = Number(_clock.MeasuredRate, 4),
                ["maxSpeed"] = AnimationClock.MaxSpeed,
                ["simulationSpeed"] = Number(Universe.GetSimulationSpeed(), 4),
                ["achievedFraction"] = Number(Universe.GetAchivedSpeedFraction(), 4),
            },
            // The gas-body diagnostic: the body chosen (null: each vehicle's own), why it gives no gas if it does not,
            // and the bodies of this star system that have an atmosphere.
            ["gas"] = new JsonObject
            {
                ["body"] = _settings.GasBody,
                ["fault"] = _settings.GasBody is not null ? _gasBodyFault : null,
                ["bodies"] = new JsonArray(GasBodies().Select(id => (JsonNode?)JsonValue.Create(id)).ToArray()),
            },
            ["controlled"] = controlled,
            ["effects"] = effects,
            ["renderer"] = new JsonObject
            {
                ["failed"] = _renderer.Failed,
                ["lastError"] = _renderer.LastError,
                ["drawsLastFrame"] = _renderer.DrawsLastFrame,
                // Of those, the main view's from inside a vehicle (IVA), recorded before the window glass; the
                // others after the translucency pass.
                ["drawsBeforeGlassLastFrame"] = _renderer.DrawsBeforeGlassLastFrame,
                // From the seat, the lights at the cabin's windows in place of the vehicle's own two, and whether the
                // game's ray tracer took them too (it lights the cabin when its ray tracing is on).
                ["windowLightsLastFrame"] = _renderer.WindowLightsLastFrame,
                ["windowLightsRayTraced"] = _renderer.WindowLightsRayTracedLastFrame,
                // The windows lit last (nearest the camera first): distance from the camera (m), the radius of the
                // disc that lets through as much (m), the normal out of the cabin (ego frame), and the light's level.
                ["windows"] = WindowsShown(),
                ["pipelines"] = _renderer.PipelineCount,
                ["shaderReloads"] = _renderer.ShaderReloads,
                // The main thread's wait for a mesh to be copied to the GPU: once per bake, a hitch if it is long.
                ["uploadMilliseconds"] = new JsonObject
                {
                    ["last"] = Number(_renderer.LastUploadMilliseconds, 3),
                    ["longest"] = Number(_renderer.LongestUploadMilliseconds, 3),
                },
            },
            ["meshBakes"] = new JsonObject
            {
                ["waiting"] = _meshes.Waiting,
                ["running"] = _meshes.Running,
                ["awaitingUpload"] = _meshes.AwaitingUpload,
                ["uploaded"] = _meshes.Uploaded,
                ["uploadFrames"] = new JsonObject
                {
                    ["last"] = _meshes.LastUploadFrames,
                    ["longest"] = _meshes.LongestUploadFrames,
                },
            },
            ["frameHookMilliseconds"] = _settings.DebugTimings
                ? new JsonObject
                {
                    ["last"] = Number(_timings.Last, 4),
                    ["average"] = Number(_timings.Average, 4),
                    ["peakLastSecond"] = Number(_timings.PeakLastSecond, 4),
                }
                : null,
            // The light hook and every view's draw hook, added up over a frame.
            ["renderHooksMilliseconds"] = _settings.DebugTimings
                ? new JsonObject
                {
                    ["last"] = Number(_hookCosts.Render.Last, 4),
                    ["average"] = Number(_hookCosts.Render.Average, 4),
                    ["peakLastSecond"] = Number(_hookCosts.Render.PeakLastSecond, 4),
                }
                : null,
            // What the frame, light and draw hooks allocated on the main thread: none of them should allocate in
            // a frame in which no mesh is baked or uploaded.
            ["hooksAllocatedBytes"] = _settings.DebugTimings
                ? new JsonObject
                {
                    ["lastFrame"] = _hookCosts.AllocatedLastFrame,
                    ["total"] = _hookCosts.AllocatedTotal,
                    ["frames"] = _hookCosts.Frames,
                }
                : null,
            ["gameProfiler"] = GameProfilerReport(),
        }.ToJsonString();
    }

    /// <summary>
    /// The mod's rows in the game's profiler (View &gt; Profiler): whether they are registered, whether the main thread
    /// and the GPU are being recorded (while the window is open), and what the profiler holds for each row (ms: the
    /// last complete frame, the average over the frames it keeps, and that average for the whole frame of the source).
    /// </summary>
    private static JsonObject GameProfilerReport()
    {
        CpuProfiler cpu = Profiler.MainThread;
        GpuProfiler gpu = Profiler.Gpu;
        return new JsonObject
        {
            ["registered"] = GameProfiler.Registered,
            ["error"] = GameProfiler.Error,
            ["recordingMainThread"] = cpu.IsActive,
            ["recordingGpu"] = gpu.IsActive && gpu.IsSupported,
            ["frame"] = Row(cpu, GameProfiler.FrameTag),
            ["lights"] = Row(cpu, GameProfiler.LightsTag),
            ["draw"] = Row(cpu, GameProfiler.DrawTag),
            ["gpu"] = Row(gpu, GameProfiler.GpuTag),
        };

        static JsonObject Row(IProfilerSource source, ProfilerTag? tag)
        {
            (double last, double average, double frameAverage, int frames) = GameProfiler.Read(source, tag);
            return new JsonObject
            {
                ["name"] = tag is null ? null : System.Text.Encoding.UTF8.GetString(tag.RawBytes),
                ["last"] = Number(last, 4),
                ["average"] = Number(average, 4),
                ["frameAverage"] = Number(frameAverage, 3),
                ["frames"] = frames,
            };
        }
    }

    /// <summary>Queues a step of the effect's animation clock; the next frame update applies it, paused or not.</summary>
    internal string AgentAnimate(string? parameters)
    {
        double seconds = 0.0;
        if (!string.IsNullOrWhiteSpace(parameters) && JsonNode.Parse(parameters) is JsonObject given && given["seconds"] is { } value)
        {
            seconds = value.GetValue<double>();
        }

        if (!double.IsFinite(seconds) || seconds < 0.0 || seconds > 60.0)
        {
            throw new ArgumentException("'seconds' must be between 0 and 60.");
        }

        _animationStep += seconds;
        return new JsonObject { ["queuedSeconds"] = _animationStep, ["paused"] = Universe.IsPaused() }.ToJsonString();
    }

    internal string AgentSettings(string? parameters)
    {
        if (!string.IsNullOrWhiteSpace(parameters) && JsonNode.Parse(parameters) is JsonObject changes)
        {
            // Read everything first, so a bad value changes nothing.
            SkyFawkesSettings next = _settings.Clone();
            bool? window = null;
            if (changes["reset"] is { } reset && reset.GetValue<bool>()) next.ResetToDefaults();
            if (changes["resetAdvancedLook"] is { } resetLook && resetLook.GetValue<bool>()) next.ResetAdvancedLook();
            foreach ((string key, JsonNode? value) in changes)
            {
                if (value is null) continue;
                switch (key)
                {
                    case "reset": break;
                    case "window": window = value.GetValue<bool>(); break;
                    case "enabled": next.Enabled = value.GetValue<bool>(); break;
                    case "intensity": next.Intensity = value.GetValue<float>(); break;
                    case "trailLength": next.TrailLength = value.GetValue<float>(); break;
                    case "hullGlow": next.HullGlow = value.GetValue<float>(); break;
                    case "debris": next.Debris = value.GetValue<float>(); break;
                    case "saturation": next.Saturation = value.GetValue<float>(); break;
                    case "trailBrightness": next.TrailBrightness = value.GetValue<float>(); break;
                    case "shockThickness": next.ShockThickness = value.GetValue<float>(); break;
                    case "streakiness": next.Streakiness = value.GetValue<float>(); break;
                    case "flowSpeed": next.FlowSpeed = value.GetValue<float>(); break;
                    case "lightStrength": next.LightStrength = value.GetValue<float>(); break;
                    case "sparkBrightness": next.SparkBrightness = value.GetValue<float>(); break;
                    case "sparkLength": next.SparkLength = value.GetValue<float>(); break;
                    case "sparkSize": next.SparkSize = value.GetValue<float>(); break;
                    case "resetAdvancedLook": break;
                    case "quality": next.Quality = ParseEnum<PlasmaQuality>(key, value); break;
                    case "castLight": next.CastLight = value.GetValue<bool>(); break;
                    case "debugTimings": next.DebugTimings = value.GetValue<bool>(); break;
                    case "previewEnabled": next.PreviewEnabled = value.GetValue<bool>(); break;
                    case "previewSpeedKms": next.PreviewSpeedKms = value.GetValue<float>(); break;
                    case "previewDensity": next.PreviewDensity = value.GetValue<float>(); break;
                    case "previewFlow": next.PreviewFlow = ParseEnum<PreviewFlow>(key, value); break;
                    case "gasBody": next.GasBody = GasBodyParameter(value); break;
                    default: throw new ArgumentException($"sky-fawkes has no setting '{key}'.");
                }
            }

            if (!next.Enabled) next.PreviewEnabled = false;
            next.Validate();
            if (next.DebugTimings != _settings.DebugTimings)
            {
                // Switching the timings on starts them, and what the hooks allocated, from nothing.
                _timings = default;
                _hookCosts = default;
            }

            _settings.CopyFrom(next);
            if (window is { } visible) _windowVisible = visible;
        }

        return new JsonObject
        {
            ["enabled"] = _settings.Enabled,
            ["intensity"] = _settings.Intensity,
            ["trailLength"] = _settings.TrailLength,
            ["hullGlow"] = _settings.HullGlow,
            ["debris"] = _settings.Debris,
            ["saturation"] = _settings.Saturation,
            ["trailBrightness"] = _settings.TrailBrightness,
            ["shockThickness"] = _settings.ShockThickness,
            ["streakiness"] = _settings.Streakiness,
            ["flowSpeed"] = _settings.FlowSpeed,
            ["lightStrength"] = _settings.LightStrength,
            ["sparkBrightness"] = _settings.SparkBrightness,
            ["sparkLength"] = _settings.SparkLength,
            ["sparkSize"] = _settings.SparkSize,
            ["quality"] = _settings.Quality.ToString(),
            ["castLight"] = _settings.CastLight,
            ["debugTimings"] = _settings.DebugTimings,
            ["previewEnabled"] = _settings.PreviewEnabled,
            ["previewSpeedKms"] = _settings.PreviewSpeedKms,
            ["previewDensity"] = _settings.PreviewDensity,
            ["previewFlow"] = _settings.PreviewFlow.ToString(),
            ["gasBody"] = _settings.GasBody,
            ["file"] = _settingsPath,
        }.ToJsonString();
    }

    /// <summary>A body of the current star system that has an atmosphere, or "" for each vehicle's own.</summary>
    private static string? GasBodyParameter(JsonNode value)
    {
        string id = value.GetValueKind() == System.Text.Json.JsonValueKind.String ? value.GetValue<string>().Trim() : throw new ArgumentException("'gasBody' must be a body's id, or \"\" for each vehicle's own.");
        if (id.Length == 0) return null;
        List<string> bodies = GasBodies();
        return bodies.Contains(id) ? id : throw new ArgumentException($"'gasBody' must be one of {string.Join(", ", bodies)}, or \"\".");
    }

    private static T ParseEnum<T>(string key, JsonNode value)
        where T : struct, Enum =>
        value.GetValueKind() == System.Text.Json.JsonValueKind.String
        && Enum.TryParse(value.GetValue<string>(), ignoreCase: true, out T parsed) && Enum.IsDefined(parsed)
            ? parsed
            : throw new ArgumentException($"'{key}' must be one of {string.Join(", ", Enum.GetNames<T>())}.");

    /// <summary>A colour as [r, g, b], rounded.</summary>
    private JsonArray WindowsShown()
    {
        var list = new JsonArray();
        foreach (PlasmaRenderer.WindowSpot w in _renderer.WindowsShown)
        {
            list.Add(new JsonObject
            {
                ["distance"] = Number(w.Distance, 3),
                ["radius"] = Number(Math.Sqrt(w.RadiusSquared), 3),
                ["out"] = new JsonArray(Number(w.Out.X, 3), Number(w.Out.Y, 3), Number(w.Out.Z, 3)),
                ["intensity"] = Number(w.Intensity, 4),
            });
        }

        return list;
    }

    private static JsonArray Color(System.Numerics.Vector3 c) => new(Number(c.X, 4), Number(c.Y, 4), Number(c.Z, 4));

    /// <summary>A rounded number, or null for NaN and infinities, which JSON cannot carry.</summary>
    private static JsonNode? Number(double value, int digits) =>
        double.IsFinite(value) ? JsonValue.Create(Math.Round(value, digits)) : null;
}
