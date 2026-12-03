using RenderCore.Mesh;

namespace FallingStar.Rendering;

/// <summary>
/// Opaque handle to an uploaded sheath mesh (a device-local <see cref="SimpleVkMesh"/> holding interleaved
/// <c>PlasmaVertex</c> data and 32-bit indices). The vertex data ends with copies of the spark emitters, which no
/// index refers to: the spark draw reads them at instance rate from <see cref="EmitterStart"/> on. Created by
/// <see cref="PlasmaRenderer.CreateMesh"/> and released only through <see cref="PlasmaRenderer.RetireMesh"/> or
/// <see cref="PlasmaRenderer.Dispose"/>.
/// </summary>
internal sealed class PlasmaGpuMesh : IDisposable
{
    private PlasmaRenderer? _owner;
    private SimpleVkMesh? _native;

    internal PlasmaGpuMesh(PlasmaRenderer owner, SimpleVkMesh native, int vertexCount, int indexCount, int emitterStart, int emitterCount)
    {
        _owner = owner;
        _native = native;
        VertexCount = vertexCount;
        IndexCount = indexCount;
        EmitterStart = emitterStart;
        EmitterCount = emitterCount;
    }

    /// <summary>Vertices uploaded, the appended spark emitters included.</summary>
    public int VertexCount { get; }

    public int IndexCount { get; }

    /// <summary>Index of the first spark emitter vertex: the draw's firstInstance.</summary>
    public int EmitterStart { get; }

    /// <summary>Spark emitter vertices at the end of the vertex data; 0 means no sparks.</summary>
    public int EmitterCount { get; }

    /// <summary>True once the mesh has been handed to <see cref="PlasmaRenderer.RetireMesh"/>; it is never drawn again.</summary>
    public bool IsRetired { get; private set; }

    /// <summary>The GPU mesh, or null once retired or released.</summary>
    internal SimpleVkMesh? Drawable => IsRetired ? null : _native;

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
        native.Dispose();
    }

    /// <summary>Called by the game's <c>RetiredResourceQueue</c> once no frame in flight can use the mesh.</summary>
    void IDisposable.Dispose() => Release();
}
