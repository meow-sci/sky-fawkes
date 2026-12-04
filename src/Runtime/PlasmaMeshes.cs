using System.Numerics;
using SkyFawkes.Geometry;
using SkyFawkes.Rendering;
using KSA;
using KSA.Aero;

namespace SkyFawkes.Runtime;

/// <summary>
/// Keeps every vehicle's plasma mesh current (DESIGN 5.1): polls the aero mesh by reference, copies and triangulates
/// it on the main thread, bakes on at most <see cref="MaxConcurrentBakes"/> workers, starts the upload of finished
/// bakes on the main thread (at most <see cref="MaxUploadsPerFrame"/> per frame), hands each mesh to its effect once
/// the GPU has copied it, and retires replaced GPU meshes. Nothing here waits for a worker or for the GPU.
/// </summary>
/// <remarks>
/// The aero mesh is reached through <c>PartTree.Aerodynamics</c> (KSA/PartTree.cs:231, Volatile.Read, never blocks)
/// and <c>Aerodynamics.Mesh</c> (KSA.Aero/Aerodynamics.cs:15, null after Clear and during in-flight rebuilds), then
/// read by <see cref="AeroMeshExtractor"/>. <c>Aerodynamics.GetSurfaceFlow()</c> and <c>AwaitAerodynamics()</c> are
/// never touched.
/// </remarks>
internal sealed class PlasmaMeshes
{
    internal const int MaxConcurrentBakes = 2;
    internal const int MaxUploadsPerFrame = 2;

    private readonly List<PlasmaBakeJob> _waiting = new(8);
    private readonly List<PlasmaBakeJob> _running = new(MaxConcurrentBakes);
    private readonly List<PlasmaBakeJob> _ready = new(8);

    /// <summary>Bakes whose upload has been started and whose mesh the GPU has not finished copying.</summary>
    private readonly List<(PlasmaBakeJob Job, PlasmaGpuMesh Gpu, long Started)> _uploading = new(4);

    /// <summary>Frames counted by <see cref="AdoptUploads"/>.</summary>
    private long _frame;

    internal int Waiting => _waiting.Count;
    internal int Running => _running.Count;

    /// <summary>Finished bakes not yet with their effect: waiting for their upload to start, or for it to be done.</summary>
    internal int AwaitingUpload => _ready.Count + _uploading.Count;

    /// <summary>How many frames after its upload was started the last mesh was handed to its effect, and the most
    /// so far: 1 when the GPU had copied it by the next frame.</summary>
    internal int LastUploadFrames { get; private set; }

    internal int LongestUploadFrames { get; private set; }
    internal int Uploaded { get; private set; }

    /// <summary>Polls the vehicle's aero mesh and queues a bake when it changed (main thread, every frame).</summary>
    internal void Track(VehicleEffect effect, Vehicle vehicle, int resolution, PlasmaRenderer renderer)
    {
        PartTree? tree = vehicle.Parts;
        if (tree is null || tree.IsDisposed)
        {
            Drop(effect, renderer);
            effect.Tree = null;
            return;
        }

        if (!ReferenceEquals(tree, effect.Tree))
        {
            // A different part tree may use a different assembly origin: the old shape is no longer placed right.
            if (effect.Tree is not null) Drop(effect, renderer);
            effect.Tree = tree;
        }

        AeroMesh? mesh = tree.Aerodynamics?.Mesh;
        if (mesh is null) return; // rebuild in progress: keep drawing the previous plasma mesh
        if (ReferenceEquals(mesh, effect.Source))
        {
            if (effect.SourceResolution == resolution) return;
            effect.SourceResolution = resolution;
            // A quality change rebakes a good mesh (the old one stays drawn meanwhile); a mesh that was empty or
            // failed stays remembered as such until the aero mesh itself changes.
            if (effect.MeshState is PlasmaMeshState.Empty or PlasmaMeshState.Failed) return;
        }

        effect.Source = mesh;
        effect.SourceResolution = resolution;
        Queue(effect, mesh, resolution, renderer);
    }

