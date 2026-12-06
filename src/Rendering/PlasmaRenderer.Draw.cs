using System.Numerics;
using System.Runtime.InteropServices;
using Brutal;
using Brutal.Numerics;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using SkyFawkes.Gpu;
using SkyFawkes.Physics;
using KSA;
using KSA.Rendering;
using RenderCore;
using RenderCore.Mesh;

namespace SkyFawkes.Rendering;

internal sealed unsafe partial class PlasmaRenderer
{
    // Level of detail (DESIGN section 6), in pixels of the view's offscreen target.
    private const float SheathMinPixels = 3f;
    private const float PixelsPerSheathLayer = 12f;
    private const int MinSheathLayers = 3;
    private const float WakeMinPixels = 1.5f;
    private const float WakeFullDetailPixels = 40f;
    private const int MinWakeTubes = 2;

    /// <summary>No sparks while the hull spans fewer pixels than this (twice its projected bound radius).</summary>
    private const float SparkMinPixels = 24f;

    /// <summary>No streamers while the hull spans fewer pixels than this, and all of them from
    /// <see cref="StreamerFullPixels"/> on; in between the count follows the size, and the fewer are wider.</summary>
    private const float StreamerMinPixels = 12f;

    private const float StreamerFullPixels = 120f;

    private const int MinStreamers = 24;

    /// <summary>The size of one pixel of the view being prepared at clip w = 1, m: set by <see cref="PrepareView"/>,
    /// read by <see cref="Record"/> for the spark draws of the same view.</summary>
    private float _viewPixelSize;

    /// <summary>Clip-space w below which a point counts as at or behind the camera (full detail).</summary>
    private const float MinClipW = 1e-3f;

    /// <summary>One item that survived culling in the view being recorded.</summary>
    private struct ViewDraw
    {
        public int Item;

        /// <summary>The sheath's mesh; null when the sheath is not drawn in this view.</summary>
        public SimpleVkMesh? Mesh;

        /// <summary>The mesh whose emitters the sparks read; set apart from <see cref="Mesh"/> because a vehicle can
        /// draw sparks in a view where its sheath has no layers.</summary>
        public SimpleVkMesh? SparkMesh;

        public Matrix4x4 MeshToClip;

        /// <summary>The wake's: <see cref="MeshToClip"/>, or for the vehicle the camera sits in that matrix at one depth
        /// beyond the vehicle (<see cref="FlattenDepth"/>).</summary>
        public Matrix4x4 WakeToClip;

        /// <summary>The camera sits inside this vehicle (the view from its cabin): its wake and streamers are drawn
        /// without the rules that dim gas next to the camera (<see cref="PlasmaPushBuilder.TrailLength"/>).</summary>
        public bool FromInside;

        public Vector3 CameraInMesh;
        public int Layers;
        public int Tubes;

        /// <summary>Spark instances, at most the mesh's emitter count times <c>LookTuning.MaxSparkCopies</c>; 0 draws
        /// none. Beyond the emitter count they are further copies of the draw, each with its own seed.</summary>
        public int Sparks;

        /// <summary>The mesh's emitter count: the most instances one copy of the spark draw has.</summary>
        public int Emitters;

        /// <summary>The first emitter vertex: the spark draw's firstInstance.</summary>
        public int FirstEmitter;

        /// <summary>The mesh whose roots the streamers read; null when none are drawn in this view.</summary>
        public SimpleVkMesh? StreamerMesh;

        /// <summary>Streamer instances, at most the mesh's root count; 0 draws none.</summary>
        public int Streamers;

        /// <summary>The first root vertex: the streamer draw's firstInstance.</summary>
        public int FirstRoot;

        /// <summary>Half-width of a streamer where it leaves the hull, m.</summary>
        public float StreamerWidth;
    }

    private readonly List<ViewDraw> _viewDraws = new(16);

