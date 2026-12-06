using System.Diagnostics;
using System.Numerics;
using Brutal.VulkanApi;
using SkyFawkes.Geometry;
using SkyFawkes.Gpu;
using SkyFawkes.Physics;
using SkyFawkes.Rendering;
using SkyFawkes.Settings;
using HarmonyLib;
using KSA;

namespace SkyFawkes.Runtime;

/// <summary>
/// The game-facing runtime (DESIGN sections 3 and 5): per-frame sampling, entry evaluation, effect state, plasma mesh
/// lifecycle, draw submission, settings and the UI. Everything runs on the main thread except the mesh bakes.
/// </summary>
internal sealed partial class ReentryRuntime : IDisposable
{
    /// <summary>Longest real-time step taken in one frame, s (hitches do not jump the animation).</summary>
    private const double MaxRealStep = 0.25;

    /// <summary>Longest simulation step applied to the wall in one frame, s (the wall model is exact for any step).</summary>
    private const double MaxSimulationStep = 3600.0;

    /// <summary>Effects of vehicles not needed for this long (real time, s) are swept.</summary>
    private const double StaleSeconds = 10.0;

    /// <summary>Below this wall temperature (K) the hull shows nothing (hull radiance ~1e-5 at 1000 K).</summary>
    private const double ColdWallTemperature = 1000.0;

    /// <summary>Margin (K) above the ambient temperature within which a wall counts as cooled down.</summary>
    private const double CooledMargin = 25.0;

    /// <summary>Temperature a wall relaxes to outside any atmosphere, K.</summary>
    private const double SpaceTemperature = 250.0;

    /// <summary>Preview free-stream temperature, K.</summary>
    private const double PreviewTemperature = 220.0;

    /// <summary>Below this air speed (m/s) the preview's "along the velocity" choice falls back to nose first.</summary>
    private const double MinPreviewVelocity = 5.0;

    /// <summary>The 12 outward-wound triangles of the box built in <see cref="BoundingBoxMesh"/>: corners 0-3 go round
    /// the low-Z face (x, y) = (lo, lo), (hi, lo), (hi, hi), (lo, hi), and corners 4-7 the high-Z face likewise.</summary>
    private static readonly int[] BoxTriangles =
    [
        0, 2, 1, 0, 3, 2, // -Z
        4, 5, 6, 4, 6, 7, // +Z
        0, 1, 5, 0, 5, 4, // -Y
        3, 6, 2, 3, 7, 6, // +Y
        0, 4, 7, 0, 7, 3, // -X
        1, 2, 6, 1, 6, 5, // +X
    ];

    private readonly string _settingsPath;
    private readonly SkyFawkesSettings _settings;
    private readonly SettingsAutosaver _autosaver;
    private readonly PlasmaRenderer _renderer = new();
    private readonly AtmosphereCache _atmospheres = new();
    private readonly EffectTable _effects = new();
    private readonly PlasmaMeshes _meshes = new();

    private bool _ready;
    private bool _shutDown;
    private bool _disposed;
    private bool _drawListDirty;
    private string? _fault;
    private double _realTime;

    /// <summary>Seconds of animation a test asked for (<see cref="AgentAnimate"/>), applied by the next frame update.</summary>
    private double _animationStep;

    /// <summary>The motion's clock: real time at the simulation's speed, capped at ten times real time.</summary>
    private AnimationClock _clock;
    private bool _hasStep;
    private UniverseTime _lastStepTime;
    private object? _system;
    private int _submittedThisFrame;
    private ControlledDiagnostics _diagnostics;
    private FrameTimings _timings;
    private HookCosts _hookCosts;

    internal ReentryRuntime(string directory)
    {
        _settingsPath = Path.Combine(directory, SettingsFile.FileName);
        SkyFawkesSettings settings;
        try
        {
            settings = SettingsFile.Load(_settingsPath, out string? notice);
            if (notice is not null) RuntimeLog.Info(notice);
        }
        catch (Exception error)
        {
            settings = new SkyFawkesSettings();
            RuntimeLog.Report("Loading settings failed; using defaults", error);
        }

        _settings = settings;
        _autosaver = new SettingsAutosaver(_settingsPath, settings);
    }

