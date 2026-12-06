using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using Brutal;
using Brutal.Numerics;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using Core;
using SkyFawkes.Geometry;
using SkyFawkes.Gpu;
using KSA;
using KSA.Rendering;
using KSA.Rendering.Lighting;
using RenderCore;
using RenderCore.Mesh;

namespace SkyFawkes.Rendering;

/// <summary>
/// Owns every Vulkan object the mod creates (pipeline layout, per-target pipelines, sheath meshes) and records the
/// plasma draws (sheath, wake, streamers, sparks) into the game's frame. All methods run on the main thread and never throw: the
/// first failure in pipeline creation, drawing or disposal latches <see cref="Failed"/>, logs once and turns the
/// renderer into a no-op.
/// </summary>
/// <remarks>
/// Frame contract (DESIGN section 3): <see cref="BeginFrame"/> then <see cref="Submit"/>, <see cref="CreateMesh"/> and
/// <see cref="RetireMesh"/> from the <c>Program.OnFrameEditor</c> postfix; <see cref="SubmitLights"/> from the
/// <c>Program.UpdateRenderingResources</c> prefix; <see cref="DrawBeforeGlass"/> from the
/// <c>PartModelGlass.Shared.WriteCommandsColor</c> prefix (the main view from inside a vehicle) and <see cref="Draw"/>
/// from the <c>SuperMeshRenderSystem.RenderTranslucencyPass</c> postfix (every other view); <see cref="Dispose"/> from the
/// <c>Program.Dispose</c> prefix. Shader modules belong to the game's shader assets and are never destroyed here. The game replaces an
/// asset's module when it recompiles the file (its asset reloader, or a development tool) and destroys the old one
/// at once, so the modules are read from the assets every frame and a change rebuilds the pipelines.
/// </remarks>
internal sealed unsafe partial class PlasmaRenderer
{
    private const string SheathVertexShaderId = "SkyFawkes_Plasma_Vert";
    private const string WakeVertexShaderId = "SkyFawkes_PlasmaWake_Vert";
    private const string FragmentShaderId = "SkyFawkes_Plasma_Frag";
    private const string SparkVertexShaderId = "SkyFawkes_PlasmaSparks_Vert";
    private const string SparkFragmentShaderId = "SkyFawkes_PlasmaSparks_Frag";
    private const string StreamerVertexShaderId = "SkyFawkes_PlasmaStreamers_Vert";
    private const string StreamerFragmentShaderId = "SkyFawkes_PlasmaStreamers_Frag";
    private const VkShaderStageFlags PushStages = VkShaderStageFlags.VertexBit | VkShaderStageFlags.FragmentBit;

    // Two unshadowed point lights per glowing vehicle. KSA's punctual lights give an irradiance of
    // intensity / distance^2 inside their range (Lighting/PunctualLighting.glsl), so a glowing region of radiance L
    // and radius R is a light of intensity about L * R^2 times a view factor. The gains are deliberately low: the
    // lights have no shadows, so they also reach surfaces the hull would really shade.

    /// <summary>Light range in body radii.</summary>
    private const float LightRangeRadii = 5f;

    private const float MinLightRadius = 0.5f;

    /// <summary>The shock light stands at least this many reference radii ahead of the nose, so it washes over the
    /// windward side instead of burning a spot into it.</summary>
    private const float ShockLightLeadRadii = 0.75f;

    /// <summary>The wake light sits this many major radii behind the wake station (at the neck, the brightest part).</summary>
    private const float WakeLightTrailRadii = 1.5f;

    /// <summary>Light intensity per unit of radiance and square metre of body cross-section radius squared.</summary>
    private const float LightAreaGain = 0.5f;

    // From the seat (the view from inside a vehicle, IVA) the cabin is lit by what its windows show: one light just
    // outside each window, in the glowing gas there, in place of the vehicle's two lights, which stand ahead of its
    // nose and behind its tail and would light the cabin through its walls. A window of radius r showing gas of
    // radiance L is a light of intensity about L * r^2 (as above); the gas there is the wake's.

    /// <summary>The most windows lit at once: the nearest to the seat. The game's ray tracer takes 14 lights in all,
    /// the cabin's own lamps among them.</summary>
    private const int MaxWindowLights = 4;

    /// <summary>Windows further from the seat than this (m) light another part of the vehicle, not this cabin.</summary>
    private const float WindowReachMetres = 8f;

    // A window's light stands one window radius r outside the middle of the glass, along its normal. A point light
    // of intensity pi L r^2 there gives the window's own irradiance both at the glass (pi L, all of the sky outside)
    // and far from it (pi L r^2 / d^2), and within 40% of a disc's in between; and it is outside the hull, so in the
    // ray tracer its light comes in through the opening only.

    /// <summary>The least distance (m) a window's light stands outside the glass, for a small window.</summary>
    private const float WindowLightLeastOut = 0.1f;

    /// <summary>A window's light per unit of radiance and square metre of window radius squared: pi, the physical
    /// value. A window of radius r showing radiance L puts an irradiance of L * pi * r^2 / d^2 on a surface d away
    /// that faces it, and the game's lights give intensity / d^2 (Lighting/PunctualLighting.glsl), so the light's
    /// intensity is L * pi * r^2.</summary>
    private const float WindowLightGain = MathF.PI;

    /// <summary>The lights' range from a window, in multiples of its distance from the seat, and at least
    /// <see cref="WindowLightMinRange"/> m: far enough to reach across the cabin.</summary>
    private const float WindowLightRangeScale = 3f;

    private const float WindowLightMinRange = 3f;

    /// <summary>A window's light flickers this many times as deep as the vehicle's lights: a window shows a small
    /// patch of the gas close by, which swings more than the whole glow does. From the seat of the test capsule
    /// (IVA scene, 30 frames a second) the window itself swings 15% either way (standard deviation); this gives the
    /// light the same.</summary>
    private const float WindowFlickerScale = 2f;

    /// <summary>The surges' share of a window light's flicker (<see cref="Physics.LightFlicker"/>): less than the
    /// vehicle's lights, as the patch of gas a window shows changes from one frame to the next (from the seat, at 30
    /// frames a second, the window's light changes by a quarter between frames on average).</summary>
    private const float WindowSurgeShare = 0.5f;