    /// <summary>A switch for comparisons in the game, not a setting: false draws views from inside a vehicle as they
    /// were drawn before (<see cref="DrawBeforeGlass"/> and <see cref="FlattenDepth"/> do nothing). Set through the
    /// harness's <c>reflect.set</c>.</summary>
    internal static bool InteriorViews = true;

    /// <summary>How far beyond the vehicle the camera sits in its wake is tested against the scene, in the vehicle's
    /// bound radii and metres (<see cref="FlattenDepth"/>): its cabin lies within its hull, and the visible hull stands
    /// a little off the aero mesh the bound radius is taken from.</summary>
    private const float InteriorReachRadii = 1.25f;

    private const float InteriorReachMetres = 0.5f;

    /// <summary><c>Program.FrameNumber</c> of the last frame whose main view the glass site took.</summary>
    private ulong _mainViewFrame = ulong.MaxValue;

    /// <summary>
    /// Called from the <c>PartModelGlass.Shared.WriteCommandsColor</c> prefix: when the main view is from inside a
    /// vehicle (the game draws its interior: IVA), records its draws as <see cref="Draw"/> does, before the game draws
    /// the window glass, and the translucency postfix then leaves the main view alone for the rest of the frame. The
    /// glass writes depth and blends over what is already in the colour target, so the plasma outside a window shows
    /// through it, dimmed as the stars are; drawn after it, the plasma was rejected by the glass's depth. Every other
    /// main view is drawn after the translucency pass as before: seen from outside, the plasma lies in front of a
    /// vehicle's glass, which drawn after it would cover it.
    /// </summary>
    public void DrawBeforeGlass(IViewport viewport, CommandBuffer commandBuffer)
    {
        if (!DrawsBeforeGlass(viewport))
        {
            return;
        }

        _mainViewFrame = Program.FrameNumber;
        int before = _drawsThisFrame;
        // The game's glass pass opens its own scope on the same attachments, so this one is opened and closed here.
        DrawCore(viewport, commandBuffer, useCustomRenderPass: true);
        _drawsBeforeGlassThisFrame += _drawsThisFrame - before;
    }

    /// <summary>Whether <see cref="DrawBeforeGlass"/> draws <paramref name="viewport"/>: the main view, from inside a
    /// vehicle.</summary>
    public static bool DrawsBeforeGlass(IViewport? viewport) =>
        InteriorViews && viewport is not null && viewport.IsMain() && viewport.RendersInterior();

    /// <summary>
    /// Called from the <c>SuperMeshRenderSystem.RenderTranslucencyPass</c> postfix with its arguments. Culls, picks the
    /// level of detail and records this view's sheath, wake, streamer and spark draws into
    /// <paramref name="commandBuffer"/>; nothing for the main view when <see cref="DrawBeforeGlass"/> has drawn it in
    /// this frame.
    /// </summary>
    public void Draw(IViewport viewport, CommandBuffer commandBuffer, bool useCustomRenderPass)
    {
        if (_mainViewFrame == Program.FrameNumber && viewport is not null && viewport.IsMain())
        {
            return;
        }

        DrawCore(viewport, commandBuffer, useCustomRenderPass);
    }

    private void DrawCore(IViewport? viewport, CommandBuffer commandBuffer, bool useCustomRenderPass)
    {
        if (_disposed || _failed || _items.Count == 0 || viewport is null)
        {
            return;
        }

        try
        {
            DrawView(viewport, commandBuffer, useCustomRenderPass);
        }
        catch (Exception ex)
        {
            Fail("drawing", ex);
        }
    }

