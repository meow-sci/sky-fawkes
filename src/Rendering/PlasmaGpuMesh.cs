using Brutal.VulkanApi.Abstractions;
using RenderCore.Mesh;

namespace SkyFawkes.Rendering;

/// <summary>
/// Opaque handle to an uploaded sheath mesh (a device-local <see cref="SimpleVkMesh"/> holding interleaved
/// <c>PlasmaVertex</c> data and 32-bit indices). The vertex data ends with copies of the spark emitters and then the
/// streamer roots, which no index refers to: the spark draw reads at instance rate from <see cref="EmitterStart"/>
/// on, the streamer draw from <see cref="StreamerStart"/> on. Created by
/// <see cref="PlasmaRenderer.CreateMesh"/> and released only through <see cref="PlasmaRenderer.RetireMesh"/> or
/// <see cref="PlasmaRenderer.Dispose"/>. The copy that fills its buffers is under way on the GPU when it is created;
/// it is drawable once <see cref="PollUpload"/> has found that copy done.
/// </summary>
internal sealed class PlasmaGpuMesh : IDisposable
{
    private PlasmaRenderer? _owner;
    private SimpleVkMesh? _native;

    /// <summary>The staging pool whose submitted copy fills the buffers, kept until that copy is done (its memory is
    /// what the copy reads); null from then on.</summary>
    private StagingPool? _upload;

    /// <param name="upload">The pool whose copy into <paramref name="native"/> has been submitted and not waited
    /// for; null when the copy is already done.</param>
    internal PlasmaGpuMesh(PlasmaRenderer owner, SimpleVkMesh native, StagingPool? upload, int vertexCount, int indexCount, int emitterStart,
        int emitterCount, int streamerCount, float streamerSpacing)
    {
        _owner = owner;
        _native = native;
        _upload = upload;
        VertexCount = vertexCount;
        IndexCount = indexCount;
        EmitterStart = emitterStart;
        EmitterCount = emitterCount;
        StreamerStart = emitterStart + emitterCount;
        StreamerCount = streamerCount;
        StreamerSpacing = streamerSpacing;
    }

    /// <summary>Vertices uploaded, the appended spark emitters and streamer roots included.</summary>
    public int VertexCount { get; }

    public int IndexCount { get; }

    /// <summary>Index of the first spark emitter vertex: the draw's firstInstance.</summary>
    public int EmitterStart { get; }

    /// <summary>Spark emitter vertices after the mesh's own; 0 means no sparks.</summary>
    public int EmitterCount { get; }

    /// <summary>Index of the first streamer root vertex: that draw's firstInstance.</summary>
    public int StreamerStart { get; }

    /// <summary>Streamer root vertices at the end of the vertex data; 0 means no streamers.</summary>
    public int StreamerCount { get; }

    /// <summary>Mean distance between neighbouring streamer roots on the hull, m.</summary>
    public float StreamerSpacing { get; }

    /// <summary>True once the mesh has been handed to <see cref="PlasmaRenderer.RetireMesh"/>; it is never drawn again.</summary>
    public bool IsRetired { get; private set; }

    /// <summary>The GPU mesh, or null while its upload is under way and once retired or released.</summary>
    internal SimpleVkMesh? Drawable => IsRetired || _upload is not null ? null : _native;

    /// <summary>
    /// Asks, without waiting, whether the copy into the buffers is done, and frees its staging memory when it is
    /// (main thread, outside command recording). True from then on.
    /// </summary>
    internal bool PollUpload()
    {
        StagingPool? pool = _upload;
        if (pool is null)
        {
            return true;
        }

        if (!pool.WaitFor(0))
        {
            return false;
        }

        _upload = null;
        pool.Dispose();
        return true;
    }

    internal void MarkRetired() => IsRetired = true;

    /// <summary>Frees the GPU buffers once; later calls do nothing. Caller guarantees the GPU no longer uses them.</summary>
    internal void Release()
    {
        SimpleVkMesh? native = _native;
        if (native is null)
        {
            return;
        }

        _native = null;
        IsRetired = true;
        PlasmaRenderer? owner = _owner;
        _owner = null;
        owner?.Forget(this);
        StagingPool? pool = _upload;
        _upload = null;
        if (pool is not null)
        {
            try
            {
                // A copy still under way reads the staging memory and writes the buffers: wait for it.
                pool.Dispose();
            }
            catch (Exception)
            {
                // Completion is unknown (device lost or wait failed): keep the buffers rather than free in-use memory.
                return;
            }
        }

        native.Dispose();
    }

    /// <summary>Called by the game's <c>RetiredResourceQueue</c> once no frame in flight can use the mesh.</summary>
    void IDisposable.Dispose() => Release();
}