    /// <summary>
    /// Hands every mesh whose copy the GPU has finished to its effect (main thread, outside recording, before the
    /// frame's vehicles are updated, so the frame that finds the copy done already draws the mesh). As a rule that
    /// is the frame after <see cref="Pump"/> started the upload, which is the frame a mesh was first drawn in when
    /// the upload was waited for; it is a later one only when the GPU was busy for longer than a frame. The mesh it
    /// replaces is retired here too, before the draw list is made, so no frame is drawn with neither.
    /// </summary>
    internal void AdoptUploads(PlasmaRenderer renderer)
    {
        _frame++;
        for (int i = 0; i < _uploading.Count; i++)
        {
            (PlasmaBakeJob job, PlasmaGpuMesh gpu, long started) = _uploading[i];
            VehicleEffect effect = job.Owner;
            if (job.IsCancelled || !ReferenceEquals(effect.PendingBake, job))
            {
                // Replaced by a newer bake, or its effect was dropped, while the copy was under way.
                _uploading.RemoveAt(i--);
                renderer.RetireMesh(gpu);
                continue;
            }

            bool done;
            try
            {
                done = gpu.PollUpload();
            }
            catch (Exception error)
            {
                _uploading.RemoveAt(i--);
                renderer.RetireMesh(gpu);
                Fail(effect, "Plasma mesh upload", error, renderer);
                continue;
            }

            if (!done) continue;
            _uploading.RemoveAt(i--);
            effect.PendingBake = null;
            renderer.RetireMesh(effect.GpuMesh);
            effect.GpuMesh = gpu;
            effect.Mesh = job.Mesh;
            effect.Exposure = job.Exposure;
            effect.StreamerWalled = job.StreamerWalled;
            effect.MeshState = PlasmaMeshState.Ready;
            Uploaded++;
            LastUploadFrames = (int)Math.Min(_frame - started, int.MaxValue);
            LongestUploadFrames = Math.Max(LongestUploadFrames, LastUploadFrames);
        }
    }

    /// <summary>Collects finished bakes, starts queued ones and starts the upload of up to two (main thread, outside
    /// recording).</summary>
    internal void Pump(PlasmaRenderer renderer)
    {
        for (int i = _running.Count - 1; i >= 0; i--)
        {
            PlasmaBakeJob job = _running[i];
            if (!job.IsCompleted) continue;
            _running.RemoveAt(i);
            Collect(job, renderer);
        }

        while (_running.Count < MaxConcurrentBakes && _waiting.Count > 0)
        {
            PlasmaBakeJob job = _waiting[0];
            _waiting.RemoveAt(0);
            if (job.IsCancelled || !ReferenceEquals(job.Owner.PendingBake, job))
            {
                job.Finish();
                continue;
            }

            try
            {
                job.Start();
                _running.Add(job);
            }
            catch (Exception error)
            {
                job.Finish();
                Fail(job.Owner, "Plasma mesh bake start", error, renderer);
            }
        }

        int uploads = 0;
        while (uploads < MaxUploadsPerFrame && _ready.Count > 0)
        {
            PlasmaBakeJob job = _ready[0];
            _ready.RemoveAt(0);
            if (!ReferenceEquals(job.Owner.PendingBake, job)) continue;
            Upload(job, renderer);
            uploads++;
        }
    }

    /// <summary>Retires the GPU mesh and cancels any bake of <paramref name="effect"/> (vehicle gone or swept).</summary>
    internal void Release(VehicleEffect effect, PlasmaRenderer renderer)
    {
        Drop(effect, renderer);
        effect.Source = null;
        effect.Tree = null;
        effect.MeshState = PlasmaMeshState.None;
    }