    private void DrawView(IViewport viewport, CommandBuffer commands, bool useCustomRenderPass)
    {
        if (!IsPlasmaView(viewport) || viewport.OffscreenTarget is not { } target
            || !_pipelines.TryGetValue(Key(target), out PipelineSet pipelines))
        {
            return;
        }

        Camera camera = viewport.GetCamera();
        // From inside a vehicle (the view draws its interior), the vehicle the camera sits in.
        Vehicle? inside = InteriorViews && viewport.RendersInterior() ? camera.Following as Vehicle : null;
        if (!PrepareView(camera, inside, target, out bool anySheath, out bool anyWake, out bool anySparks, out bool anyStreamers))
        {
            return;
        }

        // The plasma's row in the game's GPU profiler, while that records (GameProfiler).
        bool zone = GameProfiler.BeginGpu(commands);
        try
        {
            RecordView(commands, target, pipelines, useCustomRenderPass, anySheath, anyWake, anySparks, anyStreamers);
        }
        finally
        {
            GameProfiler.EndGpu(zone, commands);
        }
    }

    private void RecordView(CommandBuffer commands, RenderTarget target, PipelineSet pipelines, bool useCustomRenderPass,
        bool anySheath, bool anyWake, bool anySparks, bool anyStreamers)
    {
        // Stock callers pass true: KSA has already ended its own scope, so re-open the scene target (MSAA attachments
        // when enabled) with Load/Store and leave the resolve to KSA. With false the caller's scope is still open and
        // only draws may be appended.
        if (!useCustomRenderPass)
        {
            Record(commands, pipelines, anySheath, anyWake, anySparks, anyStreamers);
            return;
        }

        if (target.ColorAttachment is not { } color || target.DepthAttachment is not { } depth)
        {
            return;
        }

        Span<VkImageMemoryBarrier2> images = stackalloc VkImageMemoryBarrier2[2];
        var barriers = new BarrierBatch(images);
        barriers.Add(color, ImageBarrierInfo.Presets.ColorAttachmentReadWrite, inForceBarrier: true);
        barriers.Add(depth, ImageBarrierInfo.Presets.DepthStencilAttachmentReadWrite, inForceBarrier: true);
        barriers.SubmitAndFlush(commands);

        var colorAttachment = new VkRenderingAttachmentInfo
        {
            ImageLayout = VkImageLayout.ColorAttachmentOptimal,
            ImageView = color.ImageView,
            ResolveMode = VkResolveModeFlags.None,
            LoadOp = VkAttachmentLoadOp.Load,
            StoreOp = VkAttachmentStoreOp.Store,
        };
        var depthAttachment = new VkRenderingAttachmentInfo
        {
            ImageLayout = VkImageLayout.DepthStencilAttachmentOptimal,
            ImageView = depth.ImageView,
            ResolveMode = VkResolveModeFlags.None,
            LoadOp = VkAttachmentLoadOp.Load,
            StoreOp = VkAttachmentStoreOp.Store,
        };
        var rendering = new VkRenderingInfo
        {
            RenderArea = new VkRect2D(target.Extent),
            LayerCount = 1,
            ColorAttachmentCount = 1,
            ColorAttachments = &colorAttachment,
            DepthAttachment = &depthAttachment,
            StencilAttachment = depth.HasStencil ? &depthAttachment : null,
        };
        commands.BeginRendering(in rendering);
        try
        {
            Record(commands, pipelines, anySheath, anyWake, anySparks, anyStreamers);
        }
        finally
        {
            commands.EndRendering();
        }
    }

