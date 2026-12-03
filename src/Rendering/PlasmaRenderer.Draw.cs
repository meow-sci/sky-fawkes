using System.Numerics;
using System.Runtime.InteropServices;
using Brutal;
using Brutal.Numerics;
using Brutal.VulkanApi;
using Brutal.VulkanApi.Abstractions;
using FallingStar.Gpu;
using KSA;
using KSA.Rendering;
using RenderCore;
using RenderCore.Mesh;

namespace FallingStar.Rendering;

internal sealed unsafe partial class PlasmaRenderer
{
    // Level of detail (DESIGN section 6), in pixels of the view's offscreen target.
    private const float SheathMinPixels = 3f;
    private const float PixelsPerSheathLayer = 12f;
    private const int MinSheathLayers = 3;
    private const float WakeMinPixels = 1.5f;
    private const float WakeFullDetailPixels = 40f;
    private const int MinWakeTubes = 2;

    /// <summary>Clip-space w below which a point counts as at or behind the camera (full detail).</summary>
    private const float MinClipW = 1e-3f;

    /// <summary>One item that survived culling in the view being recorded.</summary>
    private struct ViewDraw
    {
        public int Item;
        public SimpleVkMesh? Mesh;
        public Matrix4x4 MeshToClip;
        public Vector3 CameraInMesh;
        public int Layers;
        public int Tubes;
    }

    private readonly List<ViewDraw> _viewDraws = new(16);

    /// <summary>
    /// Called from the <c>SuperMeshRenderSystem.RenderTranslucencyPass</c> postfix with its arguments. Culls, picks the
    /// level of detail and records this view's sheath and wake draws into <paramref name="commandBuffer"/>.
    /// </summary>
    public void Draw(IViewport viewport, CommandBuffer commandBuffer, bool useCustomRenderPass)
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
            || !_pipelines.TryGetValue(Key(target), out PipelinePair pair))
        {
            return;
        }

        if (!PrepareView(viewport.GetCamera(), target, out bool anySheath, out bool anyWake))
        {
            return;
        }

        // Stock callers pass true: KSA has already ended its own scope, so re-open the scene target (MSAA attachments
        // when enabled) with Load/Store and leave the resolve to KSA. With false the caller's scope is still open and
        // only draws may be appended.
        if (!useCustomRenderPass)
        {
            Record(commands, pair, anySheath, anyWake);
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
            Record(commands, pair, anySheath, anyWake);
        }
        finally
        {
            commands.EndRendering();
        }
    }

    /// <summary>Culls the queued items for one view and fills <see cref="_viewDraws"/>. False when nothing survives.</summary>
    private bool PrepareView(Camera camera, RenderTarget target, out bool anySheath, out bool anyWake)
    {
        anySheath = false;
        anyWake = false;
        _viewDraws.Clear();

        ViewProjection mvp = camera.MVP;
        float4x4 viewProjection = mvp.viewProjection;
        // Pixels per metre at clip w = 1 (purr2d2: |M22| * height / (2 w)); valid for perspective and ortho.
        float focalPixels = MathF.Abs(mvp.projection.M22) * 0.5f * target.Extent.Height;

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
            bool wantSheath = mesh is not null && mesh.IndexCount > 0 && frame.SheathLayers >= 2;
            bool wantWake = frame.WakeTubes >= 1 && frame.WakeLength > 0f;
            if (!wantSheath && !wantWake)
            {
                continue;
            }

            // Mesh frame -> Ego in double (row vectors: translate to the mesh centre, then assembly -> Ego).
            Vector3 center = item.MeshCenterAsmb;
            double4x4 meshToEgo = double4x4.CreateTranslation(new double3(center.X, center.Y, center.Z))
                                  * vehicle.GetMatrixAsmb2Ego(camera);
            double3 originEgo = meshToEgo.Translation;
            float reach = NonNegative(item.BoundRadius) + NonNegative(frame.Standoff)
                          + MathF.Max(NonNegative(frame.FlankLength), NonNegative(frame.WakeLength));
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

            if ((layers == 0 && tubes == 0) || !float.IsFinite(cameraInMesh.X + cameraInMesh.Y + cameraInMesh.Z))
            {
                continue;
            }

            anySheath |= layers > 0;
            anyWake |= tubes > 0;
            _viewDraws.Add(new ViewDraw
            {
                Item = i,
                Mesh = layers > 0 ? mesh : null,
                MeshToClip = ToMatrix4x4(in meshToClip),
                CameraInMesh = cameraInMesh,
                Layers = layers,
                Tubes = tubes,
            });
        }

        return _viewDraws.Count > 0;
    }

    private void Record(CommandBuffer commands, PipelinePair pair, bool anySheath, bool anyWake)
    {
        Program.SetViewport(commands);
        Span<PlasmaDrawItem> items = CollectionsMarshal.AsSpan(_items);
        Span<ViewDraw> draws = CollectionsMarshal.AsSpan(_viewDraws);

        if (anySheath)
        {
            commands.BindPipeline(VkPipelineBindPoint.Graphics, pair.Sheath);
            for (int i = 0; i < draws.Length; i++)
            {
                ref readonly ViewDraw draw = ref draws[i];
                if (draw.Layers == 0 || draw.Mesh is not { } mesh)
                {
                    continue;
                }

                PlasmaPush push = PlasmaPushBuilder.Sheath(in items[draw.Item].Frame, in draw.MeshToClip, draw.CameraInMesh, 1f, draw.Layers);
                mesh.BindVertexStream(commands, MeshAttribute.Interleaved, 0);
                mesh.BindIndices(commands);
                commands.PushConstants(_layout, PushStages, ByteSize.Zero, push);
                commands.DrawIndexed(mesh.IndexCount, draw.Layers, 0, 0, 0);
                _drawsThisFrame++;
            }
        }

        if (anyWake)
        {
            commands.BindPipeline(VkPipelineBindPoint.Graphics, pair.Wake);
            for (int i = 0; i < draws.Length; i++)
            {
                ref readonly ViewDraw draw = ref draws[i];
                if (draw.Tubes == 0)
                {
                    continue;
                }

                PlasmaPush push = PlasmaPushBuilder.Wake(in items[draw.Item].Frame, in draw.MeshToClip, draw.CameraInMesh, 1f, draw.Tubes);
                commands.PushConstants(_layout, PushStages, ByteSize.Zero, push);
                commands.Draw(PlasmaPushBuilder.WakeVertexCount, draw.Tubes, 0, 0);
                _drawsThisFrame++;
            }
        }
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