    /// <summary>
    /// The range given to a window light in the ray tracer's list (m). Its direct light ignores range, but in
    /// reflections (what the cabin's glass shows of the cabin) it adds a glow to every surface within range of a
    /// light, there to stand in for bounced light; with the cabin in range that glow outshone the plasma behind the
    /// glass. This keeps it outside the hull.
    /// </summary>
    private const float WindowLightRayTracedRange = 0.3f;

    /// <summary>
    /// The ray tracer's window lights against the frame's. Its lights have no fall-off, so without shadows each
    /// lights every surface that faces it as brightly as the seat; the ray-traced cabin also adds a bounce of the
    /// light, and its glass shows the plasma at half the brightness. This makes the light the windows add to the
    /// cabin, over the window's own brightness (both linear, from the seat of the test capsule, the median of six
    /// moments), what it is without ray tracing: 0.12.
    /// </summary>
    private const float WindowLightRayTracedGain = 0.25f;

    internal struct WindowSpot
    {
        /// <summary>The middle of the glass, ego frame (m from the camera).</summary>
        public double3 Ego;

        /// <summary>Unit normal of the glass pointing out of the cabin (away from the camera).</summary>
        public double3 Out;

        public double Distance;
        public float RadiusSquared;

        /// <summary>Which window of the vehicle this is (its own flicker).</summary>
        public int Index;

        /// <summary>The light's intensity this frame, in the game's units for its frame lights.</summary>
        public float Intensity;
    }

    private readonly WindowSpot[] _windows = new WindowSpot[MaxWindowLights];
    private readonly WindowSpot[] _windowsShown = new WindowSpot[MaxWindowLights];
    private int _windowsShownCount;

    /// <summary>The windows lit in the last frame that lit any, nearest the camera first.</summary>
    internal ReadOnlySpan<WindowSpot> WindowsShown => _windowsShown.AsSpan(0, _windowsShownCount);

    /// <summary>The windows of each glass mesh seen from inside so far (<see cref="WindowShapes"/>), worked out once
    /// per mesh, the first time its vehicle glows around the camera.</summary>
    private readonly Dictionary<MeshReference, WindowShape[]> _windowShapes = new(ReferenceEqualityComparer.Instance);

    private readonly record struct PassKey(VkSampleCountFlags Samples, VkFormat Color, VkFormat Depth);

    /// <summary>The four pipelines of one pass key; they share the layout, blend, depth and raster state.</summary>
    private readonly record struct PipelineSet(VkPipeline Sheath, VkPipeline Wake, VkPipeline Sparks, VkPipeline Streamers);

    /// <summary>Pipelines per pass key.</summary>
    private const int PipelinesPerSet = 4;

    /// <summary>Which of the four draws a pipeline is for.</summary>
    private enum DrawKind
    {
        /// <summary>Hull mesh, vertex-rate binding, shared fragment stage.</summary>
        Sheath,

        /// <summary>Generated lattice, no vertex input, shared fragment stage.</summary>
        Wake,

        /// <summary>Generated streak quads, emitter vertices bound at instance rate, own fragment stage.</summary>
        Sparks,

        /// <summary>Generated ribbons, root vertices bound at instance rate, own fragment stage.</summary>
        Streamers,
    }

    private readonly List<PlasmaDrawItem> _items = new(16);
    private readonly Dictionary<PassKey, PipelineSet> _pipelines = new();
    private readonly HashSet<PlasmaGpuMesh> _meshes = new();

    /// <summary>The index buffer of the wake lattice (<see cref="PlasmaPushBuilder.WakeLatticeIndices"/>), shared by
    /// every wake draw; null until made and after a failure, and then no wake is drawn.</summary>
    private PlasmaGpuMesh? _lattice;
    private bool _latticeFailed;
    private ShaderReference? _sheathVertexAsset;
    private ShaderReference? _wakeVertexAsset;
    private ShaderReference? _fragmentAsset;
    private ShaderReference? _sparkVertexAsset;
    private ShaderReference? _sparkFragmentAsset;
    private ShaderReference? _streamerVertexAsset;
    private ShaderReference? _streamerFragmentAsset;
    private VkShaderModule _sheathVertex;
    private VkShaderModule _wakeVertex;
    private VkShaderModule _fragment;
    private VkShaderModule _sparkVertex;
    private VkShaderModule _sparkFragment;
    private VkShaderModule _streamerVertex;
    private VkShaderModule _streamerFragment;
    private bool _hasShaders;
    private VkPipelineLayout _layout;
    private bool _hasLayout;
    private bool _failed;

    /// <summary>The latched failure came from building pipelines, so new shader modules are worth one more try.</summary>
    private bool _failedInPipelines;

    /// <summary>The most frames in a row that go without the check of the pipelines while nothing can be drawn
    /// (<see cref="BeginFrame"/>): what the game changes under them, a recompiled shader or a view's target of
    /// another format, is then taken up that many frames later at most, and before anything is drawn in any case.</summary>
    private const int IdleCheckInterval = 8;

    /// <summary>True once this frame's check of the pipelines was made.</summary>
    private bool _pipelinesChecked;

    private int _framesSinceCheck;
    private bool _lightsFailed;
    private bool _disposed;
    private int _drawsThisFrame;
    private int _drawsBeforeGlassThisFrame;
    private int _windowLightsThisFrame;
    private bool _windowLightsRayTraced;

    /// <summary>Latched after the first GPU-path failure; every method is then a no-op.</summary>
    public bool Failed => _failed;

    /// <summary>The most recent error message (also printed to the console once).</summary>
    public string? LastError { get; private set; }

    /// <summary>Draw calls recorded during the previous frame, all views.</summary>
    public int DrawsLastFrame { get; private set; }

    /// <summary>Of <see cref="DrawsLastFrame"/>, those of the main view from inside a vehicle, recorded before the window
    /// glass (<see cref="DrawBeforeGlass"/>); the rest were recorded after the translucency pass.</summary>
    public int DrawsBeforeGlassLastFrame { get; private set; }

    /// <summary>Lights placed at the windows of a cabin seen from its seat in the previous frame
    /// (<see cref="AddWindowLights"/>), and whether they went to the game's ray tracer as well.</summary>
    public int WindowLightsLastFrame { get; private set; }

    public bool WindowLightsRayTracedLastFrame { get; private set; }

    /// <summary>Pipelines created so far (four per distinct view target).</summary>
    public int PipelineCount => _pipelines.Count * PipelinesPerSet;

    /// <summary>Times the pipelines were dropped because the game replaced the module of a shader asset.</summary>
    public int ShaderReloads { get; private set; }

