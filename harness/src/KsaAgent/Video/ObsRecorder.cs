using System.Diagnostics;
using System.Text.Json.Nodes;
using KsaAgent.Commands;
using KsaAgent.Common;

namespace KsaAgent.Video;

/// <summary>
/// The steps of a recording, each a few obs-websocket requests: switching to the harness's own profile and scene
/// collection and back, the output settings, the one capture source, the canvas, and starting and stopping the
/// record output. Nothing here touches a profile or scene collection other than the harness's own, except switching
/// to and from them.
/// </summary>
internal sealed class ObsRecorder(ObsClient obs, ProgressLog log)
{
    /// <summary>The harness's own profile and scene collection; created through the WebSocket when missing.</summary>
    public const string ProfileName = "ksa-agent";

    public const string CollectionName = "ksa-agent";

    /// <summary>The one input of the harness's scene collection when it records the game.</summary>
    public const string InputName = "ksa-agent game window";

    /// <summary>File names OBS gives recordings in the harness's profile.</summary>
    public const string FilenameFormat = "ksa-agent-%CCYY%MM%DD-%hh%mm%ss";

    private static readonly TimeSpan SwitchTimeout = TimeSpan.FromSeconds(60);

    public string CurrentProfile() => (string?)obs.Request("GetProfileList")["currentProfileName"] ?? string.Empty;

    public string CurrentCollection() => (string?)obs.Request("GetSceneCollectionList")["currentSceneCollectionName"] ?? string.Empty;

    /// <summary>Fails with <see cref="ErrorCodes.ObsBusy"/> when OBS records, streams, buffers replays or runs its virtual camera.</summary>
    public void RequireIdle()
    {
        var busy = new List<string>();
        foreach ((string request, string what) in new[]
        {
            ("GetRecordStatus", "recording"),
            ("GetStreamStatus", "streaming"),
            ("GetReplayBufferStatus", "running its replay buffer"),
            ("GetVirtualCamStatus", "running its virtual camera"),
        })
        {
            // An output that does not exist in this OBS (no replay buffer configured) answers with an error: not busy.
            ObsReply reply = obs.Send(request);
            if (reply.Ok && (bool?)reply.Data["outputActive"] == true)
            {
                busy.Add(what);
            }
        }

        if (busy.Count > 0)
        {
            throw new AgentException(ErrorCodes.ObsBusy,
                $"OBS is {string.Join(" and ", busy)}, so it is in use and the harness leaves it alone (switching its profile or scene collection would change what it outputs). " +
                "Record when it is idle.");
        }
    }

    /// <summary>Makes <paramref name="name"/> the current profile, creating it when missing, and waits until OBS has switched.</summary>
    public bool UseProfile(string name, bool create)
    {
        JsonObject list = obs.Request("GetProfileList");
        if ((string?)list["currentProfileName"] == name)
        {
            return false;
        }

        bool exists = (list["profiles"] as JsonArray ?? []).Any(p => (string?)p == name);
        if (!exists && !create)
        {
            throw new AgentException(ErrorCodes.ObsRequestFailed, $"OBS has no profile \"{name}\" to switch to.");
        }

        log.Info(exists ? $"switching OBS to profile '{name}'" : $"creating OBS profile '{name}'");
        obs.Request(exists ? "SetCurrentProfile" : "CreateProfile", new JsonObject { ["profileName"] = name }, SwitchTimeout);
        WaitUntil(() => CurrentProfile() == name, $"the profile \"{name}\"");
        return true;
    }