    /// <summary>Cancels every bake; running workers finish on their own and are discarded. An upload under way
    /// cannot be taken back: its mesh is disowned here, so <see cref="AdoptUploads"/> retires it when it next runs,
    /// and the renderer releases it with its others if that never happens.</summary>
    internal void CancelAll()
    {
        foreach (PlasmaBakeJob job in _waiting) { job.Cancel(); job.Finish(); }
        foreach (PlasmaBakeJob job in _running) job.Cancel();
        foreach (PlasmaBakeJob job in _ready) job.Finish();
        foreach ((PlasmaBakeJob job, _, _) in _uploading)
        {
            if (ReferenceEquals(job.Owner.PendingBake, job)) job.Owner.PendingBake = null;
        }

        _waiting.Clear();
        _ready.Clear();
        // Running jobs stay listed until they stop, so their cancellation sources are released by Pump.
    }

    private void Queue(VehicleEffect effect, AeroMesh mesh, int resolution, PlasmaRenderer renderer)
    {
        effect.PendingBake?.Cancel();
        effect.PendingBake = null;
        effect.MeshError = null;
        try
        {
            if (!AeroMeshExtractor.TryExtract(mesh, out AeroMeshExtract extract))
            {
                Empty(effect, renderer);
                return;
            }

            var job = new PlasmaBakeJob(effect, extract.Positions, extract.SolidIndices, extract.SheetIndices, extract.Options, resolution);
            effect.PendingBake = job;
            effect.MeshState = PlasmaMeshState.Baking;
            _waiting.Add(job);
        }
        catch (Exception error)
        {
            Fail(effect, "Plasma mesh extraction", error, renderer);
        }
    }

    private void Collect(PlasmaBakeJob job, PlasmaRenderer renderer)
    {
        job.Finish();
        VehicleEffect effect = job.Owner;
        if (job.IsCancelled || !ReferenceEquals(effect.PendingBake, job)) return;
        effect.BakeMilliseconds = job.Milliseconds;
        if (job.Error is { } error)
        {
            Fail(effect, "Plasma mesh bake", error, renderer);
            return;
        }

        if (job.Mesh is null || job.Mesh.TriangleCount == 0 || job.Vertices is null)
        {
            Empty(effect, renderer);
            return;
        }

        _ready.Add(job);
    }

    /// <summary>Starts the upload of a finished bake. The effect keeps what it draws now, and the bake stays its
    /// pending one, until <see cref="AdoptUploads"/> finds the copy done.</summary>
    private void Upload(PlasmaBakeJob job, PlasmaRenderer renderer)
    {
        VehicleEffect effect = job.Owner;
        PlasmaGpuMesh? gpu = renderer.CreateMesh(job.Vertices, job.Mesh!.Indices, job.EmitterStart, job.EmitterCount, job.StreamerCount,
            job.StreamerSpacing);
        if (gpu is null)
        {
            effect.PendingBake = null;
            Retire(effect, renderer);
            effect.MeshState = PlasmaMeshState.Failed;
            effect.MeshError = renderer.LastError ?? "mesh upload failed";
            return;
        }

        _uploading.Add((job, gpu, _frame));
    }

    private static void Empty(VehicleEffect effect, PlasmaRenderer renderer)
    {
        Retire(effect, renderer);
        effect.PendingBake = null;
        effect.MeshState = PlasmaMeshState.Empty;
    }

    private static void Fail(VehicleEffect effect, string site, Exception error, PlasmaRenderer renderer)
    {
        Retire(effect, renderer);
        effect.PendingBake = null;
        effect.MeshState = PlasmaMeshState.Failed;
        effect.MeshError = error.Message;
        RuntimeLog.ReportOnce(site, error);
    }

    private static void Drop(VehicleEffect effect, PlasmaRenderer renderer)
    {
        effect.PendingBake?.Cancel();
        effect.PendingBake = null;
        Retire(effect, renderer);
        if (effect.MeshState is PlasmaMeshState.Ready or PlasmaMeshState.Baking) effect.MeshState = PlasmaMeshState.None;
    }

    private static void Retire(VehicleEffect effect, PlasmaRenderer renderer)
    {
        renderer.RetireMesh(effect.GpuMesh);
        effect.GpuMesh = null;
        effect.Mesh = null;
        effect.Exposure = null;
        effect.StreamerWalled = 0;
    }
}
