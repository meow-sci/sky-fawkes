using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SkyFawkes.Gpu;

namespace SkyFawkes.CoreChecks;

/// <summary>
/// Checks for src/Core/Gpu: the push-constant layout (DESIGN 2.2), shared-exponent radiance packing, tuning bits
/// and the push builders.
/// </summary>
public static class GpuChecks
{
    public static void Run(CheckRunner checks)
    {
        Layout(checks);
        Radiance(checks);
        Tune(checks);
        Builders(checks);
    }

    private static void Layout(CheckRunner checks)
    {
        checks.Group("gpu: push-constant layout");
        checks.Check(Unsafe.SizeOf<PlasmaPush>() == 128 && Marshal.SizeOf<PlasmaPush>() == 128 && PlasmaPush.ByteSize == 128, "PlasmaPush is 128 bytes");
        foreach ((string field, int offset) in new[]
                 {
                     (nameof(PlasmaPush.ModelToClip), 0), (nameof(PlasmaPush.CamPhase), 64), (nameof(PlasmaPush.FlowTrail), 80),
                     (nameof(PlasmaPush.Body), 96), (nameof(PlasmaPush.Shock), 112), (nameof(PlasmaPush.Wake), 116),
                     (nameof(PlasmaPush.Hull), 120), (nameof(PlasmaPush.Tune), 124),
                 })
        {
            checks.Check((int)Marshal.OffsetOf<PlasmaPush>(field) == offset, $"{field} at offset {offset}");
        }

        // Unmanaged layout equals the managed one (what the renderer uploads).
        var push = new PlasmaPush { Shock = 0x11111111u, Wake = 0x22222222u, Hull = 0x33333333u, Tune = 0x44444444u };
        push.Body = new Vector4(1, 2, 3, 4);
        Span<byte> bytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref push, 1));
        checks.Check(BitConverter.ToUInt32(bytes[112..]) == 0x11111111u && BitConverter.ToUInt32(bytes[124..]) == 0x44444444u &&
                     BitConverter.ToSingle(bytes[96..]) == 1f && BitConverter.ToSingle(bytes[108..]) == 4f, "bytes land at the documented offsets");
    }

    private static void Radiance(CheckRunner checks)
    {
        checks.Group("gpu: radiance packing");
        Vector3[] hues = [new(1f, 0.22f, 0.32f), new(0.2f, 0.45f, 1f), Vector3.One, new(0f, 0f, 1f), new(0.5f, 1f, 0f), new(1f, 0.001f, 0.6f)];
        bool roundTrip = true;
        float worst = 0f;
        for (double log = -3.0; log <= Math.Log10(6.0e4) + 1e-9; log += 0.05)
        {
            float magnitude = (float)Math.Pow(10.0, log);
            foreach (Vector3 hue in hues)
            {
                Vector3 input = hue * magnitude;
                Vector3 output = PlasmaPacking.UnpackRadiance(PlasmaPacking.PackRadiance(input));
                float peak = MathF.Max(input.X, MathF.Max(input.Y, input.Z));
                float error = MathF.Max(MathF.Abs(output.X - input.X), MathF.Max(MathF.Abs(output.Y - input.Y), MathF.Abs(output.Z - input.Z))) / peak;
                worst = MathF.Max(worst, error);
                roundTrip &= error <= 0.005f;
            }
        }

        checks.Check(roundTrip, $"round trip within 0.5 % of the peak channel for 1e-3..6e4 (worst {worst:P2})");
        checks.Check(PlasmaPacking.PackRadiance(Vector3.Zero) == 0u && PlasmaPacking.UnpackRadiance(0u) == Vector3.Zero, "zero packs to zero");
        Vector3 invalid = PlasmaPacking.UnpackRadiance(PlasmaPacking.PackRadiance(new Vector3(float.NaN, -1f, float.PositiveInfinity)));
        checks.Check(invalid == Vector3.Zero, "NaN, negative and infinite channels pack as 0");
        Vector3 mixed = PlasmaPacking.UnpackRadiance(PlasmaPacking.PackRadiance(new Vector3(2f, float.NaN, -3f)));
        checks.Check(MathF.Abs(mixed.X - 2f) < 0.01f && mixed.Y == 0f && mixed.Z == 0f, "invalid channels zeroed, valid ones kept");
        Vector3 huge = PlasmaPacking.UnpackRadiance(PlasmaPacking.PackRadiance(new Vector3(1e9f, 1f, 0f)));
        checks.Check(float.IsFinite(huge.X) && huge.X <= PlasmaPacking.MaxRadiance && huge.X > 0.99f * PlasmaPacking.MaxRadiance, "values above the maximum clamp to it");
        uint packed = PlasmaPacking.PackRadiance(new Vector3(1f, 0.5f, 0.25f));
        checks.Check(packed >> 27 is > 0 and <= 31 && (packed & 511u) >= 256u, "exponent in the top 5 bits, red mantissa normalised");

        // A draw is left out when a colour every term of it is multiplied by is black, so the test must agree with
        // what the shader unpacks: black exactly when all three channels are 0.
        bool blackAgrees = PlasmaPacking.IsBlack(0u) && PlasmaPacking.IsBlack(31u << 27) && !PlasmaPacking.IsBlack(1u) && !PlasmaPacking.IsBlack(1u << 26);
        for (double log = -9.0; log <= 5.0; log += 0.01)
        {
            foreach (Vector3 hue in hues)
            {
                uint word = PlasmaPacking.PackRadiance(hue * (float)Math.Pow(10.0, log));
                blackAgrees &= PlasmaPacking.IsBlack(word) == (PlasmaPacking.UnpackRadiance(word) == Vector3.Zero);
            }
        }

        checks.Check(blackAgrees, "IsBlack is true exactly for the words that unpack to (0, 0, 0), whatever their exponent");
    }

    private static void Tune(CheckRunner checks)
    {
        checks.Group("gpu: tuning bits");
        checks.Check(PlasmaPacking.PackTune(5, 0f, 0f, 0f, 0) == 5u, "layers in bits 0-3");
        checks.Check(PlasmaPacking.PackTune(2, 1f, 0f, 0f, 0) == (2u | (63u << 4)), "raggedness in bits 4-9");
        checks.Check(PlasmaPacking.PackTune(2, 0f, 1f, 0f, 0) == (2u | (63u << 10)), "contrast in bits 10-15");
        checks.Check(PlasmaPacking.PackTune(2, 0f, 0f, 1f, 0) == (2u | (255u << 16)), "share of the trail cut off in bits 16-23");
        checks.Check(PlasmaPacking.PackTune(2, 0f, 0f, 0.5f, 0) == (2u | (128u << 16)), "trail cut in steps of 1/255");
        checks.Check(PlasmaPacking.PackTune(2, 0f, 0f, 0f, 255) == (2u | (255u << 24)), "seed in bits 24-31");
        checks.Check(PlasmaPacking.PackTune(15, 1f, 1f, 1f, 255) == uint.MaxValue, "every bit of the word is in use");
        checks.Check((PlasmaPacking.PackTune(0, 0f, 0f, 0f, 0) & 15u) == 2u && (PlasmaPacking.PackTune(99, 0f, 0f, 0f, 0) & 15u) == 15u, "layers clamped to 2..15");
        checks.Check(PlasmaPacking.PackTune(4, float.NaN, -1f, float.PositiveInfinity, 256) == 4u, "invalid fields pack as 0, seed wraps");
        checks.Check(PlasmaPacking.PackTune(2, 0f, 0f, 7f, 0) == (2u | (255u << 16)) && PlasmaPacking.PackTune(2, 0f, 0f, -3f, 0) == 2u, "trail cut clamped to 0..1");

        bool roundTrip = true;
        for (int layers = 2; layers <= 15; layers++)
        {
            for (int k = 0; k <= 20; k++)
            {
                float r = k / 20f, c = 1f - k / 20f, cut = k / 20f;
                int seed = (k * 37 + layers) & 255;
                var tune = PlasmaPacking.UnpackTune(PlasmaPacking.PackTune(layers, r, c, cut, seed));
                roundTrip &= tune.Layers == layers && MathF.Abs(tune.Raggedness - r) <= 0.5f / 63f + 1e-6f &&
                             MathF.Abs(tune.Contrast - c) <= 0.5f / 63f + 1e-6f && MathF.Abs(tune.TrailCut - cut) <= 0.5f / 255f + 1e-6f && tune.Seed == seed;
            }
        }

        checks.Check(roundTrip, "PackTune / UnpackTune round trip");
    }

    private static void Builders(CheckRunner checks)
    {
        checks.Group("gpu: push builders");
        var frame = new PlasmaFrameParams
        {
            FlowDirection = new Vector3(0f, 3f, 4f),
            Phase = 17.25f,
            ReferenceRadius = 2.05f,
            FrontExtent = 1.2f,
            Standoff = 0.18f,
            WakeMajor = 2.05f,
            WakeMinor = 1.6f,
            WakeAngle = 0.4f,
            WakeStation = -0.7f,
            Gather = 0.8f,
            WakeSlopeMajor = 0.7f,
            WakeSlopeMinor = -0.25f,
            WakeRise = 4.1f,
            WakeLength = 41f,
            ShockRadiance = new Vector3(2.3f, 0.5f, 0.74f),
            WakeRadiance = new Vector3(2.7f, 1.2f, 0.9f),
            HullRadiance = new Vector3(1f, 0.21f, 0f),
            Raggedness = 0.45f,
            StreakContrast = 0.6f,
            TrailCut = 0.4f,
            Seed = 9,
            SparkRate = 0.35f,
            SparkCount = 64,
            StreamerLength = 12.5f,
            StreamerCount = 200,
        };
        Matrix4x4 matrix = Matrix4x4.CreateScale(2f) * Matrix4x4.CreateTranslation(1f, 2f, 3f);
        Vector3 camera = new(5f, 6f, 7f);

        PlasmaPush sheath = PlasmaPushBuilder.Sheath(frame, matrix, camera, 2f, 6);
        Vector3 flow = new(sheath.FlowTrail.X, sheath.FlowTrail.Y, sheath.FlowTrail.Z);
        checks.Check(Vector3.Distance(flow, new Vector3(0f, 0.6f, 0.8f)) < 1e-6f, "sheath flow direction normalised");
        checks.Check(sheath.FlowTrail.W == 0f, "sheath FlowTrail.W is 0: the sheath has no trail");
        checks.Check(sheath.Body == new Vector4(2.05f, 1.2f, 0.18f, 0f), "sheath Body: reference radius, front extent, standoff, 0");
        checks.Check(sheath.ModelToClip == matrix && sheath.CamPhase == new Vector4(camera, 17.25f), "matrix, camera and phase passed through");
        checks.Check(Near(PlasmaPacking.UnpackRadiance(sheath.Shock), frame.ShockRadiance * 2f) && Near(PlasmaPacking.UnpackRadiance(sheath.Wake), frame.WakeRadiance * 2f) &&
                     Near(PlasmaPacking.UnpackRadiance(sheath.Hull), frame.HullRadiance * 2f), "radiance scaled by the brightness factor");
        var sheathTune = PlasmaPacking.UnpackTune(sheath.Tune);
        checks.Check(sheathTune.Layers == 6 && sheathTune.Seed == 9 && MathF.Abs(sheathTune.TrailCut - 0.4f) < 1e-6f && MathF.Abs(sheathTune.Contrast - 0.6f) < 0.01f,
            "sheath tuning: layer count, seed, trail cut, contrast");

        PlasmaPush wake = PlasmaPushBuilder.Wake(frame, matrix, camera, 1f, 4);
        checks.Check(wake.FlowTrail.W == 41f, "wake FlowTrail.W is the wake length");
        checks.Check(wake.Body == new Vector4(2.05f, 1.6f, 0.4f, -0.7f), "wake Body: major, minor, angle, station");
        (float leaveMajor, float leaveMinor, float leaveRise) = PlasmaPacking.UnpackWakeLeave(wake.Hull);
        checks.Check(MathF.Abs(leaveMajor - 0.7f) < 0.005f && MathF.Abs(leaveMinor + 0.25f) < 0.005f && MathF.Abs(leaveRise - 2f) < 0.002f,
            $"wake: the hull colour's place carries where the wake leaves the body (slopes {leaveMajor:F4}, {leaveMinor:F4}, rise {leaveRise:F4} major radii)");
        checks.Check(PlasmaPacking.PackWakeLeave(0f, 0f, 0f) == (511u | (511u << 10)) && PlasmaPacking.UnpackWakeLeave(511u | (511u << 10)) == (0f, 0f, 0f),
            "wake leave: a level start packs to 511, 511, 0 and unpacks to exactly zero");
        checks.Check(PlasmaPacking.PackWakeLeave(float.NaN, float.PositiveInfinity, float.NaN) == (511u | (511u << 10)),
            "wake leave: values that are not finite pack as a level start");
        (float steep, float steepBack, float far) = PlasmaPacking.UnpackWakeLeave(PlasmaPacking.PackWakeLeave(9f, -9f, 99f));
        checks.Check(steep == PlasmaPacking.WakeSlopeMax && steepBack == -PlasmaPacking.WakeSlopeMax && far == PlasmaPacking.WakeRiseMax,
            $"wake leave: slopes clamp to +-{PlasmaPacking.WakeSlopeMax} and the rise to {PlasmaPacking.WakeRiseMax} ({steep}, {steepBack}, {far})");
        checks.Check(sheath.Hull == PlasmaPacking.PackRadiance(frame.HullRadiance * 2f), "sheath: the hull colour stays the hull colour");
        checks.Check(PlasmaPacking.UnpackTune(wake.Tune).Layers == 5, "wake encodes tubes + 1 in the layer bits");
        checks.Check(Near(PlasmaPacking.UnpackRadiance(wake.Shock), frame.ShockRadiance), "wake radiance unscaled at factor 1");

        PlasmaFrameParams degenerate = frame with { FlowDirection = Vector3.Zero, ReferenceRadius = 0f, Standoff = -1f, WakeMajor = 0f, WakeMinor = -2f, WakeLength = -5f };
        PlasmaPush s2 = PlasmaPushBuilder.Sheath(degenerate, matrix, camera, float.NaN, 6);
        PlasmaPush w2 = PlasmaPushBuilder.Wake(degenerate, matrix, camera, -1f, 3);
        checks.Check(s2.FlowTrail.X == 0f && s2.FlowTrail.Y == 0f && s2.FlowTrail.Z == 1f, "zero flow falls back to +Z");
        checks.Check(s2.FlowTrail.W == 0f && s2.Body.X == 1e-3f && s2.Body.Z == 0f, "negative standoff clamps, radius floored at 1 mm");
        checks.Check(w2.FlowTrail.W == 0f && w2.Body.X == 1e-3f && w2.Body.Y == 1e-3f, "wake lengths and axes clamp");
        checks.Check(s2.Shock == 0u && w2.Shock == 0u, "NaN or negative brightness factor gives no radiance");

        // Seen from the vehicle's own cabin the trail's length is carried as a negative number, and only that changes.
        PlasmaPush wakeInside = PlasmaPushBuilder.Wake(frame, matrix, camera, 1f, 4, fromInside: true);
        PlasmaPush streamersOutside = PlasmaPushBuilder.Streamers(frame, matrix, camera, 1f, 0.5f);
        PlasmaPush streamersInside = PlasmaPushBuilder.Streamers(frame, matrix, camera, 1f, 0.5f, fromInside: true);
        checks.Check(wakeInside.FlowTrail.W == -41f && (wakeInside with { FlowTrail = wake.FlowTrail }).Equals(wake),
            $"wake from inside: the length is negative ({wakeInside.FlowTrail.W}) and the rest as from outside");
        checks.Check(streamersOutside.FlowTrail.W > 0f && streamersInside.FlowTrail.W == -streamersOutside.FlowTrail.W
                     && (streamersInside with { FlowTrail = streamersOutside.FlowTrail }).Equals(streamersOutside),
            $"streamers from inside: the length is negative ({streamersInside.FlowTrail.W}) and the rest as from outside");
        checks.Check(PlasmaPushBuilder.Wake(degenerate, matrix, camera, 1f, 3, fromInside: true).FlowTrail.W == -PlasmaPushBuilder.LeastTrailFromInside
                     && PlasmaPushBuilder.TrailLength(0f, fromInside: true) < 0f && PlasmaPushBuilder.TrailLength(float.NaN, fromInside: false) == 0f
                     && PlasmaPushBuilder.TrailLength(float.NaN, fromInside: true) == -PlasmaPushBuilder.LeastTrailFromInside,
            "trail length from inside: still negative at length 0 or NaN, so the sign says so; NaN from outside is 0");

        PlasmaPush sparks = PlasmaPushBuilder.Sparks(frame, matrix, camera, 2f, 0.00125f);
        Vector3 sparkFlow = new(sparks.FlowTrail.X, sparks.FlowTrail.Y, sparks.FlowTrail.Z);
        checks.Check(Vector3.Distance(sparkFlow, new Vector3(0f, 0.6f, 0.8f)) < 1e-6f && sparks.FlowTrail.W == 1f,
            "sparks: flow direction normalised, FlowTrail.W is the spark-length setting (1)");
        checks.Check(BitConverter.UInt32BitsToSingle(sparks.Hull) == 1f, "sparks: the hull colour's place holds the spark-size setting (1) as a float");
        checks.Check(sparks.Body == new Vector4(2.05f, 0.00125f, 0.18f, 0.35f), "sparks Body: reference radius, pixel size, standoff, spark rate");
        checks.Check(sparks.ModelToClip == matrix && sparks.CamPhase == new Vector4(camera, 17.25f), "sparks: matrix, camera and phase passed through");
        checks.Check(Near(PlasmaPacking.UnpackRadiance(sparks.Shock), frame.ShockRadiance * 2f) && Near(PlasmaPacking.UnpackRadiance(sparks.Wake), frame.WakeRadiance * 2f),
            "sparks: radiance scaled by the brightness factor");
        checks.Check(PlasmaPacking.UnpackTune(sparks.Tune).Seed == 9, "sparks: the vehicle seed is in the tuning bits");
        checks.Check(PlasmaPushBuilder.SparkVertexCount == 18, "a spark instance is eighteen vertices (three quads)");
        PlasmaPush s3 = PlasmaPushBuilder.Sparks(degenerate with { SparkRate = 40f }, matrix, camera, 1f, float.NaN);
        PlasmaPush s4 = PlasmaPushBuilder.Sparks(frame with { SparkRate = float.NaN }, matrix, camera, 1f, -3f);
        PlasmaPush s5 = PlasmaPushBuilder.Sparks(frame with { SparkRate = -1f }, matrix, camera, 1f, 7f);
        PlasmaPush sMid = PlasmaPushBuilder.Sparks(frame with { SparkRate = 4f }, matrix, camera, 1f, 0.5f);
        checks.Check(s3.Body.W == 10f && s4.Body.W == 0f && s5.Body.W == 0f && sMid.Body.W == 4f,
            "spark rate passes through up to 10 (LookTuning.MaxSparkRate) and clamps outside 0..10, NaN gives 0");
        checks.Check(s3.Body.Y == 0f && s4.Body.Y == 0f && s5.Body.Y == 1f, "spark pixel size clamps to 0..1, NaN gives 0");
        checks.Check(s3.FlowTrail.W == 1f && s3.Body.X == 1e-3f && s3.Body.Z == 0f && s3.FlowTrail.Z == 1f,
            "sparks: negative lengths clamp, radius floored, zero flow falls back to +Z");

        // The advanced look: each multiplier reaches its own draws and no other.
        PlasmaFrameParams bright = frame with { TrailBrightness = 2.5f, ShockThickness = 1.5f, SparkBrightness = 3f, SparkLength = 4f, SparkSize = 0.5f };
        checks.Check(Near(PlasmaPacking.UnpackRadiance(PlasmaPushBuilder.Wake(bright, matrix, camera, 1f, 4).Wake), frame.WakeRadiance * 2.5f)
                     && Near(PlasmaPacking.UnpackRadiance(PlasmaPushBuilder.Streamers(bright, matrix, camera, 1f, 0.5f).Wake),
                         PlasmaPacking.UnpackRadiance(PlasmaPushBuilder.Streamers(frame, matrix, camera, 1f, 0.5f).Wake) * 2.5f),
            "trail brightness scales the wake column's and the streamers' radiance");
        checks.Check(PlasmaPushBuilder.Sparks(bright with { SparkBrightness = 1f }, matrix, camera, 1f, 0.5f).Wake == PlasmaPushBuilder.Sparks(frame, matrix, camera, 1f, 0.5f).Wake
                     && PlasmaPushBuilder.Sheath(bright, matrix, camera, 1f, 6).Shock == PlasmaPushBuilder.Sheath(frame, matrix, camera, 1f, 6).Shock,
            "trail brightness leaves the sparks and the sheath alone");
        checks.Check(PlasmaPacking.IsBlack(PlasmaPushBuilder.Wake(frame with { TrailBrightness = 0f }, matrix, camera, 1f, 4).Wake)
                     && PlasmaPacking.IsBlack(PlasmaPushBuilder.Streamers(frame with { TrailBrightness = 0f }, matrix, camera, 1f, 0.5f).Wake)
                     && !PlasmaPacking.IsBlack(PlasmaPushBuilder.Sparks(frame with { TrailBrightness = 0f }, matrix, camera, 1f, 0.5f).Wake),
            "trail brightness 0 blacks out the wake column and the streamers (their draws are left out), not the sparks");
        checks.Check(PlasmaPushBuilder.Sheath(bright, matrix, camera, 1f, 6).Body.Z == 0.18f * 1.5f && PlasmaPushBuilder.Sparks(bright, matrix, camera, 1f, 0.5f).Body.Z == 0.18f,
            "shock thickness scales the sheath's standoff; the sparks still start at the standoff itself");
        checks.Check(PlasmaPushBuilder.DrawnStandoff(frame with { ShockThickness = 0.1f }) == 0.09f
                     && PlasmaPushBuilder.DrawnStandoff(frame with { ShockThickness = 9f }) == 0.36f
                     && PlasmaPushBuilder.DrawnStandoff(frame with { ShockThickness = float.NaN }) == 0.18f,
            "shock thickness is held to 0.5..2 in the builder, and not finite it is 1");
        PlasmaPush brightSparks = PlasmaPushBuilder.Sparks(bright, matrix, camera, 2f, 0.5f);
        checks.Check(Near(PlasmaPacking.UnpackRadiance(brightSparks.Shock), frame.ShockRadiance * 6f) && Near(PlasmaPacking.UnpackRadiance(brightSparks.Wake), frame.WakeRadiance * 6f)
                     && brightSparks.FlowTrail.W == 4f && BitConverter.UInt32BitsToSingle(brightSparks.Hull) == 0.5f,
            "sparks: brightness scales their radiance, length and size go in FlowTrail.W and the hull colour's place");
        PlasmaPush wildSparks = PlasmaPushBuilder.Sparks(frame with { SparkLength = 25f, SparkSize = float.NaN, SparkBrightness = -3f }, matrix, camera, 1f, 0.5f);
        checks.Check(wildSparks.FlowTrail.W == 10f && BitConverter.UInt32BitsToSingle(wildSparks.Hull) == 1f && PlasmaPacking.IsBlack(wildSparks.Shock),
            "sparks: length and size held to 0..10 (not finite: 1), a negative brightness gives none");
        checks.Check(new PlasmaFrameParams().TrailBrightness == 1f && new PlasmaFrameParams().ShockThickness == 1f
                     && new PlasmaFrameParams().SparkBrightness == 1f && new PlasmaFrameParams().SparkLength == 1f && new PlasmaFrameParams().SparkSize == 1f,
            "a new frame's look multipliers are 1");

        PlasmaPush streamers = PlasmaPushBuilder.Streamers(frame, matrix, camera, 2f, 0.5f);
        Vector3 streamerFlow = new(streamers.FlowTrail.X, streamers.FlowTrail.Y, streamers.FlowTrail.Z);
        checks.Check(Vector3.Distance(streamerFlow, new Vector3(0f, 0.6f, 0.8f)) < 1e-6f && streamers.FlowTrail.W == 12.5f,
            "streamers: flow direction normalised, FlowTrail.W is the streamer length");
        checks.Check(streamers.Body == new Vector4(2.05f, 0.5f, 0.5f * PlasmaPushBuilder.StreamerLift, 0.8f),
            "streamers Body: wake major semi-axis, root half-width, root height, gather");
        checks.Check(streamers.ModelToClip == matrix && streamers.CamPhase == new Vector4(camera, 17.25f), "streamers: matrix, camera and phase passed through");
        float streamerAcross = MathF.Sqrt(2.05f * 1.6f);
        checks.Check(Near(PlasmaPacking.UnpackRadiance(streamers.Wake), frame.WakeRadiance * (2f * 0.5f / (PlasmaPushBuilder.StreamerWidthShare * streamerAcross))),
            "streamers: wake radiance scaled by the brightness factor and by the root half-width over its share of the wake's width");
        checks.Check(streamers.Hull == 0u && PlasmaPacking.UnpackTune(streamers.Tune).Seed == 9 && MathF.Abs(PlasmaPacking.UnpackTune(streamers.Tune).TrailCut - 0.4f) < 1e-6f,
            "streamers: no hull colour; seed and trail cut in the tuning bits");
        PlasmaPush thin = PlasmaPushBuilder.Streamers(frame, matrix, camera, 1f, 0.01f);
        PlasmaPush thick = PlasmaPushBuilder.Streamers(frame, matrix, camera, 1f, 50f);
        checks.Check(Near(PlasmaPacking.UnpackRadiance(thin.Wake), frame.WakeRadiance * PlasmaPushBuilder.StreamerThinnest)
                     && Near(PlasmaPacking.UnpackRadiance(thick.Wake), frame.WakeRadiance * PlasmaPushBuilder.StreamerThickest),
            $"streamers: the thickness factor stays within {PlasmaPushBuilder.StreamerThinnest} and {PlasmaPushBuilder.StreamerThickest}");
        PlasmaPush s6 = PlasmaPushBuilder.Streamers(degenerate with { StreamerLength = -4f, Gather = float.NaN }, matrix, camera, 1f, float.NaN);
        checks.Check(s6.FlowTrail.W == 0f && s6.Body.X == 1e-3f && s6.Body.Y == 1e-3f && s6.Body.W == 0f && s6.FlowTrail.Z == 1f,
            "streamers: negative length clamps, axis and width floored, NaN gather gives 0, zero flow falls back to +Z");
        checks.Check(PlasmaPushBuilder.StreamerVertexCount == 48, "a streamer instance is forty-eight vertices (eight quads)");

        // The wake lattice, indexed: the corner the shader's sfWakeVertex makes of vertex k without an index buffer
        // (PlasmaCore.glsl) must be the lattice point index k names, so the triangles are the same either way.
        int[] lattice = PlasmaPushBuilder.WakeLatticeIndices();
        bool sameCorners = lattice.Length == PlasmaPushBuilder.WakeVertexCount;
        var used = new bool[PlasmaPushBuilder.WakePointCount];
        for (int k = 0; sameCorners && k < lattice.Length; k++)
        {
            int quad = k / 6, corner = k - quad * 6;
            int ring = quad / PlasmaPushBuilder.WakeSegments, segment = quad - ring * PlasmaPushBuilder.WakeSegments;
            int du = corner is 1 or 4 or 5 ? 1 : 0, dv = corner is 2 or 3 or 5 ? 1 : 0;
            int line = (segment + du) % PlasmaPushBuilder.WakeSegments;
            int point = (ring + dv) * PlasmaPushBuilder.WakeSegments + line;
            sameCorners = lattice[k] == point && point < used.Length;
            if (sameCorners) used[point] = true;
        }

        checks.Check(sameCorners && Array.TrueForAll(used, u => u),
            $"wake lattice: {lattice.Length} indices name the corners sfWakeVertex generates, and use every one of the {used.Length} points");
        checks.Check(PlasmaPushBuilder.WakeVertexCount == 9216 && PlasmaPushBuilder.WakePointCount == 1568,
            "wake lattice: 32 streamlines by 48 quads is 9216 corners over 1568 points");

        // A hull still glowing after the plasma has gone: the gas colours are black, and the draws that only add
        // multiples of them are left out (PlasmaRenderer.Record).
        PlasmaFrameParams afterglow = frame with { ShockRadiance = Vector3.Zero, WakeRadiance = Vector3.Zero };
        checks.Check(PlasmaPacking.IsBlack(PlasmaPushBuilder.Sheath(afterglow, matrix, camera, 1f, 6).Shock)
                     && PlasmaPacking.IsBlack(PlasmaPushBuilder.Wake(afterglow, matrix, camera, 1f, 4).Wake)
                     && PlasmaPacking.IsBlack(PlasmaPushBuilder.Streamers(afterglow, matrix, camera, 1f, 0.5f).Wake)
                     && !PlasmaPacking.IsBlack(PlasmaPushBuilder.Sheath(afterglow, matrix, camera, 1f, 6).Hull)
                     && !PlasmaPacking.IsBlack(sheath.Shock) && !PlasmaPacking.IsBlack(wake.Wake) && !PlasmaPacking.IsBlack(streamers.Wake),
            "without plasma the shock and wake colours of every draw are black and the hull's is not; with it none is");
    }

    private static bool Near(Vector3 actual, Vector3 expected)
    {
        float peak = MathF.Max(expected.X, MathF.Max(expected.Y, expected.Z));
        return Vector3.Distance(actual, expected) <= 0.005f * peak + 1e-6f;
    }
}