    /// <summary>How long the main thread spent starting the last mesh upload and the longest so far, ms: making the
    /// buffers, filling the staging memory and handing the copy to the GPU. The copy itself is not waited for
    /// (<see cref="CreateMesh"/>).</summary>
    public double LastUploadMilliseconds { get; private set; }

    public double LongestUploadMilliseconds { get; private set; }

    /// <summary>
    /// Main thread, outside command recording, once per frame before any <see cref="Submit"/>. Clears the draw list
    /// and makes sure the layout and the sheath, wake and spark pipelines exist for every visible plasma view's target.
    /// </summary>
    /// <param name="mayDraw">False when nothing was submitted in the last frame, so nothing is expected to be in
    /// this one. The check of the shader modules and of the views' targets reads some thirty objects the game has
    /// long pushed out of the processor's caches, which is most of what a frame with nothing glowing costs; such a
    /// frame makes it one time in <see cref="IdleCheckInterval"/> once the pipelines exist. A frame that does
    /// submit something has always made it first (<see cref="Submit"/> makes it when this did not), so no draw is
    /// ever recorded with pipelines that were not checked in the same frame.</param>
    public void BeginFrame(bool mayDraw = true)
    {
        if (_disposed)
        {
            return;
        }

        DrawsLastFrame = _drawsThisFrame;
        DrawsBeforeGlassLastFrame = _drawsBeforeGlassThisFrame;
        WindowLightsLastFrame = _windowLightsThisFrame;
        WindowLightsRayTracedLastFrame = _windowLightsRayTraced;
        _windowLightsThisFrame = 0;
        _windowLightsRayTraced = false;
        _drawsThisFrame = 0;
        _drawsBeforeGlassThisFrame = 0;
        _items.Clear();
        _viewDraws.Clear();
        _pipelinesChecked = false;
        if (_failed && !(_failedInPipelines && ShaderAssetsChanged()))
        {
            return;
        }

        if (!mayDraw && !_failed && _pipelines.Count > 0 && ++_framesSinceCheck < IdleCheckInterval)
        {
            return;
        }

        CheckPipelines();
    }

    /// <summary>This frame's check of the pipelines: either nothing has failed, or pipeline creation failed and the
    /// game has since recompiled a shader.</summary>
    private void CheckPipelines()
    {
        _pipelinesChecked = true;
        _framesSinceCheck = 0;
        _failed = false;
        _failedInPipelines = false;
        try
        {
            EnsurePipelines();
        }
        catch (Exception ex)
        {
            Fail("pipeline creation", ex);
            _failedInPipelines = true;
        }
    }

    /// <summary>Queues one vehicle for this frame's lights and draws. Cheap; no allocation once the list has grown.</summary>
    public void Submit(in PlasmaDrawItem item)
    {
        if (_disposed || _failed || item.Vehicle is null)
        {
            return;
        }

        if (!_pipelinesChecked)
        {
            // BeginFrame expected nothing to be drawn in this frame and left the check out.
            CheckPipelines();
            if (_failed)
            {
                return;
            }
        }

        try
        {
            _items.Add(item);
        }
        catch (Exception ex)
        {
            Report("draw submission", ex);
        }
    }

    /// <summary>
    /// Starts the upload of a sheath mesh into device-local memory (main thread, outside command recording) and does
    /// not wait for it: the copy is handed to the GPU, which gets to it after what it already has to do, and the mesh
    /// is drawable from when <see cref="PlasmaGpuMesh.PollUpload"/> says the copy is done. Waiting here held the
    /// game's main thread for as long as the GPU was busy: 0.2 to 0.6 ms as a rule and 10 to 17 ms now and then
    /// (DESIGN 9.1). After the mesh's own vertices come <paramref name="emitterCount"/> spark emitters from
    /// <paramref name="emitterStart"/> on (<c>SparkEmitters.Append</c>), then <paramref name="streamerCount"/> streamer
    /// roots (<c>StreamerRoots.Append</c>) <paramref name="streamerSpacing"/> metres apart; no index may refer to
    /// either. Returns null on empty or invalid input or on failure, with <see cref="LastError"/> set.
    /// </summary>
    public PlasmaGpuMesh? CreateMesh(ReadOnlySpan<PlasmaVertex> vertices, ReadOnlySpan<int> indices, int emitterStart, int emitterCount,
        int streamerCount, float streamerSpacing)
    {
        if (_disposed || _failed)
        {
            return null;
        }

        if (vertices.IsEmpty || indices.IsEmpty)
        {
            Report("mesh upload", "empty mesh");
            return null;
        }

        if (indices.Length % 3 != 0)
        {
            Report("mesh upload", $"index count {indices.Length} is not a multiple of 3");
            return null;
        }

        if (emitterStart <= 0 || emitterCount < 0 || streamerCount < 0 || emitterStart > vertices.Length
            || (long)emitterCount + streamerCount != vertices.Length - emitterStart)
        {
            Report("mesh upload",
                $"spark emitters {emitterStart} + {emitterCount} and {streamerCount} streamer roots do not end the {vertices.Length} vertices");
            return null;
        }

        if (!(streamerSpacing >= 0f) || !float.IsFinite(streamerSpacing))
        {
            streamerCount = 0;
            streamerSpacing = 0f;
        }

        // Only the mesh's own vertices are indexed; what follows them belongs to the spark and streamer draws.
        int vertexCount = emitterStart;
        foreach (int index in indices)
        {
            if ((uint)index >= (uint)vertexCount)
            {
                Report("mesh upload", $"index {index} out of range for {vertexCount} vertices");
                return null;
            }
        }

        try
        {
            return Upload(vertices, indices, emitterStart, emitterCount, streamerCount, streamerSpacing, wait: false);
        }
        catch (Exception ex)
        {
            Report("mesh upload", ex);
            return null;
        }
    }

    /// <summary>
    /// Deferred destruction: the mesh is never drawn again and is freed by the game's <c>RetiredResourceQueue</c> once
    /// no frame in flight can use it. Null, already retired or already released meshes are ignored. Works after a
    /// failure too, so memory is still reclaimed.
    /// </summary>
    public void RetireMesh(PlasmaGpuMesh? mesh)
    {
        if (mesh is null || mesh.IsRetired || _disposed)
        {
            return;
        }

        mesh.MarkRetired();
        try
        {
            RetiredResourceQueue.Retire(mesh);
        }
        catch (Exception ex)
        {
            // Not queued: it stays tracked and is released by Dispose after the device has idled.
            Report("mesh retirement", ex);
        }
    }

