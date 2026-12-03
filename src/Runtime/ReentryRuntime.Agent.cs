using System.Text.Json.Nodes;
using FallingStar.Settings;
using KSA;

namespace FallingStar.Runtime;

/// <summary>The runtime's answers to <see cref="AgentCommands"/>. Main thread, like everything else here.</summary>
internal sealed partial class ReentryRuntime
{
    internal string AgentState()
    {
        var effects = new JsonArray();
        for (int i = 0; i < _effects.Count; i++)
        {
            VehicleEffect effect = _effects[i];
            effects.Add(new JsonObject
            {
                ["vehicle"] = effect.Vehicle.Id,
                ["wallTemperature"] = Number(effect.WallTemperature, 1),
                ["preview"] = effect.WasPreview,
                ["meshState"] = effect.MeshState.ToString(),
                ["meshVertices"] = effect.Mesh?.VertexCount ?? 0,
                ["meshTriangles"] = effect.Mesh?.TriangleCount ?? 0,
                ["bakeMilliseconds"] = Number(effect.BakeMilliseconds, 1),
                ["meshError"] = effect.MeshError,
                ["secondsSinceNeeded"] = Number(_realTime - effect.LastSeen, 2),
            });
        }

        ControlledDiagnostics d = _diagnostics;
        JsonObject? controlled = null;
        if (d.Valid)
        {
            controlled = new JsonObject
            {
                ["vehicle"] = Program.ControlledVehicle?.Id,
                ["preview"] = d.Preview,
                ["flight"] = d.Status.ToString(),
                ["airFromPhysics"] = d.FromPhysics,
                ["body"] = d.Body?.Id,
                ["mixture"] = d.MixtureId,
                ["gasSource"] = d.GasSource,
                ["gasFault"] = d.GasFault,
                ["altitude"] = Number(d.Altitude, 1),
                ["speed"] = Number(d.Speed, 2),
                ["mach"] = Number(d.Mach, 3),
                ["density"] = Number(d.Density, 12),
                // False: too slow and too cold for an effect, or no model for this atmosphere; the rest is then zero.
                ["evaluated"] = d.Evaluated,
                ["heatFlux"] = Number(d.HeatFlux, 1),
                ["shockTemperature"] = Number(d.ShockTemperature, 1),
                ["brightness"] = Number(d.Brightness, 6),
                ["wallTemperature"] = Number(d.WallTemperature, 1),
                ["standoff"] = Number(d.Standoff, 4),
                ["drawnStandoff"] = Number(d.DrawnStandoff, 4),
                ["noseRadius"] = Number(d.NoseRadius, 4),
                ["submitted"] = d.Submitted,
                ["wakeOnly"] = d.WakeOnly,
                ["meshState"] = d.MeshState.ToString(),
                ["meshVertices"] = d.MeshVertices,
                ["meshTriangles"] = d.MeshTriangles,
                ["bakeMilliseconds"] = Number(d.BakeMilliseconds, 1),
                ["meshError"] = d.MeshError,
            };
        }

        return new JsonObject
        {
            ["ready"] = _ready,
            ["fault"] = _fault,
            ["lastError"] = RuntimeLog.LastError,
            ["enabled"] = _settings.Enabled,
            ["inEditor"] = InEditor,
            // Values of the frame that was last drawn.
            ["drawsSubmitted"] = _submittedThisFrame,
            ["controlled"] = controlled,
            ["effects"] = effects,
            ["renderer"] = new JsonObject
            {
                ["failed"] = _renderer.Failed,
                ["lastError"] = _renderer.LastError,
                ["drawsLastFrame"] = _renderer.DrawsLastFrame,
                ["pipelines"] = _renderer.PipelineCount,
                ["shaderReloads"] = _renderer.ShaderReloads,
            },
            ["meshBakes"] = new JsonObject
            {
                ["waiting"] = _meshes.Waiting,
                ["running"] = _meshes.Running,
                ["awaitingUpload"] = _meshes.AwaitingUpload,
                ["uploaded"] = _meshes.Uploaded,
            },
            ["frameHookMilliseconds"] = _settings.DebugTimings
                ? new JsonObject
                {
                    ["last"] = Number(_timings.Last, 4),
                    ["average"] = Number(_timings.Average, 4),
                    ["peakLastSecond"] = Number(_timings.PeakLastSecond, 4),
                }
                : null,
        }.ToJsonString();
    }

    internal string AgentSettings(string? parameters)
    {
        if (!string.IsNullOrWhiteSpace(parameters) && JsonNode.Parse(parameters) is JsonObject changes)
        {
            // Read everything first, so a bad value changes nothing.
            FallingStarSettings next = _settings.Clone();
            if (changes["reset"] is { } reset && reset.GetValue<bool>()) next.ResetToDefaults();
            foreach ((string key, JsonNode? value) in changes)
            {
                if (value is null) continue;
                switch (key)
                {
                    case "reset": break;
                    case "enabled": next.Enabled = value.GetValue<bool>(); break;
                    case "intensity": next.Intensity = value.GetValue<float>(); break;
                    case "trailLength": next.TrailLength = value.GetValue<float>(); break;
                    case "hullGlow": next.HullGlow = value.GetValue<float>(); break;
                    case "quality": next.Quality = ParseEnum<PlasmaQuality>(key, value); break;
                    case "castLight": next.CastLight = value.GetValue<bool>(); break;
                    case "debugTimings": next.DebugTimings = value.GetValue<bool>(); break;
                    case "previewEnabled": next.PreviewEnabled = value.GetValue<bool>(); break;
                    case "previewSpeedKms": next.PreviewSpeedKms = value.GetValue<float>(); break;
                    case "previewDensity": next.PreviewDensity = value.GetValue<float>(); break;
                    case "previewFlow": next.PreviewFlow = ParseEnum<PreviewFlow>(key, value); break;
                    default: throw new ArgumentException($"falling-star has no setting '{key}'.");
                }
            }

            if (!next.Enabled) next.PreviewEnabled = false;
            next.Validate();
            _settings.CopyFrom(next);
        }

        return new JsonObject
        {
            ["enabled"] = _settings.Enabled,
            ["intensity"] = _settings.Intensity,
            ["trailLength"] = _settings.TrailLength,
            ["hullGlow"] = _settings.HullGlow,
            ["quality"] = _settings.Quality.ToString(),
            ["castLight"] = _settings.CastLight,
            ["debugTimings"] = _settings.DebugTimings,
            ["previewEnabled"] = _settings.PreviewEnabled,
            ["previewSpeedKms"] = _settings.PreviewSpeedKms,
            ["previewDensity"] = _settings.PreviewDensity,
            ["previewFlow"] = _settings.PreviewFlow.ToString(),
            ["file"] = _settingsPath,
        }.ToJsonString();
    }

    private static T ParseEnum<T>(string key, JsonNode value)
        where T : struct, Enum =>
        value.GetValueKind() == System.Text.Json.JsonValueKind.String
        && Enum.TryParse(value.GetValue<string>(), ignoreCase: true, out T parsed) && Enum.IsDefined(parsed)
            ? parsed
            : throw new ArgumentException($"'{key}' must be one of {string.Join(", ", Enum.GetNames<T>())}.");

    /// <summary>A rounded number, or null for NaN and infinities, which JSON cannot carry.</summary>
    private static JsonNode? Number(double value, int digits) =>
        double.IsFinite(value) ? JsonValue.Create(Math.Round(value, digits)) : null;
}