    private static bool InEditor => Program.EditorFlag || Program.Editor is not null;

    /// <summary>Installs the game hooks; throws (and patches nothing) when a target is missing.</summary>
    internal void Initialize(Harmony harmony)
    {
        GameHooks.Install(harmony);
        GameProfiler.Register();
        if (GameProfiler.Error is { } refused) RuntimeLog.Info("The game's profiler will not show the mod's rows: " + refused);
        GameHooks.Runtime = this;
        _ready = true;
    }

    internal void SetInitializationFault(string message)
    {
        _fault = "Initialization failed: " + message;
        _ready = false;
        _windowVisible = true;
        if (ReferenceEquals(GameHooks.Runtime, this)) GameHooks.Runtime = null;
    }

    // ------------------------------------------------------------------ frame (Program.OnFrameEditor postfix)

    internal void Frame(double dtPlayer)
    {
        if (!_ready || _shutDown || _disposed) return;
        bool timed = _settings.DebugTimings;
        (long Ticks, long Bytes) mark = timed ? HookCosts.Mark() : default;
        if (timed) _hookCosts.NextFrame(mark.Ticks / (double)Stopwatch.Frequency);
        bool zone = GameProfiler.BeginFrame();
        try
        {
            _autosaver.Observe(_settings, Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
            double dt = double.IsFinite(dtPlayer) ? Math.Clamp(dtPlayer, 0.0, MaxRealStep) : 0.0;
            _realTime += dt;
            double simulationDt = ConsumeSimulationStep();

            object? system = Universe.CurrentSystem;
            if (!ReferenceEquals(system, _system))
            {
                if (_system is not null) ResetWorld();
                _system = system;
            }

            if (!_settings.Enabled || InEditor || _renderer.Failed)
            {
                ClearDrawList();
                _diagnostics = default;
                Sweep();
                return;
            }

            // What the last frame submitted is the best guess at this one. A hull that only cools keeps its effect
            // for minutes and submits nothing; the first submission after such frames makes the check itself.
            _renderer.BeginFrame(mayDraw: _submittedThisFrame > 0);
            _drawListDirty = false;
            _submittedThisFrame = 0;
            if (_renderer.Failed) return;

            _meshes.AdoptUploads(_renderer);
            // The motion runs at the speed the simulation reaches, capped (AnimationClock); a test can step it while
            // paused (skyfawkes.animate), which gives frames a known time apart with nothing else changing.
            double animationDt = _clock.Advance(dt, Universe.GetSimulationSpeed(), Universe.GetAchivedSpeedFraction()) + _animationStep;
            UpdateVehicles(dt, simulationDt, animationDt);
            _animationStep = 0.0;
            _meshes.Pump(_renderer);
            Sweep();
        }
        catch (Exception error)
        {
            RuntimeLog.ReportOnce("Frame update", error);
        }
        finally
        {
            GameProfiler.EndCpu(zone);
            if (timed)
            {
                _timings.Record(Stopwatch.GetElapsedTime(mark.Ticks).TotalMilliseconds, Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
                _hookCosts.Add(mark, render: false);
            }
        }
    }

    /// <summary>The simulation time the displayed state advanced by since the last frame, s: 0 while paused or when
    /// no new solver step was applied. <c>Universe.GetLastSimStep()</c> (KSA/Universe.cs:2522) is set from the step
    /// applied in <c>ApplyVehicleSolvers</c>; its <c>DeltaTime</c> already includes the warp factor and is 0 at speed 0.</summary>
    private double ConsumeSimulationStep()
    {
        SimStep step = Universe.GetLastSimStep();
        bool fresh = !_hasStep || step.NextTime != _lastStepTime;
        _hasStep = true;
        _lastStepTime = step.NextTime;
        double dt = step.DeltaTime;
        return fresh && double.IsFinite(dt) && dt > 0.0 ? Math.Min(dt, MaxSimulationStep) : 0.0;
    }

    private void UpdateVehicles(double dt, double simulationDt, double animationDt)
    {
        ReadOnlySpan<Vehicle> vehicles = Program.VehiclesInFrame;
        Vehicle? controlled = Program.ControlledVehicle;
        bool sawControlled = false;
        for (int i = 0; i < vehicles.Length; i++)
        {
            Vehicle vehicle = vehicles[i];
            if (vehicle is null || vehicle.IsDisposed) continue;
            bool isControlled = ReferenceEquals(vehicle, controlled);
            sawControlled |= isControlled;
            try
            {
                UpdateVehicle(vehicle, isControlled, dt, simulationDt, animationDt);
            }
            catch (Exception error)
            {
                RuntimeLog.ReportOnce("Vehicle update", error);
            }
        }

        if (!sawControlled) _diagnostics = default;
    }

    private void UpdateVehicle(Vehicle vehicle, bool controlled, double dt, double simulationDt, double animationDt)
    {
        // Every vehicle of the star system comes through here in every frame. One that is not flown, has no effect
        // and either stands on something or is above its body's atmosphere (or round a body without one) needs
        // nothing: Sample would answer GroundContact or NoAtmosphere and the next test would return.
        VehicleEffect? effect = null;
        if (_effects.Count > 0) _effects.TryGet(vehicle, out effect);
        if (!controlled && effect is null && FlightSampler.NotFlyingInAir(vehicle)) return;

        bool preview = controlled && _settings.PreviewEnabled;
        FlightStatus status = FlightSampler.Sample(vehicle, out FlightSample sample);
        if (controlled) BeginDiagnostics(vehicle, status, in sample, preview);
        if (effect is not null && effect.WasPreview && !preview)
        {
            // The preview's wall temperature was never real: continue from the ambient temperature.
            effect.WasPreview = false;
            effect.WallTemperature = status == FlightStatus.NoAtmosphere ? SpaceTemperature : sample.Stream.Temperature;
        }

        if (!preview && status != FlightStatus.InAtmosphere)
        {
            if (effect is not null)
            {
                double ambient = status == FlightStatus.NoAtmosphere ? SpaceTemperature : sample.Stream.Temperature;
                Coast(effect, ambient, simulationDt);
                if (controlled) EndDiagnostics(effect);
            }

            return;
        }

        // Atmosphere and free stream. The gas-body diagnostic swaps the gas and keeps the flight.
        AtmosphereEntry? gas = GasOverride();
        AtmosphereEntry? entry;
        FreeStream stream;
        if (preview)
        {
            PhysicalAtmosphere? atmosphere = sample.Atmosphere;
            entry = gas ?? (atmosphere is not null ? _atmospheres.Get(atmosphere.Mixture) : null);
            entry ??= _atmospheres.EarthAir;
            stream = PreviewStream(entry);
        }
        else
        {
            entry = gas ?? _atmospheres.Get(sample.Atmosphere!.Mixture);
            stream = sample.Stream;
        }

        double mach = stream.SpeedOfSound > 0.0 ? stream.Speed / stream.SpeedOfSound : 0.0;
        if (controlled)
        {
            _diagnostics.MixtureId = entry?.Model.Id;
            _diagnostics.GasBody = gas is not null ? _settings.GasBody : null;
            _diagnostics.GasSource = entry?.GasSource;
            _diagnostics.GasFault = entry?.GameGas?.FaultReason;
            _diagnostics.Speed = stream.Speed;
            _diagnostics.Density = stream.Density;
            _diagnostics.Mach = mach;
        }

        // Cheap early out before any physics: an atmosphere we cannot model, or slow with a cold wall. Nothing is
        // created for such a vehicle; an existing effect only cools.
        bool coldWall = effect is null || effect.WallTemperature < ColdWallTemperature;
        if (entry is null || (!preview && !(mach >= EntryModel.MinPlasmaMach) && coldWall))
        {
            if (effect is not null)
            {
                Coast(effect, stream.Temperature, simulationDt);
                if (controlled) EndDiagnostics(effect);
            }

            return;
        }

        effect ??= _effects.Create(vehicle, stream.Temperature);
        effect.LastSeen = _realTime;
        effect.WasPreview = preview;
        QualityProfile quality = _settings.QualityProfile;
        _meshes.Track(effect, vehicle, quality.BakeResolution, _renderer);

        Vector3 target = preview ? PreviewFlowDirection(vehicle, in sample) : Downstream(FlightSampler.AirVelocityAsmb(vehicle, in sample));
        effect.SmoothFlow(target, dt);

        // Geometry: the baked plasma mesh (sheath and wake) or the bounding box (wake only).
        PlasmaGpuMesh? gpuMesh = effect.GpuMesh;
        PlasmaMeshData? geometry = gpuMesh is not null ? effect.Mesh : null;
        FlowExposure? exposure = geometry is not null ? effect.Exposure : null;
        if (geometry is null)
        {
            gpuMesh = null;
            geometry = BoundingBoxMesh(effect, vehicle);
        }

        if (geometry is null || geometry.VertexCount == 0)
        {
            effect.WallTemperature = WallModel.Advance(effect.WallTemperature, stream.Temperature, simulationDt);
            if (controlled) EndDiagnostics(effect);
            return;
        }

        ref readonly FlowFootprint footprint = ref effect.FootprintFor(geometry, exposure);
        double noseRadius = PlasmaLookSolver.NoseRadius(in footprint);
        if (preview)
        {
            double steady = EntryModel.SteadyWallTemperature(in stream, entry.Model, entry.Gas, noseRadius);
            effect.WallTemperature = double.IsFinite(steady) && steady > 0.0 ? steady : stream.Temperature;
        }

        EntryState state = EntryModel.Evaluate(in stream, entry.Model, entry.Gas, noseRadius, effect.WallTemperature);
        if (!preview) effect.WallTemperature = WallModel.Advance(effect.WallTemperature, state.WallEquilibriumTemperature, simulationDt);

        var frame = new PlasmaFrameParams
        {
            FlowDirection = effect.Flow,
            Phase = effect.Phase,
            SheathLayers = gpuMesh is not null ? quality.SheathLayers : 0,
            WakeTubes = quality.WakeTubes,
            // The sparks read their emitters from the baked mesh; the bounding-box stand-in has none.
            SparkCount = gpuMesh is not null ? PlasmaLookSolver.SparkSlots(quality.SparkCount, _settings.Debris) : 0,
            // So do the streamers their roots.
            StreamerCount = gpuMesh is not null ? quality.StreamerCount : 0,
            Seed = effect.Seed,
        };
        LookSettings look = _settings.Look;
        PlasmaLook result = PlasmaLookSolver.Solve(in state, entry.Model, in footprint, in stream, effect.WallTemperature, in look, ref frame);
        effect.AdvancePhase(result.ScrollRate, animationDt);

        bool submitted = false;
        // The lights surge and flicker with the gas: the same phase as the drawing, so they pause with the game.
        float flickerDepth = _settings.CastLight ? LightFlicker.Depth((float)state.Brightness) : 0f;
        uint flickerSeed = unchecked((uint)frame.Seed);
        float shockFactor = LightFlicker.Factor(frame.Phase, flickerSeed, LightFlicker.ShockLight, flickerDepth);
        float wakeFactor = LightFlicker.Factor(frame.Phase, flickerSeed, LightFlicker.WakeLight, flickerDepth);
        if (result.Visible)
        {
            var item = new PlasmaDrawItem
            {
                Vehicle = vehicle,
                Mesh = gpuMesh,
                MeshCenterAsmb = geometry.Center,
                BoundRadius = geometry.BoundRadius,
                Frame = frame,
                LightColor = result.LightColor,
                LightIntensity = _settings.CastLight ? result.LightIntensity : 0f,
                LightFlickerDepth = flickerDepth,
                ShockLightFactor = shockFactor,
                WakeLightFactor = wakeFactor,
            };
            if (IsFinite(in item))
            {
                _renderer.Submit(in item);
                _drawListDirty = true;
                _submittedThisFrame++;
                submitted = true;
            }
            else
            {
                RuntimeLog.WarnOnce("non-finite-frame", "Skipped a plasma draw with non-finite parameters (reported once).");
            }
        }

        if (controlled)
        {
            _diagnostics.Evaluated = true;
            _diagnostics.HeatFlux = state.ConvectiveHeatFlux;
            _diagnostics.ShockTemperature = state.ShockTemperature;
            _diagnostics.Brightness = state.Brightness;
            _diagnostics.Standoff = state.Standoff;
            _diagnostics.DrawnStandoff = PlasmaPushBuilder.DrawnStandoff(in frame);
            _diagnostics.ScrollRate = result.ScrollRate;
            _diagnostics.LightIntensity = _settings.CastLight ? result.LightIntensity : 0f;
            _diagnostics.LightFlickerDepth = flickerDepth;
            _diagnostics.LightFactors = new System.Numerics.Vector2(shockFactor, wakeFactor);
            _diagnostics.StreakContrast = frame.StreakContrast;
            _diagnostics.ShockColor = ColorOf(frame.ShockRadiance);
            _diagnostics.WakeColor = ColorOf(frame.WakeRadiance);
            _diagnostics.TrailRadiance = Peak(frame.WakeRadiance) * PlasmaPushBuilder.TrailBrightness(in frame);
            _diagnostics.Gather = frame.Gather;
            _diagnostics.WakeMajor = frame.WakeMajor;
            _diagnostics.WakeMinor = frame.WakeMinor;
            _diagnostics.WakeStation = frame.WakeStation;
            _diagnostics.WakeSlopeMajor = frame.WakeSlopeMajor;
            _diagnostics.WakeSlopeMinor = frame.WakeSlopeMinor;
            _diagnostics.WakeRise = frame.WakeRise;
            _diagnostics.WakeLength = frame.WakeLength;
            _diagnostics.TrailCut = frame.TrailCut;
            _diagnostics.NoseRadius = noseRadius;
            _diagnostics.Submitted = submitted;
            _diagnostics.WakeOnly = gpuMesh is null;
            _diagnostics.StreamerLength = frame.StreamerLength;
            // Instances submitted at most; which of them shed depends on the attitude, and a view may draw fewer.
            _diagnostics.Streamers = submitted && gpuMesh is not null ? Math.Min(frame.StreamerCount, gpuMesh.StreamerCount) : 0;
            _diagnostics.StreamerSpacing = gpuMesh?.StreamerSpacing ?? 0f;
            _diagnostics.StreamerWalled = gpuMesh is not null ? effect.StreamerWalled : 0;
            _diagnostics.SparkRate = frame.SparkRate;
            // Instances submitted; a view draws fewer or none when the vehicle is small on screen.
            _diagnostics.Sparks = submitted && frame.SparkRate > 0f && frame.SparkBrightness > 0f && gpuMesh is not null
                ? PlasmaLookSolver.SparkInstances(frame.SparkCount, gpuMesh.EmitterCount)
                : 0;
            EndDiagnostics(effect);
        }
    }

    /// <summary>Only lets the wall cool (no physics, no draw); keeps the state while it is still warm.</summary>
    private void Coast(VehicleEffect effect, double ambientTemperature, double simulationDt)
    {
        double ambient = double.IsFinite(ambientTemperature) && ambientTemperature > 0.0 ? ambientTemperature : SpaceTemperature;
        effect.WallTemperature = WallModel.Advance(effect.WallTemperature, ambient, simulationDt);
        if (effect.WallTemperature > ambient + CooledMargin) effect.LastSeen = _realTime;
    }

    private FreeStream PreviewStream(AtmosphereEntry entry)
    {
        double density = _settings.PreviewDensity;
        double speed = _settings.PreviewSpeedKms * 1000.0;
        double gasConstant = entry.Model.SpecificGasConstant;
        double gamma = entry.Mixture?.ComputeGamma(PreviewTemperature) ?? entry.Model.ColdGamma;
        if (!(gamma > 1.0) || !double.IsFinite(gamma)) gamma = 1.4;
        double pressure = density * gasConstant * PreviewTemperature;
        double soundSpeed = Math.Sqrt(gamma * gasConstant * PreviewTemperature);
        return new FreeStream(density, pressure, PreviewTemperature, soundSpeed, speed);
    }

    /// <summary>
    /// The preview's downstream flow in assembly axes. Assumed axes (research/aero-mesh.md 3.1 and the game's
    /// ENU body frame, KSA/VehicleReferenceFrameEx.cs:57-87 with Vehicle.BODY2UPFRAME = diag(1,-1,-1)): +X is the nose,
    /// +Z the belly (down in level flight). Air moves past a vehicle opposite to the way it travels.
    /// </summary>
    private Vector3 PreviewFlowDirection(Vehicle vehicle, in FlightSample sample) => _settings.PreviewFlow switch
    {
        PreviewFlow.Velocity when sample.AirSpeed > MinPreviewVelocity => Downstream(FlightSampler.AirVelocityAsmb(vehicle, in sample)),
        PreviewFlow.TailFirst => Vector3.UnitX,
        PreviewFlow.BellyFirst => -Vector3.UnitZ,
        _ => -Vector3.UnitX,
    };

    private static Vector3 Downstream(Vector3 airVelocity)
    {
        float length = airVelocity.Length();
        return length > 1e-6f && float.IsFinite(length) ? -airVelocity / length : -Vector3.UnitX;
    }

    /// <summary>
    /// The wake-only stand-in: the vehicle's bounding box as a 12-triangle mesh, rebuilt only when the box changes by
    /// more than 5 %. Source: <c>Vehicle.BoundingBoxHalfExtentsAsmb</c> (KSA/Vehicle.cs:622, float3 from
    /// <c>Props.BoundingBoxAsmb</c>) and <c>VehicleProperties.GeometricCenterAsmb</c> (VehicleProperties.cs:21, the box
    /// centre in assembly axes), both main-thread copies published by the solver.
    /// </summary>
    private static PlasmaMeshData? BoundingBoxMesh(VehicleEffect effect, Vehicle vehicle)
    {
        Brutal.Numerics.float3 half = vehicle.BoundingBoxHalfExtentsAsmb;
        Brutal.Numerics.float3 center = vehicle.Props.GeometricCenterAsmb;
        var halfExtents = new Vector3(half.X, half.Y, half.Z);
        var middle = new Vector3(center.X, center.Y, center.Z);
        if (!(halfExtents.X > 0.01f && halfExtents.Y > 0.01f && halfExtents.Z > 0.01f)
            || !float.IsFinite(halfExtents.X + halfExtents.Y + halfExtents.Z + middle.X + middle.Y + middle.Z))
        {
            return null;
        }

        if (effect.BoxMesh is not null)
        {
            float scale = MathF.Max(halfExtents.X, MathF.Max(halfExtents.Y, halfExtents.Z));
            Vector3 extentChange = Vector3.Abs(halfExtents - effect.BoxHalfExtents);
            float centerChange = Vector3.Distance(middle, effect.BoxCenter);
            if (MathF.Max(extentChange.X, MathF.Max(extentChange.Y, extentChange.Z)) <= 0.05f * scale && centerChange <= 0.05f * scale)
                return effect.BoxMesh;
        }

        Vector3 lo = middle - halfExtents, hi = middle + halfExtents;
        Vector3[] corners =
        [
            new(lo.X, lo.Y, lo.Z), new(hi.X, lo.Y, lo.Z), new(hi.X, hi.Y, lo.Z), new(lo.X, hi.Y, lo.Z),
            new(lo.X, lo.Y, hi.Z), new(hi.X, lo.Y, hi.Z), new(hi.X, hi.Y, hi.Z), new(lo.X, hi.Y, hi.Z),
        ];
        effect.BoxMesh = PlasmaMeshBuilder.Build(corners, BoxTriangles, new PlasmaMeshOptions());
        effect.BoxHalfExtents = halfExtents;
        effect.BoxCenter = middle;
        return effect.BoxMesh;
    }

    /// <summary>A radiance's colour: divided by its largest channel, black when it is black.</summary>
    private static Vector3 ColorOf(Vector3 radiance)
    {
        float peak = Peak(radiance);
        return peak > 0f && float.IsFinite(peak) ? radiance / peak : Vector3.Zero;
    }

    private static float Peak(Vector3 v) => MathF.Max(v.X, MathF.Max(v.Y, v.Z));

    private static bool IsFinite(in PlasmaDrawItem item)
    {
        ref readonly PlasmaFrameParams f = ref item.Frame;
        float sum = item.MeshCenterAsmb.X + item.MeshCenterAsmb.Y + item.MeshCenterAsmb.Z + item.BoundRadius
            + item.LightColor.X + item.LightColor.Y + item.LightColor.Z + item.LightIntensity
            + item.LightFlickerDepth + item.ShockLightFactor + item.WakeLightFactor
            + f.FlowDirection.X + f.FlowDirection.Y + f.FlowDirection.Z + f.Phase
            + f.ReferenceRadius + f.FrontExtent + f.Standoff
            + f.WakeMajor + f.WakeMinor + f.WakeAngle + f.WakeStation + f.WakeLength
            + f.WakeSlopeMajor + f.WakeSlopeMinor + f.WakeRise + f.Gather
            + f.ShockRadiance.X + f.ShockRadiance.Y + f.ShockRadiance.Z
            + f.WakeRadiance.X + f.WakeRadiance.Y + f.WakeRadiance.Z
            + f.HullRadiance.X + f.HullRadiance.Y + f.HullRadiance.Z
            + f.Raggedness + f.StreakContrast + f.TrailCut + f.SparkRate + f.StreamerLength
            + f.TrailBrightness + f.ShockThickness + f.SparkBrightness + f.SparkLength + f.SparkSize;
        // A sum of finite floats can overflow only for absurd magnitudes, which are rejected as well.
        return float.IsFinite(sum) && item.BoundRadius > 0f;
    }

    /// <summary>Retires effects of vehicles that are gone or have not needed one for <see cref="StaleSeconds"/>.</summary>
    private void Sweep()
    {
        for (int i = _effects.Count - 1; i >= 0; i--)
        {
            VehicleEffect effect = _effects[i];
            if (!effect.Vehicle.IsDisposed && _realTime - effect.LastSeen <= StaleSeconds) continue;
            _meshes.Release(effect, _renderer);
            _effects.RemoveAt(i);
        }
    }

    /// <summary>Empties the renderer's draw list once after drawing stops (disabled, editor, world change).</summary>
    private void ClearDrawList()
    {
        if (!_drawListDirty || _shutDown) return;
        _renderer.BeginFrame();
        _drawListDirty = false;
    }

    // ------------------------------------------------------------------ other hooks

    /// <summary><c>Program.UpdateRenderingResources(int)</c> prefix.</summary>
    internal void SubmitLights()
    {
        if (!_ready || _shutDown || !_settings.Enabled || !_settings.CastLight || _submittedThisFrame == 0 || InEditor) return;
        bool zone = GameProfiler.BeginLights();
        try
        {
            if (!_settings.DebugTimings)
            {
                _renderer.SubmitLights();
                return;
            }

            (long Ticks, long Bytes) mark = HookCosts.Mark();
            _renderer.SubmitLights();
            _hookCosts.Add(mark, render: true);
        }
        finally
        {
            GameProfiler.EndCpu(zone);
        }
    }

    /// <summary><c>PartModelGlass.Shared.WriteCommandsColor</c> prefix: the main view from inside a vehicle, before the
    /// window glass.</summary>
    internal void DrawBeforeGlass(IViewport viewport, CommandBuffer commandBuffer)
    {
        // As Draw: nothing was submitted in most frames, and this is then all the hook does, once a frame. Outside IVA
        // the view test returns before the profiler's zone.
        if (!_ready || _shutDown || !_settings.Enabled || _submittedThisFrame == 0
            || !PlasmaRenderer.DrawsBeforeGlass(viewport)) return;
        bool zone = GameProfiler.BeginDraw();
        try
        {
            if (!_settings.DebugTimings)
            {
                _renderer.DrawBeforeGlass(viewport, commandBuffer);
                return;
            }

            (long Ticks, long Bytes) mark = HookCosts.Mark();
            _renderer.DrawBeforeGlass(viewport, commandBuffer);
            _hookCosts.Add(mark, render: true);
        }
        finally
        {
            GameProfiler.EndCpu(zone);
        }
    }

    /// <summary><c>SuperMeshRenderSystem.RenderTranslucencyPass</c> postfix.</summary>
    internal void Draw(IViewport viewport, CommandBuffer commandBuffer, bool useCustomRenderPass)
    {
        // Nothing was submitted in most frames of a game: this is all the hook then does, once for every view.
        if (!_ready || _shutDown || !_settings.Enabled || _submittedThisFrame == 0) return;
        bool zone = GameProfiler.BeginDraw();
        try
        {
            if (!_settings.DebugTimings)
            {
                _renderer.Draw(viewport, commandBuffer, useCustomRenderPass);
                return;
            }

            (long Ticks, long Bytes) mark = HookCosts.Mark();
            _renderer.Draw(viewport, commandBuffer, useCustomRenderPass);
            _hookCosts.Add(mark, render: true);
        }
        finally
        {
            GameProfiler.EndCpu(zone);
        }
    }

    /// <summary>Forgets everything tied to the current world (<c>Program.OnGameLoaded</c> postfix, system change).
    /// Main thread, outside command recording.</summary>
    internal void ResetWorld()
    {
        if (_disposed || _shutDown) return;
        _meshes.CancelAll();
        for (int i = 0; i < _effects.Count; i++) _renderer.RetireMesh(_effects[i].GpuMesh);
        _effects.Clear();
        _atmospheres.Clear();
        ForgetGasBody();
        _diagnostics = default;
        _hasStep = false;
        _system = null;
        // This frame's draw list may name vehicles of the old world (loads apply after the frame hook).
        _renderer.BeginFrame();
        _drawListDirty = false;
        _submittedThisFrame = 0;
    }

    /// <summary>Writes pending settings now (restart, shutdown).</summary>
    internal void FlushSettings()
    {
        if (!_autosaver.Flush(_settings)) RuntimeLog.Info("Could not save settings: " + _autosaver.LastError);
    }

    /// <summary><c>Program.Dispose()</c> prefix: the last moment the Vulkan device is alive.</summary>
    internal void Shutdown()
    {
        if (_shutDown) return;
        _shutDown = true;
        _ready = false;
        Cleanup(FlushSettings, "Saving settings");
        Cleanup(_meshes.CancelAll, "Cancelling mesh bakes");
        _effects.Clear();
        _atmospheres.Clear();
        Cleanup(_renderer.Dispose, "Renderer shutdown");
    }

    /// <summary>StarMap unload: runs after the device is gone, so it never touches the GPU.</summary>
    internal void Unload()
    {
        if (_disposed) return;
        if (!_shutDown)
        {
            Cleanup(FlushSettings, "Saving settings");
            Cleanup(_meshes.CancelAll, "Cancelling mesh bakes");
            _effects.Clear();
            _atmospheres.Clear();
        }

        _ready = false;
        _disposed = true;
        if (ReferenceEquals(GameHooks.Runtime, this)) GameHooks.Runtime = null;
    }

    public void Dispose() => Unload();

    private static void Cleanup(Action action, string what)
    {
        try
        {
            action();
        }
        catch (Exception error)
        {
            RuntimeLog.Report(what + " failed", error);
        }
    }
}