    /// <summary>
    /// Called from a prefix on <c>Program.UpdateRenderingResources(int)</c> (after the game clears its lights and
    /// before it writes them). Adds one point light per queued item with a positive intensity to every plasma view.
    /// A failure disables lights only.
    /// </summary>
    public void SubmitLights()
    {
        if (_disposed || _failed || _lightsFailed || _items.Count == 0)
        {
            return;
        }

        try
        {
            SubmitLightsCore();
        }
        catch (Exception ex)
        {
            _lightsFailed = true;
            Report("light submission", ex);
        }
    }

    /// <summary>
    /// Called from a prefix on <c>Program.Dispose()</c>, before the game destroys the device: waits for the device
    /// to idle and destroys pipelines, the layout and every mesh still alive. Idempotent.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _items.Clear();
        _viewDraws.Clear();
        try
        {
            ReleaseGpuObjects();
        }
        catch (Exception ex)
        {
            Fail("disposal", ex);
        }
    }

    /// <summary>Called by <see cref="PlasmaGpuMesh.Release"/>.</summary>
    internal void Forget(PlasmaGpuMesh mesh) => _meshes.Remove(mesh);

    private static bool IsPlasmaView(IViewport viewport) =>
        viewport.Visible
        && !Program.EditorFlag
        && viewport.Type is ViewportType.Main or ViewportType.Secondary
        && viewport.HasAny(ViewportOptionFlags.RenderVehicles);

    private static PassKey Key(RenderTarget target) => new(
        target.Samples,
        target.ColorImage?.Format ?? VkFormat.Undefined,
        target.DepthImage?.Format ?? VkFormat.Undefined);

    private void EnsurePipelines()
    {
        if (Program.GetRenderer() is not { } renderer)
        {
            return;
        }

        VkShaderModule sheathVertex = ResolveShader(ref _sheathVertexAsset, SheathVertexShaderId);
        VkShaderModule wakeVertex = ResolveShader(ref _wakeVertexAsset, WakeVertexShaderId);
        VkShaderModule fragment = ResolveShader(ref _fragmentAsset, FragmentShaderId);
        VkShaderModule sparkVertex = ResolveShader(ref _sparkVertexAsset, SparkVertexShaderId);
        VkShaderModule sparkFragment = ResolveShader(ref _sparkFragmentAsset, SparkFragmentShaderId);
        VkShaderModule streamerVertex = ResolveShader(ref _streamerVertexAsset, StreamerVertexShaderId);
        VkShaderModule streamerFragment = ResolveShader(ref _streamerFragmentAsset, StreamerFragmentShaderId);
        if (_hasShaders
            && (sheathVertex.VkHandle != _sheathVertex.VkHandle
                || wakeVertex.VkHandle != _wakeVertex.VkHandle
                || fragment.VkHandle != _fragment.VkHandle
                || sparkVertex.VkHandle != _sparkVertex.VkHandle
                || sparkFragment.VkHandle != _sparkFragment.VkHandle
                || streamerVertex.VkHandle != _streamerVertex.VkHandle
                || streamerFragment.VkHandle != _streamerFragment.VkHandle))
        {
            // Pipelines built from the old modules still draw, but the old code; they are rebuilt below.
            RetirePipelines();
            ShaderReloads++;
        }

        _sheathVertex = sheathVertex;
        _wakeVertex = wakeVertex;
        _fragment = fragment;
        _sparkVertex = sparkVertex;
        _sparkFragment = sparkFragment;
        _streamerVertex = streamerVertex;
        _streamerFragment = streamerFragment;
        _hasShaders = true;

        if (!_hasLayout)
        {
            var range = new VkPushConstantRange
            {
                StageFlags = PushStages,
                Offset = ByteSize.Zero,
                Size = ByteSize.Of<PlasmaPush>(),
            };
            _layout = renderer.Device.CreatePipelineLayout(
                default(ReadOnlySpan<VkDescriptorSetLayout>), new ReadOnlySpan<VkPushConstantRange>(ref range), null);
            _hasLayout = true;
        }

        if (_lattice is null && !_latticeFailed)
        {
            // SimpleVkMesh holds vertices too; the wake pipeline has no vertex input, so the one here is never read.
            Span<PlasmaVertex> unread = stackalloc PlasmaVertex[1];
            unread.Clear();
            _lattice = Upload(unread, PlasmaPushBuilder.WakeLatticeIndices(), 1, 0, 0, 0f, wait: true);
            _latticeFailed = _lattice is null;
        }

        foreach (IViewport viewport in ViewportRegistry.Views)
        {
            if (!IsPlasmaView(viewport) || viewport.OffscreenTarget is not { } target)
            {
                continue;
            }

            PassKey key = Key(target);
            if (_pipelines.ContainsKey(key))
            {
                continue;
            }

            VkPipeline sheath = BuildPipeline(renderer, target, DrawKind.Sheath);
            VkPipeline wake = default;
            VkPipeline sparks = default;
            int built = 1;
            try
            {
                wake = BuildPipeline(renderer, target, DrawKind.Wake);
                built = 2;
                sparks = BuildPipeline(renderer, target, DrawKind.Sparks);
                built = 3;
                VkPipeline streamers = BuildPipeline(renderer, target, DrawKind.Streamers);
                _pipelines.Add(key, new PipelineSet(sheath, wake, sparks, streamers));
            }
            catch
            {
                renderer.Device.DestroyPipeline(sheath, null);
                if (built >= 2) renderer.Device.DestroyPipeline(wake, null);
                if (built >= 3) renderer.Device.DestroyPipeline(sparks, null);
                throw;
            }
        }
    }

    /// <summary>The asset's current module. The asset is looked up once; its module is read on every call.</summary>
    private static VkShaderModule ResolveShader(ref ShaderReference? asset, string id)
    {
        if (asset is null && (!ModLibrary.TryGet(id, out asset) || asset is null))
        {
            throw new InvalidOperationException(
                $"shader asset '{id}' is not registered (check Assets/sky-fawkes.xml and mod.toml assets)");
        }

        if (asset.Shader is not { } module)
        {
            throw new InvalidOperationException(
                $"shader asset '{id}' did not compile (see the game's content errors)");
        }

        return module;
    }

    /// <summary>
    /// True when a shader asset now holds a different module from the one last used here. Never throws: an asset
    /// that is missing or has no module counts as unchanged.
    /// </summary>
    private bool ShaderAssetsChanged() =>
        ModuleChanged(ref _sheathVertexAsset, SheathVertexShaderId, _sheathVertex)
        || ModuleChanged(ref _wakeVertexAsset, WakeVertexShaderId, _wakeVertex)
        || ModuleChanged(ref _fragmentAsset, FragmentShaderId, _fragment)
        || ModuleChanged(ref _sparkVertexAsset, SparkVertexShaderId, _sparkVertex)
        || ModuleChanged(ref _sparkFragmentAsset, SparkFragmentShaderId, _sparkFragment)
        || ModuleChanged(ref _streamerVertexAsset, StreamerVertexShaderId, _streamerVertex)
        || ModuleChanged(ref _streamerFragmentAsset, StreamerFragmentShaderId, _streamerFragment);

    private static bool ModuleChanged(ref ShaderReference? asset, string id, VkShaderModule used)
    {
        try
        {
            if (asset is null && !ModLibrary.TryGet(id, out asset))
            {
                return false;
            }

            return asset?.Shader is { } module && module.VkHandle != used.VkHandle;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Hands every pipeline to the game's deferred destruction, so a frame still in flight can finish with them,
    /// and forgets them; <see cref="EnsurePipelines"/> then builds new ones.
    /// </summary>
    private void RetirePipelines()
    {
        if (_pipelines.Count == 0)
        {
            return;
        }

        var retired = new RetiredPipelines([.. _pipelines.Values]);
        _pipelines.Clear();
        RetiredResourceQueue.Retire(retired);
    }

    private sealed class RetiredPipelines(PipelineSet[] sets) : IDisposable
    {
        private PipelineSet[]? _sets = sets;

        /// <summary>Called by the game's <c>RetiredResourceQueue</c> once no frame in flight can use the pipelines.</summary>
        public void Dispose()
        {
            PipelineSet[]? sets = _sets;
            _sets = null;
            if (sets is null || Program.GetRenderer() is not { } renderer)
            {
                return;
            }

            foreach (PipelineSet set in sets)
            {
                renderer.Device.DestroyPipeline(set.Sheath, null);
                renderer.Device.DestroyPipeline(set.Wake, null);
                renderer.Device.DestroyPipeline(set.Sparks, null);
                renderer.Device.DestroyPipeline(set.Streamers, null);
            }
        }
    }

    private VkPipeline BuildPipeline(Renderer renderer, RenderTarget target, DrawKind kind)
    {
        VkPipelineColorBlendAttachmentState blendAttachment = PlasmaBlendState.CreateAttachment();
        var blendState = new VkPipelineColorBlendStateCreateInfo
        {
            AttachmentCount = 1,
            Attachments = &blendAttachment,
        };

        Span<VkPipelineShaderStageCreateInfo> stages = stackalloc VkPipelineShaderStageCreateInfo[2];
        stages[0] = new VkPipelineShaderStageCreateInfo
        {
            Name = Presets.Entrypoint.Main,
            Stage = VkShaderStageFlags.VertexBit,
            Module = kind switch
            {
                DrawKind.Sheath => _sheathVertex,
                DrawKind.Wake => _wakeVertex,
                DrawKind.Streamers => _streamerVertex,
                _ => _sparkVertex,
            },
        };
        stages[1] = new VkPipelineShaderStageCreateInfo
        {
            Name = Presets.Entrypoint.Main,
            Stage = VkShaderStageFlags.FragmentBit,
            Module = kind switch
            {
                DrawKind.Sparks => _sparkFragment,
                DrawKind.Streamers => _streamerFragment,
                _ => _fragment,
            },
        };

        // Stack-local vertex input (as purr2d2 does): one 32-byte interleaved binding for the sheath, the same binding
        // at instance rate for the sparks and the streamers (one emitter or root vertex per instance; the quads come
        // from gl_VertexIndex), none for the wake, whose lattice is generated from gl_VertexIndex.
        var binding = new VkVertexInputBindingDescription
        {
            Binding = 0,
            Stride = (ByteSize32)PlasmaVertex.SizeInBytes,
            InputRate = kind is DrawKind.Sparks or DrawKind.Streamers ? VkVertexInputRate.Instance : VkVertexInputRate.Vertex,
        };
        VkVertexInputAttributeDescription* attributes = stackalloc VkVertexInputAttributeDescription[4];
        attributes[0] = Attribute(0, VkFormat.R32G32B32SFloat, PlasmaVertex.PositionOffset);
        attributes[1] = Attribute(1, VkFormat.R32G32B32SFloat, PlasmaVertex.NormalOffset);
        attributes[2] = Attribute(2, VkFormat.R8G8B8A8UNorm, PlasmaVertex.ExposurePositiveOffset);
        attributes[3] = Attribute(3, VkFormat.R8G8B8A8UNorm, PlasmaVertex.ExposureNegativeOffset);
        var vertexInput = kind != DrawKind.Wake
            ? new VkPipelineVertexInputStateCreateInfo
            {
                VertexBindingDescriptionCount = 1,
                VertexBindingDescriptions = &binding,
                VertexAttributeDescriptionCount = 4,
                VertexAttributeDescriptions = attributes,
            }
            : new VkPipelineVertexInputStateCreateInfo();

        fixed (VkPipelineShaderStageCreateInfo* stagePointer = stages)
        {
            var info = new VkGraphicsPipelineCreateInfo
            {
                Layout = _layout,
                StageCount = 2,
                Stages = stagePointer,
                DynamicState = renderer.DynamicStateInfo,
                ViewportState = renderer.ViewportState,
                VertexInputState = &vertexInput,
                InputAssemblyState = Presets.InputAssembly.TriangleList,
                RasterizationState = Presets.Rasterization.Fill.CullNone,
                DepthStencilState = RenderingPresets.ReverseZDepthStencil.DepthTestNoWrite,
                ColorBlendState = &blendState,
            };

            // Formats and sample count of this view's target; pipelines are cached per key, never per extent.
            target.SetupGraphicsPipeline(ref info);
            return renderer.Device.CreateGraphicsPipeline(PipelineCaches.Shared, info, null);
        }
    }

    private static VkVertexInputAttributeDescription Attribute(int location, VkFormat format, int offset) => new()
    {
        Location = location,
        Binding = 0,
        Format = format,
        Offset = (ByteSize32)offset,
    };

    /// <param name="wait">True to wait until the copy is done, so the mesh is drawable at once (the wake's lattice,
    /// once, while the game starts); false to leave the copy to the GPU and the staging memory with the mesh until
    /// it is done.</param>
    private PlasmaGpuMesh? Upload(ReadOnlySpan<PlasmaVertex> vertices, ReadOnlySpan<int> indices, int emitterStart, int emitterCount,
        int streamerCount, float streamerSpacing, bool wait)
    {
        if (Program.GetRenderer() is not { } renderer)
        {
            Report("mesh upload", "the game renderer is not available");
            return null;
        }

        // SimpleVkMesh only reads these spans (BuildBuffer -> VkUtils.StageAndUploadToBuffer copies them into staging
        // memory), so dropping readonly here never writes caller memory.
        Span<PlasmaVertex> vertexData = MemoryMarshal.CreateSpan(ref MemoryMarshal.GetReference(vertices), vertices.Length);
        Span<int> indexData = MemoryMarshal.CreateSpan(ref MemoryMarshal.GetReference(indices), indices.Length);

        SimpleVkMesh? native = null;
        StagingPool? pool = null;
        CommandBuffer commands = default;
        bool recording = false;
        long started = Stopwatch.GetTimestamp();
        try
        {
            native = new SimpleVkMesh(renderer, vertices.Length, indices.Length, renderer.Allocator);
            pool = renderer.Allocator.CreateStagingPool(renderer.Graphics, 1);
            commands = pool.NextCommandBuffer();
            commands.Begin(VkCommandBufferUsageFlags.OneTimeSubmitBit);
            recording = true;
            native.SetVertices(pool, MeshAttribute.Interleaved, vertexData, commands);
            native.SetIndices(pool, indexData, commands);

            // Make the copies visible to vertex input of every later submission on this queue (as purr2d2 does).
            var barrier = new VkMemoryBarrier
            {
                SrcAccessMask = VkAccessFlags.TransferWriteBit,
                DstAccessMask = VkAccessFlags.VertexAttributeReadBit | VkAccessFlags.IndexReadBit,
            };
            commands.PipelineBarrier(VkPipelineStageFlags.TransferBit, VkPipelineStageFlags.VertexInputBit,
                VkDependencyFlags.None, new ReadOnlySpan<VkMemoryBarrier>(ref barrier), default, default);
            commands.End();
            recording = false;
        }
        catch (Exception ex)
        {
            // Nothing has been submitted yet.
            AbandonUnsubmittedUpload(native, pool, commands, recording, ex);
            return null;
        }

        try
        {
            // Submits on the graphics queue. The barrier above orders the copy before the vertex input of everything
            // submitted to that queue afterwards.
            if (wait)
            {
                // Waits on this pool's own fence only (no device idle), then frees the staging memory.
                pool.Dispose();
                pool = null;
            }
            else
            {
                pool.Submit();
            }
        }
        catch (Exception ex)
        {
            // Completion is unknown (device lost or wait failed): keep the buffers rather than free in-use memory.
            Fail("mesh upload submission", ex);
            return null;
        }

        LastUploadMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        LongestUploadMilliseconds = Math.Max(LongestUploadMilliseconds, LastUploadMilliseconds);
        var mesh = new PlasmaGpuMesh(this, native, pool, vertices.Length, indices.Length, emitterStart, emitterCount, streamerCount,
            streamerSpacing);
        _meshes.Add(mesh);
        return mesh;
    }

    private void AbandonUnsubmittedUpload(SimpleVkMesh? native, StagingPool? pool, CommandBuffer commands, bool recording, Exception error)
    {
        Report("mesh upload", error);
        if (pool is not null)
        {
            if (recording)
            {
                try
                {
                    commands.End();
                }
                catch (Exception ex)
                {
                    // A command buffer that cannot be ended must never be submitted, which StagingPool.Dispose
                    // would do. Leak the pool and buffers instead.
                    Fail("mesh upload cleanup", ex);
                    return;
                }
            }

            try
            {
                // Submits whatever copies were recorded and waits for them, so the buffers are idle when freed.
                pool.Dispose();
            }
            catch (Exception ex)
            {
                Fail("mesh upload cleanup", ex);
                return;
            }
        }

        try
        {
            native?.Dispose();
        }
        catch (Exception ex)
        {
            Report("mesh upload cleanup", ex);
        }
    }

    private void SubmitLightsCore()
    {
        bool any = false;
        foreach (ref readonly PlasmaDrawItem item in CollectionsMarshal.AsSpan(_items))
        {
            if (item.LightIntensity > 0f)
            {
                any = true;
                break;
            }
        }

        if (!any || Program.LightSystem is not { } lights)
        {
            return;
        }

        Span<PlasmaDrawItem> items = CollectionsMarshal.AsSpan(_items);
        foreach (IViewport viewport in ViewportRegistry.Views)
        {
            if (!IsPlasmaView(viewport) || viewport.LightMode == ViewportLightMode.None)
            {
                continue;
            }

            Camera camera = viewport.GetCamera();
            // From the seat, the vehicle the camera sits in lights its cabin through its windows instead.
            Vehicle? inside = InteriorViews && viewport.IsMain() && viewport.RendersInterior() ? camera.Following as Vehicle : null;
            for (int i = 0; i < items.Length; i++)
            {
                ref readonly PlasmaDrawItem item = ref items[i];
                if (!(item.LightIntensity > 0f) || !float.IsFinite(item.LightIntensity)
                    || item.Vehicle is not { IsDisposed: false } vehicle)
                {
                    continue;
                }

                ref readonly PlasmaFrameParams frame = ref item.Frame;
                float shockPeak = Peak(frame.ShockRadiance);
                if (!(shockPeak > 0f))
                {
                    continue;
                }

                Vector3 flow = FlowOrDefault(frame.FlowDirection);
                double4x4 asmb2Ego = vehicle.GetMatrixAsmb2Ego(camera);
                float reference = MathF.Max(MinLightRadius, NonNegative(frame.ReferenceRadius));
                float major = MathF.Max(MinLightRadius, NonNegative(frame.WakeMajor));
                float wakeColorPeak = Peak(frame.WakeRadiance);
                float wakePeak = wakeColorPeak * PlasmaPushBuilder.TrailBrightness(in frame);

                if (ReferenceEquals(vehicle, inside))
                {
                    // The windows show the edge of the shock layer and the wake beside it: half of each colour.
                    Vector3 windowColor = wakeColorPeak > 0f ? item.LightColor + frame.WakeRadiance / wakeColorPeak : item.LightColor;
                    AddWindowLights(lights, viewport, vehicle, in item, in asmb2Ego, windowColor / MathF.Max(Peak(windowColor), 1e-6f),
                        item.LightIntensity * (wakePeak / shockPeak));
                    continue;
                }

                // Shock layer: ahead of the nose, in the shock colour.
                float lead = NonNegative(frame.FrontExtent) + MathF.Max(PlasmaPushBuilder.DrawnStandoff(in frame), ShockLightLeadRadii * reference);
                AddLight(lights, viewport, in asmb2Ego, item.MeshCenterAsmb - flow * lead, LightRangeRadii * reference,
                    item.LightColor, item.LightIntensity * item.ShockLightFactor * LightAreaGain * reference * reference);

                // Wake: behind the body at the neck, in the wake colour, scaled by the wake's radiance as drawn.
                if (wakePeak > 0f && frame.WakeLength > 0f)
                {
                    float trail = frame.WakeStation + MathF.Min(WakeLightTrailRadii * major, NonNegative(frame.WakeLength));
                    AddLight(lights, viewport, in asmb2Ego, item.MeshCenterAsmb + flow * trail, LightRangeRadii * major,
                        frame.WakeRadiance / wakeColorPeak,
                        item.LightIntensity * (wakePeak / shockPeak) * item.WakeLightFactor * LightAreaGain * major * major);
                }
            }
        }
    }

    /// <summary>
    /// The cabin lights of the vehicle the camera sits in, seen from its seat: one just outside each of the nearest
    /// windows (the windows of the vehicle's window glass, <c>PartModelGlassModule</c>, <see cref="WindowShapes"/>),
    /// in the colour the windows show, each flickering on its own. With the game's ray tracing of the cabin on, the
    /// cabin's surfaces take their direct light only from the ray tracer's own list
    /// (<c>LightModule.PointLightsRayTrace</c>, as the cabin's lamps do), so the lights go there as well; that list has
    /// no fall-off with distance and no 1/pi, so its intensity is the window's irradiance at the seat over pi. Neither
    /// kind casts shadows (a shadowed light in the ray tracer costs too much, below): standing outside the glass, a
    /// light still lights only what faces the window, and the walls around it, which face the other way, stay dark.
    /// </summary>
    /// <param name="windowColor">The colour the windows show, max-normalised.</param>
    /// <param name="radianceLevel">The light level of the gas the windows show (the wake's, as drawn).</param>
    private void AddWindowLights(ILightSystem lights, IViewport viewport, Vehicle vehicle, in PlasmaDrawItem item, in double4x4 asmb2Ego,
        Vector3 windowColor, float radianceLevel)
    {
        if (!(radianceLevel > 0f) || !float.IsFinite(radianceLevel))
        {
            return;
        }

        int count = GatherWindows(vehicle, in asmb2Ego);
        bool rayTraced = Program.Instance is { IsRaytracingActive: true } && GameSettings.Current.Graphics.IVARayTracing
            && viewport.HasAll(ViewportOptionFlags.UseRaytracing);
        uint seed = unchecked((uint)item.Frame.Seed);
        var color = new float3(NonNegative(windowColor.X), NonNegative(windowColor.Y), NonNegative(windowColor.Z));
        float depth = item.LightFlickerDepth * WindowFlickerScale;
        for (int k = 0; k < count; k++)
        {
            ref readonly WindowSpot window = ref _windows[k];
            double radius = Math.Sqrt(window.RadiusSquared);
            double3 position = window.Ego + window.Out * Math.Max(radius, WindowLightLeastOut);
            float factor = Physics.LightFlicker.Factor(item.Frame.Phase, seed, Physics.LightFlicker.WakeLight + 1 + window.Index, depth,
                WindowSurgeShare);
            float intensity = radianceLevel * factor * WindowLightGain * window.RadiusSquared;
            float range = MathF.Max(WindowLightMinRange, WindowLightRangeScale * (float)(window.Distance + radius));
            _windowsShown[k] = window with { Intensity = intensity };
            if (!IsFinite(position) || !float.IsFinite(intensity) || !(intensity > 0f))
            {
                continue;
            }

            lights.CreateLightInstance(Light.CreatePointLight(position, range, color, intensity), viewport);
            if (rayTraced)
            {
                // The ray tracer's light does not fall off: give it the window's irradiance at the seat, a disc's
                // (pi L r^2 / (r^2 + d^2)), over pi as its shading has no 1/pi. No shadows: each shadowed light cost
                // 7 ms a frame at 5120 x 2104 (two: 38.0 to 52.6 ms), against 0.3 ms for both without.
                double seat = window.RadiusSquared + window.Distance * window.Distance;
                LightModule.PointLightsRayTrace.Add(Light.CreatePointLight(position, WindowLightRayTracedRange, color,
                    (float)(WindowLightRayTracedGain * intensity / (Math.PI * seat))));
            }
        }

        _windowsShownCount = count;
        _windowLightsThisFrame += count;
        _windowLightsRayTraced |= rayTraced && count > 0;
    }

    /// <summary>Fills <see cref="_windows"/> with the vehicle's windows nearest the camera (at the origin of the ego
    /// frame), nearest first; returns how many.</summary>
    private int GatherWindows(Vehicle vehicle, in double4x4 asmb2Ego)
    {
        Span<PartModelGlassModule> glass = vehicle.Parts.Modules.Get<PartModelGlassModule>();
        int count = 0, index = 0;
        for (int i = 0; i < glass.Length; i++)
        {
            PartModelGlassModule module = glass[i];
            if (module?.Parent is not { } part || module.PartModelGlass?.Template?.Mesh?.Value is not { } mesh)
            {
                continue;
            }

            WindowShape[] shapes = WindowShapesOf(mesh);
            for (int w = 0; w < shapes.Length; w++, index++)
            {
                ref readonly WindowShape shape = ref shapes[w];
                Vector3 c = shape.Center, n = shape.Normal;
                double3 ego = TransformPoint(part.PositionVehicleAsmbOffset(new double3(c.X, c.Y, c.Z)), in asmb2Ego);
                double3 tip = TransformPoint(part.PositionVehicleAsmbOffset(new double3(c.X + n.X, c.Y + n.Y, c.Z + n.Z)), in asmb2Ego);
                double3 normal = tip - ego;
                double distance = ego.Length(), normalLength = normal.Length();
                if (!IsFinite(ego) || !IsFinite(normal) || !(distance > 1e-3) || !(distance < WindowReachMetres))
                {
                    continue;
                }

                // A window of unknown normal faces the camera. Out of the cabin is away from the camera, which sits in it.
                normal = normalLength > 1e-9 ? normal / normalLength : ego / distance;
                if (double3.Dot(normal, ego) < 0.0)
                {
                    normal = -normal;
                }

                // Insert by distance, keeping the nearest MaxWindowLights.
                int at = count;
                while (at > 0 && _windows[at - 1].Distance > distance)
                {
                    at--;
                }

                if (at >= MaxWindowLights)
                {
                    continue;
                }

                for (int k = Math.Min(count, MaxWindowLights - 1); k > at; k--)
                {
                    _windows[k] = _windows[k - 1];
                }

                _windows[at] = new WindowSpot { Ego = ego, Out = normal, Distance = distance, RadiusSquared = shape.RadiusSquared, Index = index };
                count = Math.Min(count + 1, MaxWindowLights);
            }
        }

        return count;
    }

    /// <summary>The windows of a glass mesh, from its triangles as the game keeps them on the CPU
    /// (<c>MeshReference.PositionsCompare</c>, three positions per triangle). Without them, the mesh's bounds stand in:
    /// one window there, facing the camera, of half the bound's square radius.</summary>
    private WindowShape[] WindowShapesOf(MeshReference mesh)
    {
        if (_windowShapes.TryGetValue(mesh, out WindowShape[]? known))
        {
            return known;
        }

        var triangles = new List<Vector3>();
        if (mesh.PositionsCompare is { } primitives)
        {
            foreach (double3[]? primitive in primitives)
            {
                if (primitive is null)
                {
                    continue;
                }

                foreach (double3 p in primitive)
                {
                    triangles.Add(new Vector3((float)p.X, (float)p.Y, (float)p.Z));
                }

                // A primitive's leftover corners would join its triangles to the next primitive's.
                triangles.RemoveRange(triangles.Count - primitive.Length % 3, primitive.Length % 3);
            }
        }

        WindowShape[] shapes = WindowShapes.Find(CollectionsMarshal.AsSpan(triangles));
        if (shapes.Length == 0 && double.IsFinite(mesh.BoundsRadius) && mesh.BoundsRadius > 0.0)
        {
            var c = new Vector3((float)mesh.BoundsCenter.X, (float)mesh.BoundsCenter.Y, (float)mesh.BoundsCenter.Z);
            // No normal is known: the light then stands on the line from the camera through the middle (the zero
            // normal is replaced below), which is where the seat sees the glass.
            shapes = [new WindowShape(c, Vector3.Zero, 0.5f * (float)(mesh.BoundsRadius * mesh.BoundsRadius), 0f)];
        }

        _windowShapes[mesh] = shapes;
        return shapes;
    }

    private static void AddLight(ILightSystem lights, IViewport viewport, in double4x4 asmb2Ego, Vector3 positionAsmb, float range,
        Vector3 color, float intensity)
    {
        double3 positionEgo = TransformPoint(positionAsmb, in asmb2Ego);
        if (!IsFinite(positionEgo) || !float.IsFinite(range) || !(range > 0f) || !float.IsFinite(intensity) || !(intensity > 0f))
        {
            return;
        }

        var lightColor = new float3(NonNegative(color.X), NonNegative(color.Y), NonNegative(color.Z));
        lights.CreateLightInstance(Light.CreatePointLight(positionEgo, range, lightColor, intensity), viewport);
    }

    private static float Peak(Vector3 value) => NonNegative(MathF.Max(value.X, MathF.Max(value.Y, value.Z)));

    private void ReleaseGpuObjects()
    {
        if (!_hasLayout && _pipelines.Count == 0 && _meshes.Count == 0)
        {
            return;
        }

        if (Program.GetRenderer() is not { } renderer)
        {
            // No renderer means no device: nothing can be freed safely.
            _pipelines.Clear();
            _meshes.Clear();
            _hasLayout = false;
            return;
        }

        DeviceEx device = renderer.Device;
        device.WaitIdle();

        Exception? first = null;
        var meshes = new PlasmaGpuMesh[_meshes.Count];
        _meshes.CopyTo(meshes);
        _meshes.Clear();
        foreach (PlasmaGpuMesh mesh in meshes)
        {
            try
            {
                mesh.Release();
            }
            catch (Exception ex)
            {
                first ??= ex;
            }
        }

        foreach (PipelineSet set in _pipelines.Values)
        {
            try
            {
                device.DestroyPipeline(set.Sheath, null);
                device.DestroyPipeline(set.Wake, null);
                device.DestroyPipeline(set.Sparks, null);
                device.DestroyPipeline(set.Streamers, null);
            }
            catch (Exception ex)
            {
                first ??= ex;
            }
        }

        _pipelines.Clear();
        if (_hasLayout)
        {
            _hasLayout = false;
            device.DestroyPipelineLayout(_layout, null);
        }

        if (first is not null)
        {
            throw first;
        }
    }

    private void Fail(string operation, Exception error)
    {
        _failed = true;
        _items.Clear();
        _viewDraws.Clear();
        Report(operation, error);
    }

    private void Report(string operation, Exception error) => Report(operation, $"{error.GetType().Name}: {error.Message}");

    private void Report(string operation, string detail)
    {
        string message = $"{operation} failed: {detail}";
        if (message != LastError)
        {
            Console.WriteLine($"[sky-fawkes] {message}");
        }

        LastError = message;
    }

    private static Vector3 FlowOrDefault(Vector3 flow)
    {
        float length = flow.Length();
        return length > 1e-6f && float.IsFinite(length) ? flow / length : Vector3.UnitZ;
    }

    /// <summary>Row-vector point transform, <c>(p, 1) * m</c>, in double.</summary>
    private static double3 TransformPoint(double3 p, in double4x4 m) =>
        m.X.XYZ * p.X + m.Y.XYZ * p.Y + m.Z.XYZ * p.Z + m.Translation;

    private static double3 TransformPoint(Vector3 p, in double4x4 m) =>
        m.X.XYZ * p.X + m.Y.XYZ * p.Y + m.Z.XYZ * p.Z + m.Translation;

    private static float NonNegative(float value) => float.IsFinite(value) ? MathF.Max(value, 0f) : 0f;

    private static bool IsFinite(double3 value) =>
        double.IsFinite(value.X) && double.IsFinite(value.Y) && double.IsFinite(value.Z);
}