    /// <summary>Culls the queued items for one view and fills <see cref="_viewDraws"/>. False when nothing survives.</summary>
    /// <param name="inside">The vehicle the camera sits in when the view is from inside one, else null: its wake is
    /// tested against the scene beyond it (<see cref="FlattenDepth"/>).</param>
    private bool PrepareView(Camera camera, Vehicle? inside, RenderTarget target, out bool anySheath, out bool anyWake,
        out bool anySparks, out bool anyStreamers)
    {
        anySheath = false;
        anyWake = false;
        anySparks = false;
        anyStreamers = false;
        _viewDraws.Clear();

        ViewProjection mvp = camera.MVP;
        float4x4 viewProjection = mvp.viewProjection;
        // Pixels per metre at clip w = 1 (purr2d2: |M22| * height / (2 w)); valid for perspective and ortho.
        float focalPixels = MathF.Abs(mvp.projection.M22) * 0.5f * target.Extent.Height;
        _viewPixelSize = focalPixels > 0f && float.IsFinite(focalPixels) ? 1f / focalPixels : 0f;

        Span<PlasmaDrawItem> items = CollectionsMarshal.AsSpan(_items);
        for (int i = 0; i < items.Length; i++)
        {
            ref readonly PlasmaDrawItem item = ref items[i];
            ref readonly PlasmaFrameParams frame = ref item.Frame;
            if (item.Vehicle is not { IsDisposed: false } vehicle)
            {
                continue;
            }

            SimpleVkMesh? mesh = item.Mesh?.Drawable;
            int emitters = mesh is not null ? item.Mesh!.EmitterCount : 0;
            bool wantSheath = mesh is not null && mesh.IndexCount > 0 && frame.SheathLayers >= 2;
            bool wantWake = frame.WakeTubes >= 1 && frame.WakeLength > 0f;
            bool wantSparks = emitters > 0 && frame.SparkCount > 0 && frame.SparkRate > 0f && frame.SparkBrightness > 0f;
            int roots = mesh is not null ? item.Mesh!.StreamerCount : 0;
            bool wantStreamers = roots > 0 && frame.StreamerCount > 0 && frame.StreamerLength > 0f && item.Mesh!.StreamerSpacing > 0f;
            if (!wantSheath && !wantWake && !wantSparks && !wantStreamers)
            {
                continue;
            }

            // Mesh frame -> Ego in double (row vectors: translate to the mesh centre, then assembly -> Ego).
            Vector3 center = item.MeshCenterAsmb;
            double4x4 meshToEgo = double4x4.CreateTranslation(new double3(center.X, center.Y, center.Z))
                                  * vehicle.GetMatrixAsmb2Ego(camera);
            double3 originEgo = meshToEgo.Translation;
            float reach = NonNegative(item.BoundRadius) + NonNegative(frame.Standoff)
                          + MathF.Max(NonNegative(frame.StreamerLength), NonNegative(frame.WakeLength));
            if (!IsFinite(originEgo) || camera.IsSphereOutsideFrustum(originEgo, reach))
            {
                continue;
            }

            // The camera is the Ego origin. meshToEgo is rigid ([R 0; t 1]), so its inverse maps 0 to -t * R^T.
            var cameraInMesh = new Vector3(
                (float)-double3.Dot(originEgo, meshToEgo.X.XYZ),
                (float)-double3.Dot(originEgo, meshToEgo.Y.XYZ),
                (float)-double3.Dot(originEgo, meshToEgo.Z.XYZ));

            float4x4 meshToClip = float4x4.Pack(in meshToEgo) * viewProjection;

            // Clip w of the mesh origin is row W of the matrix (row vector (0,0,0,1)).
            float originW = meshToClip.W.W;
            float hullPixels = ProjectedPixels(item.BoundRadius, originW, focalPixels);

            int layers = 0;
            if (wantSheath && hullPixels >= SheathMinPixels)
            {
                int max = Math.Min(frame.SheathLayers, PlasmaPacking.MaxLayers);
                int wanted = (int)MathF.Min(MathF.Round(hullPixels / PixelsPerSheathLayer), max);
                layers = Math.Max(2, Math.Min(max, Math.Max(MinSheathLayers, wanted)));
            }

            int tubes = 0;
            if (wantWake)
            {
                // Measure the wake where it is nearest the camera: the origin or the tail.
                Vector3 flow = FlowOrDefault(frame.FlowDirection);
                Vector3 tail = flow * (frame.WakeStation + frame.WakeLength);
                float tailW = tail.X * meshToClip.X.W + tail.Y * meshToClip.Y.W + tail.Z * meshToClip.Z.W + meshToClip.W.W;
                float wakePixels = ProjectedPixels(frame.WakeLength, MathF.Min(originW, tailW), focalPixels);
                if (wakePixels >= WakeMinPixels)
                {
                    int max = Math.Min(frame.WakeTubes, PlasmaPacking.MaxLayers - 1);
                    tubes = wakePixels > WakeFullDetailPixels
                        ? max
                        : Math.Min(max, Math.Max(MinWakeTubes, (int)MathF.Round(max * wakePixels / WakeFullDetailPixels)));
                }
            }

            // Sparks: the whole hull must span a few dozen pixels, or the streaks would be specks.
            int sparks = wantSparks && 2f * hullPixels >= SparkMinPixels ? PlasmaLookSolver.SparkInstances(frame.SparkCount, emitters) : 0;

            // Streamers: as many as the hull's size on screen can show. Fewer roots drawn means the same surface
            // shared among fewer streamers, so each is wider.
            int streamers = 0;
            float streamerWidth = 0f;
            if (wantStreamers && 2f * hullPixels >= StreamerMinPixels)
            {
                int most = Math.Min(frame.StreamerCount, roots);
                float share = Math.Clamp(2f * hullPixels / StreamerFullPixels, 0f, 1f);
                streamers = Math.Min(most, Math.Max(MinStreamers, (int)MathF.Round(most * share)));
                streamerWidth = LookTuning.StreamerWidthPerSpacing * item.Mesh!.StreamerSpacing * MathF.Sqrt((float)roots / streamers);
            }

            if ((layers == 0 && tubes == 0 && sparks == 0 && streamers == 0)
                || !float.IsFinite(cameraInMesh.X + cameraInMesh.Y + cameraInMesh.Z))
            {
                continue;
            }

            Matrix4x4 clip = ToMatrix4x4(in meshToClip);
            Matrix4x4 wakeClip = clip;
            bool fromInside = inside is not null && ReferenceEquals(vehicle, inside);
            if (tubes > 0 && fromInside)
            {
                float beyond = cameraInMesh.Length() + InteriorReachRadii * NonNegative(item.BoundRadius) + InteriorReachMetres;
                FlattenDepth(ref wakeClip, DepthAt(in mvp.projection, beyond));
            }

            anyStreamers |= streamers > 0;

            anySheath |= layers > 0;
            anyWake |= tubes > 0;
            anySparks |= sparks > 0;
            _viewDraws.Add(new ViewDraw
            {
                Item = i,
                Mesh = layers > 0 ? mesh : null,
                SparkMesh = sparks > 0 ? mesh : null,
                MeshToClip = clip,
                WakeToClip = wakeClip,
                FromInside = fromInside,
                CameraInMesh = cameraInMesh,
                Layers = layers,
                Tubes = tubes,
                Sparks = sparks,
                Emitters = emitters,
                FirstEmitter = sparks > 0 ? item.Mesh!.EmitterStart : 0,
                StreamerMesh = streamers > 0 ? mesh : null,
                Streamers = streamers,
                FirstRoot = streamers > 0 ? item.Mesh!.StreamerStart : 0,
                StreamerWidth = streamerWidth,
            });
        }

        return _viewDraws.Count > 0;
    }