    /// <summary>Makes <paramref name="name"/> the current scene collection, creating it when missing, and waits until OBS has switched.</summary>
    public bool UseCollection(string name, bool create)
    {
        JsonObject list = obs.Request("GetSceneCollectionList");
        if ((string?)list["currentSceneCollectionName"] == name)
        {
            return false;
        }

        bool exists = (list["sceneCollections"] as JsonArray ?? []).Any(c => (string?)c == name);
        if (!exists && !create)
        {
            throw new AgentException(ErrorCodes.ObsRequestFailed, $"OBS has no scene collection \"{name}\" to switch to.");
        }

        log.Info(exists ? $"switching OBS to scene collection '{name}'" : $"creating OBS scene collection '{name}'");
        obs.Request(exists ? "SetCurrentSceneCollection" : "CreateSceneCollection", new JsonObject { ["sceneCollectionName"] = name }, SwitchTimeout);
        WaitUntil(() => CurrentCollection() == name, $"the scene collection \"{name}\"");
        return true;
    }

    /// <summary>
    /// Switches back to a profile and scene collection, when they still exist; returns what was done. The profile
    /// goes first: the user's scene collection is then loaded under the user's own canvas, as when the user opens
    /// OBS (switching the canvas with a collection loaded makes OBS rewrite where that collection's sources sit).
    /// Starting does it the other way round, for the same reason.
    /// </summary>
    public JsonObject Restore(string? profile, string? collection)
    {
        var report = new JsonObject();
        if (profile is not null)
        {
            bool exists = (obs.Request("GetProfileList")["profiles"] as JsonArray ?? []).Any(p => (string?)p == profile);
            report["profile"] = exists ? profile : null;
            if (exists)
            {
                UseProfile(profile, create: false);
            }
            else
            {
                report["profileNote"] = $"the profile \"{profile}\" no longer exists";
            }
        }

        if (collection is not null)
        {
            bool exists = (obs.Request("GetSceneCollectionList")["sceneCollections"] as JsonArray ?? []).Any(c => (string?)c == collection);
            report["sceneCollection"] = exists ? collection : null;
            if (exists)
            {
                UseCollection(collection, create: false);
            }
            else
            {
                report["sceneCollectionNote"] = $"the scene collection \"{collection}\" no longer exists";
            }
        }

        return report;
    }

