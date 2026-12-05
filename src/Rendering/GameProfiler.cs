using System.Runtime.CompilerServices;
using Brutal.VulkanApi;
using KSA;

namespace SkyFawkes.Rendering;

/// <summary>
/// The mod's rows in the game's own profiler (View &gt; Profiler): the main-thread time of the three hooks that run
/// every frame, and the GPU time of the plasma draws. The game records zones only while that window is open, and so
/// does the mod: with the window closed a hook reads one flag of the game's profiler, which the game itself reads
/// many times a frame just before, and no tag of the mod's and nothing in the command buffer is touched.
/// </summary>
internal static class GameProfiler
{
    /// <summary>The frame hook (<c>Program.OnFrameEditor</c> postfix): sampling, physics, mesh upkeep. A top-level row
    /// of the main thread. Main-thread rows are named as the game names its own, type and step.</summary>
    internal const string FrameName = "SkyFawkes.Frame";

    /// <summary>The light hook (<c>Program.UpdateRenderingResources</c> prefix), under the game's
    /// <c>UpdateRenderingResources</c> row.</summary>
    internal const string LightsName = "SkyFawkes.Lights";

    /// <summary>The draw hook (<c>SuperMeshRenderSystem.RenderTranslucencyPass</c> postfix for every view, and
    /// <c>PartModelGlass.Shared.WriteCommandsColor</c> prefix for the main view from inside a vehicle): culling and
    /// recording, under the game's <c>RecordCommandBuffer</c> row.</summary>
    internal const string DrawName = "SkyFawkes.Draw";

    /// <summary>The plasma's draws on the GPU: from before the mod's barrier to after its pass, for every view that
    /// draws. A top-level row of the GPU, named in words as the game's GPU rows are.</summary>
    internal const string GpuName = "Sky Fawkes Plasma";

    private static ProfilerTag? _frame;
    private static ProfilerTag? _lights;
    private static ProfilerTag? _draw;
    private static ProfilerTag? _gpu;

    internal static ProfilerTag? FrameTag => _frame;

    internal static ProfilerTag? LightsTag => _lights;

    internal static ProfilerTag? DrawTag => _draw;

    internal static ProfilerTag? GpuTag => _gpu;

    /// <summary>True once the rows are registered with the game's profiler.</summary>
    internal static bool Registered => _gpu is not null;

    /// <summary>Why the rows are missing (registration failed, or the profiler refused a zone), or null.</summary>
    internal static string? Error { get; private set; }

    /// <summary>Registers the rows once (main thread, at load). On failure the mod runs without them.</summary>
    internal static void Register()
    {
        if (Registered) return;
        try
        {
            // GetOrRegisterTag hands back an existing tag of the same name rather than throwing as the constructor does.
            ProfilerTag frame = Profiler.GetOrRegisterTag(FrameName);
            ProfilerTag lights = Profiler.GetOrRegisterTag(LightsName);
            ProfilerTag draw = Profiler.GetOrRegisterTag(DrawName);
            ProfilerTag gpu = Profiler.GetOrRegisterTag(GpuName);
            (_frame, _lights, _draw, _gpu) = (frame, lights, draw, gpu);
            Error = null;
        }
        catch (Exception error)
        {
            Disable(error);
        }
    }

    /// <summary>Opens the frame hook's zone; returns whether one was opened, for <see cref="EndCpu"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool BeginFrame() => Profiler.MainThread.IsActive && BeginCpu(_frame);

    /// <summary>Opens the light hook's zone; see <see cref="BeginFrame"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool BeginLights() => Profiler.MainThread.IsActive && BeginCpu(_lights);

    /// <summary>Opens the draw hook's zone; see <see cref="BeginFrame"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool BeginDraw() => Profiler.MainThread.IsActive && BeginCpu(_draw);

    /// <summary>Closes a zone that a Begin method opened; call it in a <c>finally</c>, since the game's profiler
    /// throws at the end of its frame when a zone is left open.</summary>
    internal static void EndCpu(bool open)
    {
        if (!open) return;
        try
        {
            Profiler.MainThread.End();
        }
        catch (Exception error)
        {
            Disable(error);
        }
    }

    /// <summary>Opens the GPU zone in <paramref name="commands"/> (a timestamp) when the profiler records the GPU;
    /// returns whether <see cref="EndGpu"/> must close it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool BeginGpu(CommandBuffer commands) => Profiler.Gpu.IsActive && BeginGpuActive(commands);

    internal static void EndGpu(bool open, CommandBuffer commands)
    {
        if (!open) return;
        try
        {
            Profiler.Gpu.End(commands);
        }
        catch (Exception error)
        {
            Disable(error);
        }
    }

    private static bool BeginCpu(ProfilerTag? tag)
    {
        if (tag is null) return false;
        try
        {
            // A no-op, matched by a no-op End, when the profiler is paused or between frames.
            Profiler.MainThread.Begin(tag);
            return true;
        }
        catch (Exception error)
        {
            Disable(error);
            return false;
        }
    }

    private static bool BeginGpuActive(CommandBuffer commands)
    {
        ProfilerTag? tag = _gpu;
        if (tag is null) return false;
        try
        {
            Profiler.Gpu.Begin(tag, commands);
            return true;
        }
        catch (Exception error)
        {
            Disable(error);
            return false;
        }
    }

    private static void Disable(Exception error)
    {
        Error = error.Message;
        (_frame, _lights, _draw, _gpu) = (null, null, null, null);
    }

    /// <summary>What the profiler holds for <paramref name="tag"/>: the time of its zones in the last complete frame
    /// and on average over the complete frames it keeps (about 300), added up per frame, and the average of the whole
    /// frame on the same source, ms. Frames is 0 while the source has recorded nothing.</summary>
    internal static (double Last, double Average, double FrameAverage, int Frames) Read(IProfilerSource source, ProfilerTag? tag)
    {
        if (tag is null) return default;
        ProfilerFrame[] frames = source.Frames;
        int last = source.LastCompleteFrameIndex;
        if (frames.Length == 0 || last < 0) return default;

        // The main thread's current frame is still being written; the GPU's newest frame is complete.
        int skip = ReferenceEquals(source, Profiler.MainThread) ? source.CurrentFrameIndex : -1;
        double lastMs = 0.0, sum = 0.0, frameSum = 0.0;
        int count = 0;
        for (int f = 0; f < frames.Length; f++)
        {
            if (f == skip) continue;
            ReadOnlySpan<Sample> samples = frames[f].IsValid ? frames[f].AsSpan() : default;
            if (samples.Length == 0) continue;
            long ticks = 0;
            foreach (Sample sample in samples)
            {
                if (sample.IdIndex == tag.Index) ticks += sample.Ticks;
            }

            double ms = ProfilerWindowBase.TicksToMs(ticks);
            sum += ms;
            frameSum += ProfilerWindowBase.TicksToMs(samples[0].Ticks);
            count++;
            if (f == last) lastMs = ms;
        }

        return count == 0 ? default : (lastMs, sum / count, frameSum / count, count);
    }
}