    private void Record(CommandBuffer commands, PipelineSet pipelines, bool anySheath, bool anyWake, bool anySparks, bool anyStreamers)
    {
        Program.SetViewport(commands);
        Span<PlasmaDrawItem> items = CollectionsMarshal.AsSpan(_items);
        Span<ViewDraw> draws = CollectionsMarshal.AsSpan(_viewDraws);

        if (anySheath)
        {
            commands.BindPipeline(VkPipelineBindPoint.Graphics, pipelines.Sheath);
            for (int i = 0; i < draws.Length; i++)
            {
                ref readonly ViewDraw draw = ref draws[i];
                if (draw.Layers == 0 || draw.Mesh is not { } mesh)
                {
                    continue;
                }

                PlasmaPush push = PlasmaPushBuilder.Sheath(in items[draw.Item].Frame, in draw.MeshToClip, draw.CameraInMesh, 1f, draw.Layers);
                // Every term of a shell is multiplied by the shock colour. While that is black (a hull still
                // glowing after the plasma has gone) only instance 0, the skin, adds anything.
                int instances = PlasmaPacking.IsBlack(push.Shock) ? 1 : draw.Layers;
                mesh.BindVertexStream(commands, MeshAttribute.Interleaved, 0);
                mesh.BindIndices(commands);
                commands.PushConstants(_layout, PushStages, ByteSize.Zero, push);
                commands.DrawIndexed(mesh.IndexCount, instances, 0, 0, 0);
                _drawsThisFrame++;
            }
        }

        if (anyWake && _lattice?.Drawable is { } lattice)
        {
            commands.BindPipeline(VkPipelineBindPoint.Graphics, pipelines.Wake);
            // The vertex index is the lattice point, so each point is worked out once for the six corners that meet
            // at it. The pipeline has no vertex input; only the indices are bound.
            lattice.BindIndices(commands);
            for (int i = 0; i < draws.Length; i++)
            {
                ref readonly ViewDraw draw = ref draws[i];
                if (draw.Tubes == 0)
                {
                    continue;
                }

                PlasmaPush push = PlasmaPushBuilder.Wake(in items[draw.Item].Frame, in draw.WakeToClip, draw.CameraInMesh, 1f, draw.Tubes,
                    draw.FromInside);
                if (PlasmaPacking.IsBlack(push.Wake))
                {
                    // The column's colour is the wake colour, or the shock colour at the wake's luminance.
                    continue;
                }

                commands.PushConstants(_layout, PushStages, ByteSize.Zero, push);
                commands.DrawIndexed(PlasmaPushBuilder.WakeVertexCount, draw.Tubes, 0, 0, 0);
                _drawsThisFrame++;
            }
        }

        if (anyStreamers)
        {
            commands.BindPipeline(VkPipelineBindPoint.Graphics, pipelines.Streamers);
            for (int i = 0; i < draws.Length; i++)
            {
                ref readonly ViewDraw draw = ref draws[i];
                if (draw.Streamers == 0 || draw.StreamerMesh is not { } mesh)
                {
                    continue;
                }

                // As the sparks below: instance k reads vertex firstInstance + k, here the roots after the emitters.
                PlasmaPush push = PlasmaPushBuilder.Streamers(in items[draw.Item].Frame, in draw.MeshToClip, draw.CameraInMesh, 1f,
                    draw.StreamerWidth, draw.FromInside);
                if (PlasmaPacking.IsBlack(push.Wake))
                {
                    // As the wake column: a streamer's colour is nothing without the wake's.
                    continue;
                }

                mesh.BindVertexStream(commands, MeshAttribute.Interleaved, 0);
                commands.PushConstants(_layout, PushStages, ByteSize.Zero, push);
                commands.Draw(PlasmaPushBuilder.StreamerVertexCount, draw.Streamers, 0, firstInstance: draw.FirstRoot);
                _drawsThisFrame++;
            }
        }

        if (anySparks)
        {
            commands.BindPipeline(VkPipelineBindPoint.Graphics, pipelines.Sparks);
            for (int i = 0; i < draws.Length; i++)
            {
                ref readonly ViewDraw draw = ref draws[i];
                if (draw.Sparks == 0 || draw.SparkMesh is not { } mesh)
                {
                    continue;
                }

                // The binding advances per instance, so instance k reads vertex firstInstance + k: the emitter copies
                // appended after the mesh's own vertices. The six quad corners come from gl_VertexIndex. Slots beyond
                // the emitters (a debris setting above 1) are the same draw again with another seed.
                mesh.BindVertexStream(commands, MeshAttribute.Interleaved, 0);
                ref readonly PlasmaFrameParams frame = ref items[draw.Item].Frame;
                int left = draw.Sparks;
                for (int copy = 0; left > 0 && copy < LookTuning.MaxSparkCopies; copy++)
                {
                    int count = Math.Min(left, draw.Emitters);
                    PlasmaPush push = copy == 0
                        ? PlasmaPushBuilder.Sparks(in frame, in draw.MeshToClip, draw.CameraInMesh, 1f, _viewPixelSize)
                        : PlasmaPushBuilder.Sparks(frame with { Seed = PlasmaLookSolver.SparkCopySeed(frame.Seed, copy) },
                            in draw.MeshToClip, draw.CameraInMesh, 1f, _viewPixelSize);
                    commands.PushConstants(_layout, PushStages, ByteSize.Zero, push);
                    commands.Draw(PlasmaPushBuilder.SparkVertexCount, count, 0, firstInstance: draw.FirstEmitter);
                    _drawsThisFrame++;
                    left -= count;
                }
            }
        }
    }