    /// <summary>
    /// The profile's recording settings: simple output mode, high quality, the encoder, the container, file names.
    /// </summary>
    /// <returns>
    /// True when a setting changed that OBS reads only when it loads a profile (output mode, quality, encoder,
    /// replay buffer): then <see cref="ReloadProfile"/> must follow before recording.
    /// </returns>
    public bool ApplyOutputSettings(string container, string encoder)
    {
        (string Category, string Name, string Value, bool ReadAtLoad)[] wanted =
        [
            ("Output", "Mode", "Simple", true),
            ("SimpleOutput", "RecQuality", "HQ", true),
            ("SimpleOutput", "RecEncoder", encoder, true),
            ("SimpleOutput", "RecRB", "false", true),
            ("SimpleOutput", "RecFormat2", container, false),
            ("SimpleOutput", "FileNameWithoutSpace", "true", false),
            ("Output", "FilenameFormatting", FilenameFormat, false),
            ("Output", "OverwriteIfExists", "false", false),
        ];
        bool reload = false;
        foreach ((string category, string name, string value, bool readAtLoad) in wanted)
        {
            JsonObject current = obs.Request("GetProfileParameter", new JsonObject { ["parameterCategory"] = category, ["parameterName"] = name });
            string? effective = (string?)current["parameterValue"] ?? (string?)current["defaultParameterValue"];
            if (string.Equals(effective, value, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            obs.Request("SetProfileParameter", new JsonObject { ["parameterCategory"] = category, ["parameterName"] = name, ["parameterValue"] = value });
            reload |= readAtLoad;
        }

        return reload;
    }

    /// <summary>Loads the harness's profile again (by way of another one), so OBS builds its outputs from the settings just written.</summary>
    public bool ReloadProfile(string? other)
    {
        if (string.IsNullOrEmpty(other) || other == ProfileName)
        {
            return false;
        }

        log.Info("reloading the profile so OBS applies its new output settings");
        UseProfile(other, create: false);
        UseProfile(ProfileName, create: false);
        return true;
    }

    public string ProgramScene()
    {
        JsonObject scene = obs.Request("GetCurrentProgramScene");
        return (string?)scene["sceneName"] ?? (string?)scene["currentProgramSceneName"]
            ?? throw new AgentException(ErrorCodes.ObsRequestFailed, "OBS did not name its current scene.");
    }

    public List<string> InputKinds() =>
        [.. (obs.Request("GetInputKindList", new JsonObject { ["unversioned"] = false })["inputKinds"] as JsonArray ?? []).Select(k => (string?)k).OfType<string>()];

    /// <summary>
    /// Removes every input of the current (the harness's own) scene collection except <paramref name="keep"/>, and
    /// every item of the scene that is not it. Returns the names removed.
    /// </summary>
    public List<string> Clean(string scene, string? keep, string? keepKind)
    {
        var removed = new List<string>();
        foreach (JsonNode? input in obs.Request("GetInputList")["inputs"] as JsonArray ?? [])
        {
            string? name = (string?)input?["inputName"];
            if (name is null || (name == keep && (keepKind is null || (string?)input?["inputKind"] == keepKind)))
            {
                continue;
            }

            obs.Request("RemoveInput", new JsonObject { ["inputName"] = name });
            removed.Add(name);
        }

        foreach ((string _, JsonNode? value) in obs.Request("GetSpecialInputs"))
        {
            if ((string?)value is { Length: > 0 } special && !removed.Contains(special))
            {
                ObsReply reply = obs.Send("RemoveInput", new JsonObject { ["inputName"] = special });
                if (reply.Ok)
                {
                    removed.Add(special);
                }
            }
        }

        foreach (JsonNode? item in obs.Request("GetSceneItemList", new JsonObject { ["sceneName"] = scene })["sceneItems"] as JsonArray ?? [])
        {
            if ((string?)item?["sourceName"] != keep && (int?)item?["sceneItemId"] is int id)
            {
                obs.Request("RemoveSceneItem", new JsonObject { ["sceneName"] = scene, ["sceneItemId"] = id });
                removed.Add((string?)item?["sourceName"] ?? $"item {id}");
            }
        }

        return removed;
    }

    /// <summary>
    /// Checks, through OBS's own lists, that the scene collection holds no input but <paramref name="allowed"/>: in
    /// particular no audio device (desktop audio, microphone) and no camera.
    /// </summary>
    public JsonObject VerifyInputs(string? allowed)
    {
        List<JsonObject> inputs = [.. (obs.Request("GetInputList")["inputs"] as JsonArray ?? []).OfType<JsonObject>()];
        JsonObject special = obs.Request("GetSpecialInputs");
        string[] extra = [.. inputs.Select(i => (string?)i["inputName"] ?? "?").Where(n => n != allowed)];
        string[] audio = [.. special.Where(p => (string?)p.Value is { Length: > 0 }).Select(p => $"{p.Key}: {(string?)p.Value}")];
        if (extra.Length > 0 || audio.Length > 0)
        {
            throw new AgentException(ErrorCodes.ObsRequestFailed,
                $"The harness's scene collection still holds inputs it did not ask for ({string.Join(", ", extra.Concat(audio))}); nothing is recorded with them.");
        }

        return new JsonObject
        {
            ["inputs"] = JsonText.Strings(inputs.Select(i => $"{(string?)i["inputName"]} ({(string?)i["inputKind"]})")),
            ["audioInputs"] = 0,
        };
    }

    /// <summary>The capture input, created (or reset) with the kind's settings and placed in the scene.</summary>
    public int EnsureCaptureInput(string scene, CaptureKind kind, string kindId)
    {
        JsonObject? existing = (obs.Request("GetInputList")["inputs"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(i => (string?)i["inputName"] == InputName);
        if (existing is not null && (string?)existing["inputKind"] != kindId)
        {
            obs.Request("RemoveInput", new JsonObject { ["inputName"] = InputName });
            existing = null;
        }

        if (existing is null)
        {
            JsonObject created = obs.Request("CreateInput", new JsonObject
            {
                ["sceneName"] = scene,
                ["inputName"] = InputName,
                ["inputKind"] = kindId,
                ["inputSettings"] = kind.CreateSettings(),
                ["sceneItemEnabled"] = true,
            });
            return (int?)created["sceneItemId"] ?? SceneItemId(scene);
        }

        obs.Request("SetInputSettings", new JsonObject { ["inputName"] = InputName, ["inputSettings"] = kind.CreateSettings(), ["overlay"] = false });
        ObsReply item = obs.Send("GetSceneItemId", new JsonObject { ["sceneName"] = scene, ["sourceName"] = InputName });
        if (item.Ok && (int?)item.Data["sceneItemId"] is int id)
        {
            obs.Request("SetSceneItemEnabled", new JsonObject { ["sceneName"] = scene, ["sceneItemId"] = id, ["sceneItemEnabled"] = true });
            return id;
        }

        JsonObject added = obs.Request("CreateSceneItem", new JsonObject { ["sceneName"] = scene, ["sourceName"] = InputName, ["sceneItemEnabled"] = true });
        return (int?)added["sceneItemId"] ?? SceneItemId(scene);
    }

    /// <summary>The windows the capture input offers: <c>itemName</c> and <c>itemValue</c> of its window list.</summary>
    public List<(string Name, JsonNode? Value)> WindowItems(CaptureKind kind)
    {
        JsonObject reply = obs.Request("GetInputPropertiesListPropertyItems", new JsonObject { ["inputName"] = InputName, ["propertyName"] = kind.WindowProperty });
        return [.. (reply["propertyItems"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(i => (bool?)i["itemEnabled"] != false)
            .Select(i => ((string?)i["itemName"] ?? string.Empty, i["itemValue"]?.DeepClone()))];
    }

    public void PointAt(CaptureKind kind, WindowCandidate window) =>
        obs.Request("SetInputSettings", new JsonObject { ["inputName"] = InputName, ["inputSettings"] = kind.WindowSettings(window), ["overlay"] = false });

    public int SceneItemId(string scene) =>
        (int?)obs.Request("GetSceneItemId", new JsonObject { ["sceneName"] = scene, ["sourceName"] = InputName })["sceneItemId"]
        ?? throw new AgentException(ErrorCodes.ObsRequestFailed, $"OBS did not give the scene item id of {InputName}.");

    /// <summary>The source's own size once its first picture has arrived; null when none arrived in time.</summary>
    public (int Width, int Height)? WaitForSourceSize(string scene, int itemId, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            JsonObject transform = obs.Request("GetSceneItemTransform", new JsonObject { ["sceneName"] = scene, ["sceneItemId"] = itemId })["sceneItemTransform"] as JsonObject ?? [];
            int width = (int)Math.Round((double?)transform["sourceWidth"] ?? 0);
            int height = (int)Math.Round((double?)transform["sourceHeight"] ?? 0);
            if (width > 0 && height > 0)
            {
                return (width, height);
            }

            if (clock.Elapsed > timeout)
            {
                return null;
            }

            Thread.Sleep(200);
        }
    }

    /// <summary>Crops the source and fits what is left to the canvas, from its top left corner.</summary>
    public void Fit(string scene, int itemId, int width, int height, int cropTop, int cropLeft, int cropRight, int cropBottom) =>
        obs.Request("SetSceneItemTransform", new JsonObject
        {
            ["sceneName"] = scene,
            ["sceneItemId"] = itemId,
            ["sceneItemTransform"] = new JsonObject
            {
                ["positionX"] = 0,
                ["positionY"] = 0,
                ["rotation"] = 0,
                ["alignment"] = 5,
                ["cropTop"] = cropTop,
                ["cropLeft"] = cropLeft,
                ["cropRight"] = cropRight,
                ["cropBottom"] = cropBottom,
                ["boundsType"] = "OBS_BOUNDS_SCALE_INNER",
                ["boundsAlignment"] = 0,
                ["boundsWidth"] = width,
                ["boundsHeight"] = height,
            },
        });

    /// <summary>Canvas and output size and the frame rate; refused by OBS while an output runs.</summary>
    public void SetVideo(int width, int height, int fps)
    {
        obs.Request("SetVideoSettings", new JsonObject
        {
            ["fpsNumerator"] = fps,
            ["fpsDenominator"] = 1,
            ["baseWidth"] = width,
            ["baseHeight"] = height,
            ["outputWidth"] = width,
            ["outputHeight"] = height,
        });
        JsonObject video = obs.Request("GetVideoSettings");
        if ((int?)video["baseWidth"] != width || (int?)video["baseHeight"] != height || (int?)video["outputWidth"] != width ||
            (int?)video["outputHeight"] != height || (int?)video["fpsNumerator"] != fps || (int?)video["fpsDenominator"] != 1)
        {
            throw new AgentException(ErrorCodes.ObsRequestFailed,
                $"OBS did not take the video settings {width}x{height} at {fps} fps (it reports {JsonText.ToCompact(video)}).");
        }
    }

    public void SetRecordDirectory(string directory) =>
        obs.Request("SetRecordDirectory", new JsonObject { ["recordDirectory"] = directory });

    /// <summary>Starts the record output and waits until OBS reports it running.</summary>
    public void StartRecording(TimeSpan timeout)
    {
        int mark = obs.EventMark();
        obs.Request("StartRecord");
        var clock = Stopwatch.StartNew();
        while (true)
        {
            if (obs.WaitForEvent("RecordStateChanged", mark, TimeSpan.FromMilliseconds(250), e => (string?)e["outputState"] == "OBS_WEBSOCKET_OUTPUT_STARTED") is not null
                || (bool?)obs.Request("GetRecordStatus")["outputActive"] == true)
            {
                return;
            }

            if (obs.WaitForEvent("RecordStateChanged", mark, TimeSpan.Zero, e => (string?)e["outputState"] == "OBS_WEBSOCKET_OUTPUT_STOPPED") is not null)
            {
                throw new AgentException(ErrorCodes.ObsRequestFailed, "OBS started the recording and stopped it again at once; its log (Help > Log Files) says why (often the encoder).");
            }

            if (clock.Elapsed > timeout)
            {
                throw new AgentException(ErrorCodes.Timeout, $"OBS accepted StartRecord but was not recording after {timeout.TotalSeconds:0} s.");
            }
        }
    }

    /// <summary>
    /// Stops the record output and waits until OBS reports it stopped, which is after its muxer has finished the
    /// file. Returns the file's path as OBS reports it.
    /// </summary>
    public string? StopRecording(TimeSpan timeout)
    {
        int mark = obs.EventMark();
        ObsReply reply = obs.Send("StopRecord");
        if (!reply.Ok && reply.Code != ObsProtocol.StatusOutputNotRunning)
        {
            throw reply.ToError();
        }

        string? path = (string?)reply.Data["outputPath"];
        var clock = Stopwatch.StartNew();
        while (true)
        {
            JsonObject? stopped = obs.WaitForEvent("RecordStateChanged", mark, TimeSpan.FromMilliseconds(250), e => (string?)e["outputState"] == "OBS_WEBSOCKET_OUTPUT_STOPPED");
            if (stopped is not null)
            {
                return (string?)stopped["outputPath"] ?? path;
            }

            if ((bool?)obs.Request("GetRecordStatus")["outputActive"] != true)
            {
                return path;
            }

            if (clock.Elapsed > timeout)
            {
                throw new AgentException(ErrorCodes.Timeout, $"OBS was asked to stop recording but still records after {timeout.TotalSeconds:0} s.");
            }
        }
    }

    private void WaitUntil(Func<bool> done, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            if (clock.Elapsed > SwitchTimeout)
            {
                throw new AgentException(ErrorCodes.Timeout,
                    $"OBS did not finish switching to {what} within {SwitchTimeout.TotalSeconds:0} s. A dialog in OBS may be waiting for an answer.");
            }

            Thread.Sleep(200);
        }
    }
}
