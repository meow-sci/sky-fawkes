using System.Diagnostics;
using System.Numerics;
using SkyFawkes.Geometry;

namespace SkyFawkes.Runtime;

/// <summary>
/// One background bake: <see cref="PlasmaMeshBuilder.Build(ReadOnlySpan{Vector3}, ReadOnlySpan{int}, ReadOnlySpan{int}, PlasmaMeshOptions?)"/>,
/// <see cref="FlowExposureBaker.Bake"/>, <see cref="PlasmaVertexPacker.Pack"/>, <see cref="SparkEmitters.Select"/> and
/// <see cref="StreamerRoots.Append(PlasmaVertex[], ReadOnlySpan{int}, PlasmaMeshData, out int, out int, out float, out int)"/>
/// on plain arrays copied on the main thread. The worker touches no game object. Exceptions are captured into
/// <see cref="Error"/>, never rethrown.
/// </summary>
internal sealed class PlasmaBakeJob
{
    private readonly Vector3[] _positions;
    private readonly int[] _solidIndices;
    private readonly int[] _sheetIndices;
    private readonly PlasmaMeshOptions _options;
    private readonly int _resolution;
    private readonly CancellationTokenSource _cancellation = new();
    private bool _completed;
    private bool _started;
    private bool _finished;

    internal PlasmaBakeJob(VehicleEffect owner, Vector3[] positions, int[] solidIndices, int[] sheetIndices,
        PlasmaMeshOptions options, int resolution)
    {
        Owner = owner;
        _positions = positions;
        _solidIndices = solidIndices;
        _sheetIndices = sheetIndices;
        _options = options;
        _resolution = resolution;
    }

    internal VehicleEffect Owner { get; }

    internal bool Started => _started;

    /// <summary>True once the worker has stopped (finished, failed or cancelled).</summary>
    internal bool IsCompleted => Volatile.Read(ref _completed);

    internal bool IsCancelled => _cancellation.IsCancellationRequested;

    // Results, valid once IsCompleted is true.
    internal PlasmaMeshData? Mesh { get; private set; }
    internal FlowExposure? Exposure { get; private set; }
    internal PlasmaVertex[]? Vertices { get; private set; }

    /// <summary>Index of the first spark emitter in <see cref="Vertices"/>: the mesh's vertex count.</summary>
    internal int EmitterStart { get; private set; }

    /// <summary>Spark emitters appended after the mesh's own vertices in <see cref="Vertices"/>.</summary>
    internal int EmitterCount { get; private set; }

    /// <summary>Streamer roots appended after the spark emitters, and their mean spacing on the hull (m).</summary>
    internal int StreamerCount { get; private set; }

    internal float StreamerSpacing { get; private set; }

    /// <summary>How many of the roots lie on a wall the hull carries on beside (<see cref="StreamerRoots"/>).</summary>
    internal int StreamerWalled { get; private set; }

    internal Exception? Error { get; private set; }
    internal double Milliseconds { get; private set; }

    /// <summary>Starts the worker (main thread).</summary>
    internal void Start()
    {
        if (_started) return;
        _started = true;
        Task.Run(Run);
    }

    /// <summary>Asks a queued or running bake to stop; its result will be discarded (main thread).</summary>
    internal void Cancel()
    {
        if (_finished) return;
        _cancellation.Cancel();
    }

    /// <summary>Releases the cancellation source once the worker has stopped (main thread).</summary>
    internal void Finish()
    {
        if (_finished) return;
        _finished = true;
        _cancellation.Dispose();
    }

    private void Run()
    {
        long start = Stopwatch.GetTimestamp();
        try
        {
            CancellationToken token = _cancellation.Token;
            token.ThrowIfCancellationRequested();
            PlasmaMeshData mesh = PlasmaMeshBuilder.Build(_positions, _solidIndices, _sheetIndices, _options);
            token.ThrowIfCancellationRequested();
            if (mesh.TriangleCount == 0)
            {
                Mesh = mesh;
                return;
            }

            FlowExposure exposure = FlowExposureBaker.Bake(mesh, _resolution, token);
            token.ThrowIfCancellationRequested();
            PlasmaVertex[] packed = PlasmaVertexPacker.Pack(mesh, exposure);
            int[] emitters = SparkEmitters.Select(packed, mesh);
            Vertices = StreamerRoots.Append(packed, emitters, mesh, out _, out int streamerCount, out float streamerSpacing, out int walled);
            EmitterStart = packed.Length;
            EmitterCount = emitters.Length;
            StreamerCount = streamerCount;
            StreamerSpacing = streamerSpacing;
            StreamerWalled = walled;
            Exposure = exposure;
            Mesh = mesh;
        }
        catch (OperationCanceledException)
        {
            // Superseded or abandoned: the result is discarded.
        }
        catch (Exception error)
        {
            Error = error;
        }
        finally
        {
            Milliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Volatile.Write(ref _completed, true);
        }
    }
}
