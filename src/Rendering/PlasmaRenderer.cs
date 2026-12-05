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

    /// <summary>Latched after the first GPU-path failure; every method is then a no-op.</summary>
    public bool Failed => _failed;

    /// <summary>The most recent error message (also printed to the console once).</summary>
    public string? LastError { get; private set; }

    /// <summary>Draw calls recorded during the previous frame, all views.</summary>
    public int DrawsLastFrame { get; private set; }

    /// <summary>Of <see cref="DrawsLastFrame"/>, those of the main view from inside a vehicle, recorded before the window
    /// glass (<see cref="DrawBeforeGlass"/>); the rest were recorded after the translucency pass.</summary>
    public int DrawsBeforeGlassLastFrame { get; private set; }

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

                // Shock layer: ahead of the nose, in the shock colour.
                float lead = NonNegative(frame.FrontExtent) + MathF.Max(PlasmaPushBuilder.DrawnStandoff(in frame), ShockLightLeadRadii * reference);
                AddLight(lights, viewport, in asmb2Ego, item.MeshCenterAsmb - flow * lead, LightRangeRadii * reference,
                    item.LightColor, item.LightIntensity * LightAreaGain * reference * reference);

                // Wake: behind the body at the neck, in the wake colour, scaled by the wake's radiance as drawn.
                float wakeColorPeak = Peak(frame.WakeRadiance);
                float wakePeak = wakeColorPeak * PlasmaPushBuilder.TrailBrightness(in frame);
                if (wakePeak > 0f && frame.WakeLength > 0f)
                {
                    float trail = frame.WakeStation + MathF.Min(WakeLightTrailRadii * major, NonNegative(frame.WakeLength));
                    AddLight(lights, viewport, in asmb2Ego, item.MeshCenterAsmb + flow * trail, LightRangeRadii * major,
                        frame.WakeRadiance / wakeColorPeak, item.LightIntensity * (wakePeak / shockPeak) * LightAreaGain * major * major);
                }
            }
        }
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
    private static double3 TransformPoint(Vector3 p, in double4x4 m) =>
        m.X.XYZ * p.X + m.Y.XYZ * p.Y + m.Z.XYZ * p.Z + m.Translation;

    private static float NonNegative(float value) => float.IsFinite(value) ? MathF.Max(value, 0f) : 0f;

    private static bool IsFinite(double3 value) =>
        double.IsFinite(value.X) && double.IsFinite(value.Y) && double.IsFinite(value.Z);
}