    /// <summary>
    /// Makes <paramref name="m"/> put every point at the depth <paramref name="depth"/>, leaving where it lands on the
    /// screen (clip x, y and w) as it was: clip z becomes depth times clip w. Used for the wake of the vehicle the
    /// camera sits in. The wake column runs through the vehicle's afterbody, which from outside the hull hides; from
    /// the cabin the column's near part lay in front of the far walls and was drawn over them. At a depth just beyond
    /// the vehicle it is drawn only where the scene there lies further away than the vehicle, which from the cabin is
    /// through its windows (the glass is drawn after it, <see cref="DrawBeforeGlass"/>), and never over its walls.
    /// Points nearer than the near plane are then drawn too, where they land on a window. The sheath, streamers and
    /// sparks lie outside the hull and keep their depth, so they still cover the vehicle's own hull where that is
    /// seen through a window.
    /// </summary>
    private static void FlattenDepth(ref Matrix4x4 m, float depth)
    {
        // Row vectors: clip z = p . column 3, clip w = p . column 4.
        m.M13 = depth * m.M14;
        m.M23 = depth * m.M24;
        m.M33 = depth * m.M34;
        m.M43 = depth * m.M44;
    }

    /// <summary>The depth (clip z over clip w) of a point <paramref name="distance"/> metres straight ahead of the
    /// camera under <paramref name="projection"/>; 0, the far end of the game's reversed depth, if it has none.</summary>
    private static float DepthAt(in float4x4 projection, float distance)
    {
        // Row vectors: clip = (0, 0, z, 1) * projection. The game's camera looks down -z (Camera.cs: M34 = -1).
        float z = -distance;
        float w = z * projection.Z.W + projection.W.W;
        float depth = (z * projection.Z.Z + projection.W.Z) / w;
        return w > 0f && float.IsFinite(depth) ? Math.Clamp(depth, 0f, 1f) : 0f;
    }

    /// <summary>On-screen size in pixels of <paramref name="length"/> metres at clip depth <paramref name="clipW"/>.</summary>
    private static float ProjectedPixels(float length, float clipW, float focalPixels)
    {
        if (!(length > 0f) || !float.IsFinite(length))
        {
            return 0f;
        }

        // At or behind the camera plane the object surrounds the camera: treat it as large.
        return clipW > MinClipW ? length * focalPixels / clipW : float.PositiveInfinity;
    }

    /// <summary>
    /// Brutal <c>float4x4</c> and <c>System.Numerics.Matrix4x4</c> are both row-vector, row-major: float4x4.Mij is row
    /// i (X, Y, Z, W) component j (x, y, z, w), the same element as Matrix4x4.Mij, and both store M11..M44 in that
    /// order. Copied element by element so the result does not depend on the layout.
    /// </summary>
    private static Matrix4x4 ToMatrix4x4(in float4x4 m) => new(
        m.X.X, m.X.Y, m.X.Z, m.X.W,
        m.Y.X, m.Y.Y, m.Y.Z, m.Y.W,
        m.Z.X, m.Z.Y, m.Z.Z, m.Z.W,
        m.W.X, m.W.Y, m.W.Z, m.W.W);
}
