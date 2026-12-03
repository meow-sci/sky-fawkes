using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using KsaAgent.Bridge;
using KsaAgent.Common;
using KsaAgent.Configuration;
using KsaAgent.Imaging;
using KsaAgent.Processes;
using KsaAgent.Video;

namespace KsaAgent.Commands;

/// <summary>What <c>video start</c> (and <c>video record</c>) records.</summary>
/// <param name="Out">Where <c>video stop</c> moves the file; its extension chooses the container (.mkv, .mp4, .mov).</param>
/// <param name="Empty">Record an empty scene instead of the game: a check of the OBS setup that needs no game.</param>
/// <param name="Size">The empty scene's size, "WIDTHxHEIGHT".</param>
internal sealed record VideoStartOptions(int Fps = 60, string? Out = null, bool Empty = false, string? Size = null);

/// <summary>The options of <c>video frames</c>.</summary>
internal sealed record VideoFramesOptions(string File, double At, string Out, int Count = 8, int Every = 1, string? Rect = null, int Columns = 0, int MaxWidth = ContactSheet.DefaultMaxWidth);

/// <summary>
/// The video commands: OBS Studio records the game's window through its WebSocket server, in a profile and scene
/// collection of the harness's own, and ffmpeg cuts labelled strips of frames out of the result. Agents cannot
/// watch a video, so the strips are what they read; the clip is for people.
/// </summary>
internal sealed partial class Agent
{
    public const int DefaultVideoFps = 60;

    /// <summary>The empty scene's size when none is given.</summary>
    public const string DefaultEmptySize = "1280x720";

    /// <summary>How long a freshly started OBS gets to open its WebSocket server.</summary>
    private static readonly TimeSpan ObsStartTimeout = TimeSpan.FromSeconds(90);

    /// <summary>
    /// What is in place for recording: OBS (where, which version, whether it runs), its WebSocket settings (never the
    /// password), ffmpeg and ffprobe. With <paramref name="enableWebSocket"/>, switches OBS's WebSocket server on in
    /// its configuration file, which is refused while OBS runs (it would write its own copy back when it quits).
    /// </summary>
    public JsonObject VideoSetup(bool enableWebSocket)
    {
        IVideoHost host = context.Video;
        ObsInstallation obs = host.Locate(Config.VideoObs);
        ObsProcess? running = obs.Installed ? host.FindRunning(obs) : null;
        ObsWebSocketConfig webSocket = ObsWebSocketConfig.Read(obs.WebSocketConfigFile);
        JsonObject? changed = null;
        if (enableWebSocket)
        {
            if (!obs.Installed)
            {
                throw ObsMissing(obs);
            }

            if (running is not null)
            {
                throw new AgentException(ErrorCodes.ObsRunning,
                    $"OBS is running (process {running.Pid}). The harness changes OBS's WebSocket setting only while OBS is not running, because OBS writes " +
                    "its own copy of the file back when it quits. Quit OBS and run this again, or switch the server on in OBS (Tools > WebSocket Server Settings).");
            }

            bool switched = ObsWebSocketConfig.Enable(obs.WebSocketConfigFile);
            webSocket = ObsWebSocketConfig.Read(obs.WebSocketConfigFile);
            changed = new JsonObject { ["file"] = obs.WebSocketConfigFile, ["server_enabled"] = switched ? "switched on" : "was already on" };
            Log.Info(switched ? $"switched OBS's WebSocket server on in {obs.WebSocketConfigFile}" : "OBS's WebSocket server was already on");
        }

        string? ffmpeg = host.FindTool("ffmpeg", Config.VideoFfmpeg);
        string? ffprobe = host.FindTool("ffprobe", Config.VideoFfmpeg);
        var problems = new List<string>();
        if (!obs.Installed)
        {
            problems.Add($"OBS Studio is not installed where the harness looks ({string.Join("; ", obs.Tried)}); install it, or set video.obs in {AgentConfig.LocalFileName}");
        }
        else if (!webSocket.Exists)
        {
            problems.Add("OBS has not written its WebSocket configuration yet: start OBS once and quit it");
        }
        else if (webSocket.Problem is not null)
        {
            problems.Add(webSocket.Problem);
        }
        else if (!webSocket.Enabled)
        {
            problems.Add(running is null
                ? "OBS's WebSocket server is off: 'ksa-agent video setup --enable-websocket' switches it on"
                : "OBS's WebSocket server is off: quit OBS, then 'ksa-agent video setup --enable-websocket'");
        }

        var warnings = new List<string>();
        if (webSocket.Exists && !webSocket.AuthRequired)
        {
            warnings.Add("OBS's WebSocket server accepts connections without a password; any program on this computer can drive OBS while it runs");
        }

        if (ffmpeg is null)
        {
            warnings.Add("ffmpeg was not found: 'video frames' needs it (recording does not)");
        }

        if (obs.Installed && running is null && SentinelLeft(obs) is { } sentinel)
        {
            warnings.Add(sentinel);
        }

        return new JsonObject
        {
            ["ok"] = true,
            ["ready"] = problems.Count == 0,
            ["obs"] = ObsJson(obs, running),
            ["websocket"] = webSocket.ToJson(),
            ["ffmpeg"] = new JsonObject { ["ffmpeg"] = ffmpeg, ["ffprobe"] = ffprobe },
            ["capture"] = new JsonObject
            {
                ["os"] = context.Os,
                ["sources"] = JsonText.Strings(CaptureSources.Table.Where(k => k.Os == context.Os).Select(k => $"{k.Kind}: {k.Description}")),
                ["window"] = Config.VideoWindow,
            },
            ["changed"] = changed,
            ["problems"] = JsonText.Strings(problems),
            ["warnings"] = JsonText.Strings(warnings),
        };
    }

    /// <summary>
    /// Starts recording: OBS is started when it is not running (hidden, and remembered as the harness's), the
    /// harness's profile and scene collection are made current (the user's are remembered and restored by
    /// <see cref="VideoStop"/>, or at once when a step fails), the scene is reduced to one source capturing the
    /// game's window fitted to a canvas of the game's picture size, and the record output is started.
    /// </summary>
    public JsonObject VideoStart(VideoStartOptions options)
    {
        if (options.Fps is < 1 or > 240)
        {
            throw new AgentException(ErrorCodes.Usage, "--fps must be a whole number from 1 to 240.");
        }

        string? outFile = options.Out is null ? null : context.Resolve(options.Out);
        string container = ContainerFor(outFile);
        (int Width, int Height)? emptySize = options.Empty ? ParseSize(options.Size ?? DefaultEmptySize) : null;
        if (!options.Empty && options.Size is not null)
        {
            throw new AgentException(ErrorCodes.Usage, "--size is for --empty; a recording of the game takes the size of the game's picture.");
        }

        IVideoHost host = context.Video;
        ObsInstallation obs = RequireObs();
        using InstanceLock gate = InstanceLock.Acquire(Layout.VideoLockFile, TimeSpan.FromSeconds(30));
        VideoSession session = LoadVideoSession(obs, out ObsProcess? running);
        if (session.Recording)
        {
            throw new AgentException(ErrorCodes.Recording,
                $"A recording started by ksa-agent is still running (since {JsonText.Timestamp(session.RecordingStartedUtc ?? DateTime.UtcNow)}). Stop it first: 'ksa-agent video stop'.");
        }

        ObsWebSocketConfig webSocket = RequireWebSocket(obs, running);
        GameTarget? game = options.Empty ? null : FindGameTarget();
        var clock = Stopwatch.StartNew();
        var warnings = new JsonArray();
        bool startedNow = false;
        if (running is null)
        {
            // What the user had last, so it can be restored; OBS itself then opens straight on the harness's
            // profile and scene collection (when they exist), so the user's sources never start.
            (string? lastProfile, string? lastCollection) = ObsLocator.CurrentSelection(ReadTextOrNull(obs.UserConfigFile), ReadTextOrNull(obs.GlobalConfigFile));
            if (session.PreviousProfile is null && lastProfile is not null && lastProfile != ObsRecorder.ProfileName)
            {
                session.PreviousProfile = lastProfile;
            }

            if (session.PreviousSceneCollection is null && lastCollection is not null && lastCollection != ObsRecorder.CollectionName)
            {
                session.PreviousSceneCollection = lastCollection;
            }

            running = StartObs(obs, session, webSocket, ObsRecorder.ProfileName, ObsRecorder.CollectionName);
            startedNow = true;
        }

        ObsProcess obsProcess = running;
        ObsClient? client = null;
        // An OBS started just now opened on the harness's profile and scene collection when they exist, so a failure
        // from here on has to switch it back as much as one after the explicit switch below.
        bool switched = startedNow;
        try
        {
            client = ConnectToObs(webSocket, obsProcess, startedNow);
            var recorder = new ObsRecorder(client, Log);
            JsonObject version = client.Request("GetVersion");
            recorder.RequireIdle();

            string profile = recorder.CurrentProfile();
            string collection = recorder.CurrentCollection();
            // A command that failed half-way may have left OBS on the harness's own; then what it remembered still counts.
            if (profile != ObsRecorder.ProfileName)
            {
                session.PreviousProfile = profile;
            }

            if (collection != ObsRecorder.CollectionName)
            {
                session.PreviousSceneCollection = collection;
            }

            if (session.PreviousProfile is null || session.PreviousSceneCollection is null)
            {
                warnings.Add("OBS was already on the harness's profile or scene collection and the one before is not known; it stays on the harness's after stop");
            }

            session.Save(Layout.VideoSessionFile);
            switched = true;
            // The scene collection first, under the user's own profile; see ObsRecorder.Restore.
            recorder.UseCollection(ObsRecorder.CollectionName, create: true);
            recorder.UseProfile(ObsRecorder.ProfileName, create: true);
            string encoder = context.Os == HostResolver.MacOs ? "apple_h264" : "x264";
            if (recorder.ApplyOutputSettings(container, encoder) && !recorder.ReloadProfile(session.PreviousProfile))
            {
                warnings.Add("the output settings were changed but the profile could not be reloaded; OBS applies them from its next start");
            }

            string scene = recorder.ProgramScene();
            JsonObject source;
            int width;
            int height;
            if (game is null)
            {
                (width, height) = emptySize!.Value;
                recorder.Clean(scene, keep: null, keepKind: null);
                recorder.SetVideo(width, height, options.Fps);
                source = new JsonObject { ["kind"] = "empty scene" };
            }
            else
            {
                (source, width, height) = CaptureGameWindow(recorder, scene, game, options.Fps, warnings);
            }

            JsonObject inputs = recorder.VerifyInputs(game is null ? null : ObsRecorder.InputName);
            if (recorder.CurrentProfile() != ObsRecorder.ProfileName || recorder.CurrentCollection() != ObsRecorder.CollectionName)
            {
                // Never record with the user's profile or scene collection, whatever happened above.
                throw new AgentException(ErrorCodes.ObsRequestFailed, "OBS is no longer on the harness's own profile and scene collection; nothing was recorded.");
            }

            Directory.CreateDirectory(Layout.VideoOutDir);
            recorder.SetRecordDirectory(Layout.VideoOutDir);
            recorder.StartRecording(TimeSpan.FromSeconds(20));
            session.Recording = true;
            session.RecordingStartedUtc = DateTime.UtcNow;
            session.Out = outFile;
            session.Directory = Layout.VideoOutDir;
            session.Source = game is null ? "empty" : "window";
            session.Fps = options.Fps;
            session.Width = width;
            session.Height = height;
            session.Save(Layout.VideoSessionFile);
            Log.Info($"recording {width}x{height} at {options.Fps} fps into {Layout.VideoOutDir}");
            return new JsonObject
            {
                ["ok"] = true,
                ["recording"] = true,
                ["source"] = source,
                ["width"] = width,
                ["height"] = height,
                ["fps"] = options.Fps,
                ["container"] = container,
                ["directory"] = Layout.VideoOutDir,
                ["out"] = outFile,
                ["inputs"] = inputs,
                ["obs"] = new JsonObject
                {
                    ["version"] = (string?)version["obsVersion"],
                    ["websocket"] = (string?)version["obsWebSocketVersion"],
                    ["platform"] = (string?)version["platformDescription"],
                    ["pid"] = obsProcess.Pid,
                    ["startedByHarness"] = session.StartedObs is not null,
                    ["startedNow"] = startedNow,
                    ["profile"] = ObsRecorder.ProfileName,
                    ["sceneCollection"] = ObsRecorder.CollectionName,
                    ["restoresTo"] = new JsonObject { ["profile"] = session.PreviousProfile, ["sceneCollection"] = session.PreviousSceneCollection },
                },
                ["seconds"] = Math.Round(clock.Elapsed.TotalSeconds, 2),
                ["warnings"] = warnings,
            };
        }
        catch (Exception error)
        {
            JsonObject cleanup = CleanUpAfterFailure(client, obs, session, switched);
            client = null;
            AgentException failure = AgentException.From(error);
            JsonObject details = failure.Details?.DeepClone() as JsonObject ?? [];
            details["cleanup"] = cleanup;
            throw new AgentException(failure.Code, failure.Message, details);
        }
        finally
        {
            client?.Dispose();
        }
    }

    /// <summary>
    /// Stops the recording, waits until OBS has finished the file, moves it where <c>video start --out</c> said,
    /// switches OBS back to the profile and scene collection it had before, and quits OBS when the harness started it
    /// (unless <paramref name="keepObs"/>). Reports the file: path, size, duration and, with ffprobe, its picture size
    /// and frame rate.
    /// </summary>
    public JsonObject VideoStop(bool keepObs)
    {
        ObsInstallation obs = RequireObs();
        using InstanceLock gate = InstanceLock.Acquire(Layout.VideoLockFile, TimeSpan.FromSeconds(30));
        VideoSession session = LoadVideoSession(obs, out ObsProcess? running);
        var result = new JsonObject { ["ok"] = true, ["recording"] = session.Recording };
        if (session.IsEmpty)
        {
            result["note"] = running is null
                ? "Nothing to stop: no recording was started by ksa-agent, and OBS is not running."
                : "Nothing to stop: no recording was started by ksa-agent. OBS was left as it is.";
            return result;
        }

        if (running is null)
        {
            string? left = session.Recording ? NewestRecording(session.Directory, session.RecordingStartedUtc) : null;
            JsonObject? file = left is null ? null : DescribeRecording(left, session.Out, null);
            session.ForgetRecording();
            session.ObsPid = null;
            session.ObsStartUtc = null;
            session.Save(Layout.VideoSessionFile);
            result["file"] = file;
            if (session.PreviousProfile is not null || session.PreviousSceneCollection is not null)
            {
                // OBS remembers the harness's profile and scene collection as its current ones, so it would open on
                // them next time: start it hidden just to switch back, then quit it again.
                try
                {
                    ObsWebSocketConfig config = RequireWebSocket(obs, null);
                    ObsProcess started = StartObs(obs, session, config, session.PreviousProfile, session.PreviousSceneCollection);
                    using (ObsClient client = ConnectToObs(config, started, startedNow: true))
                    {
                        result["restored"] = new ObsRecorder(client, Log).Restore(session.PreviousProfile, session.PreviousSceneCollection);
                    }

                    session.PreviousProfile = null;
                    session.PreviousSceneCollection = null;
                    session.Save(Layout.VideoSessionFile);
                }
                catch (AgentException error)
                {
                    result["warning"] = $"OBS could not be switched back to profile \"{session.PreviousProfile}\" and scene collection \"{session.PreviousSceneCollection}\" " +
                        $"({error.Message}). The next 'ksa-agent video stop' tries again; or pick them in OBS's menus.";
                }

                result["obs"] = QuitIfOurs(obs, session, keep: false);
            }

            if ((bool?)result["recording"] == true)
            {
                throw new AgentException(ErrorCodes.ObsUnreachable,
                    "OBS is not running any more, so the recording ended when OBS did" + (file is null ? " and no file was found." : $"; what it wrote is in {(string?)file["path"]}."),
                    new JsonObject { ["file"] = file?.DeepClone(), ["warning"] = result["warning"]?.DeepClone() });
            }

            result["note"] = result["restored"] is not null
                ? "OBS was not running: it was started hidden only to switch it back, and quit again."
                : "OBS is not running; there was nothing to stop.";
            return result;
        }

        AgentException? failed = null;
        try
        {
            ObsWebSocketConfig webSocket = RequireWebSocket(obs, running);
            using ObsClient client = ObsClient.Connect(webSocket.Port, webSocket.Password, TimeSpan.FromSeconds(15));
            var recorder = new ObsRecorder(client, Log);
            if (session.Recording)
            {
                JsonObject status = client.Request("GetRecordStatus");
                double? obsSeconds = JsonText.TryNumber(status["outputDuration"], out double ms) ? Math.Round(ms / 1000.0, 3) : null;
                string? path = null;
                if ((bool?)status["outputActive"] == true)
                {
                    Log.Info("stopping the recording");
                    path = recorder.StopRecording(TimeSpan.FromSeconds(120));
                }
                else
                {
                    result["warning"] = "OBS was not recording any more when asked to stop; the file is what it wrote until then";
                }

                path ??= NewestRecording(session.Directory, session.RecordingStartedUtc);
                result["file"] = path is null ? null : DescribeRecording(path, session.Out, obsSeconds);
                if (path is null)
                {
                    result["note"] = $"OBS did not name the file and none was found in {session.Directory}";
                }

                session.ForgetRecording();
                session.Save(Layout.VideoSessionFile);
                result["recording"] = false;
            }

            result["restored"] = recorder.Restore(session.PreviousProfile, session.PreviousSceneCollection);
            session.PreviousProfile = null;
            session.PreviousSceneCollection = null;
            session.Save(Layout.VideoSessionFile);
        }
        catch (AgentException error)
        {
            failed = error;
        }

        // An OBS the harness started is quit even when a step above failed; what was not switched back stays in
        // the session for the next 'video stop'.
        result["obs"] = QuitIfOurs(obs, session, keepObs && failed is null);
        if (failed is not null)
        {
            JsonObject details = failed.Details?.DeepClone() as JsonObject ?? [];
            details["cleanup"] = new JsonObject { ["file"] = result["file"]?.DeepClone(), ["restored"] = result["restored"]?.DeepClone(), ["obs"] = result["obs"]?.DeepClone() };
            throw new AgentException(failed.Code, failed.Message, details);
        }

        return result;
    }

    /// <summary><see cref="VideoStart"/>, a wait of <paramref name="seconds"/> in this process, then <see cref="VideoStop"/>.</summary>
    public JsonObject VideoRecord(double seconds, VideoStartOptions options, bool keepObs)
    {
        if (!(seconds > 0) || seconds > 3600)
        {
            throw new AgentException(ErrorCodes.Usage, "--seconds must be more than 0 and at most 3600.");
        }

        JsonObject start = VideoStart(options);
        Log.Info($"recording for {seconds.ToString("0.###", CultureInfo.InvariantCulture)} s");
        Thread.Sleep(TimeSpan.FromSeconds(seconds));
        JsonObject stop = VideoStop(keepObs);
        start.Remove("ok");
        stop["start"] = start;
        return stop;
    }

    /// <summary>
    /// How much a pixel may differ, in any colour channel, between two frames that show the same picture. Measured on
    /// recordings of the game at OBS's high quality: the encoder's noise on a repeated frame reached about 40 levels,
    /// while every new picture differed by 120 or more somewhere.
    /// </summary>
    public const int RepeatThreshold = 64;

    /// <summary>
    /// Consecutive frames of a video from a time on (or every n-th frame), as one labelled sheet, through ffmpeg. Each
    /// label is the frame's time in the file; "=" after it marks a frame no pixel of which differs from the frame
    /// before by more than <see cref="RepeatThreshold"/>, which in a recording means the game drew no new picture in
    /// between (or changed it too little to tell from the encoder's noise).
    /// </summary>
    public JsonObject VideoFrames(VideoFramesOptions options)
    {
        if (!(options.At >= 0) || options.Count is < 1 or > ContactSheet.MaxCells || options.Every < 1 || options.MaxWidth <= 0)
        {
            throw new AgentException(ErrorCodes.Usage, $"--at must be zero or more seconds, --count from 1 to {ContactSheet.MaxCells}, --every at least 1 and --max-width positive.");
        }

        PixelRect? rect = options.Rect is null ? null : ParseRect(options.Rect);
        string input = context.Resolve(options.File);
        if (!File.Exists(input))
        {
            throw new AgentException(ErrorCodes.NotFound, $"{input} does not exist.");
        }

        string ffmpeg = context.Video.FindTool("ffmpeg", Config.VideoFfmpeg) ?? throw new AgentException(ErrorCodes.FfmpegMissing,
            "ffmpeg is needed to cut frames out of a video and was not found (looked on PATH and in the usual folders). Install it (macOS: 'brew install ffmpeg'; " +
            $"Windows: 'winget install ffmpeg'; Linux: the distribution's ffmpeg package), or set video.ffmpeg in {AgentConfig.LocalFileName} to the folder holding it.");
        string sheetPath = PngOut(options.Out);
        string framesDir = Path.Combine(Path.GetDirectoryName(sheetPath)!, Path.GetFileNameWithoutExtension(sheetPath) + "-frames");
        Directory.CreateDirectory(framesDir);
        foreach (string old in Directory.GetFiles(framesDir, "frame-*.png"))
        {
            File.Delete(old);
        }

        List<string> arguments = FfmpegTools.FrameArguments(input, options.At, options.Count, options.Every, rect, Path.Combine(framesDir, "frame-%03d.png"));
        ChildResult run;
        try
        {
            run = ChildProcess.Run([ffmpeg, .. arguments], framesDir, Log, TimeSpan.FromMinutes(5), tailLines: 20_000, echo: false);
        }
        catch (AgentException error)
        {
            throw new AgentException(ErrorCodes.FfmpegFailed, error.Message);
        }

        if (run.ExitCode != 0)
        {
            throw new AgentException(ErrorCodes.FfmpegFailed, $"ffmpeg failed (exit {run.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "none: it took too long"}).",
                new JsonObject { ["output"] = JsonText.Strings(run.Tail.TakeLast(15)) });
        }

        List<double> times = FfmpegTools.ParseShowInfoTimes(run.Tail);
        string[] pictures = [.. Directory.GetFiles(framesDir, "frame-*.png").Order(StringComparer.Ordinal)];
        if (pictures.Length == 0)
        {
            try
            {
                Directory.Delete(framesDir);
            }
            catch (IOException)
            {
                // Not empty after all, or in use: left as it is.
            }

            throw new AgentException(ErrorCodes.FfmpegFailed,
                $"ffmpeg wrote no frames from {options.At.ToString("0.###", CultureInfo.InvariantCulture)} s on: is the video that long, and does it have a picture?",
                new JsonObject { ["output"] = JsonText.Strings(run.Tail.TakeLast(15)) });
        }

        var cells = new List<SheetCell>();
        var frames = new JsonArray();
        RgbaImage? previous = null;
        int repeats = 0;
        for (int i = 0; i < pictures.Length; i++)
        {
            RgbaImage image = Png.Load(pictures[i]);
            double? time = i < times.Count ? times[i] : null;
            var frame = new JsonObject { ["path"] = pictures[i], ["time"] = time is double t ? Math.Round(t, 4) : null };
            bool repeat = false;
            if (previous is not null && previous.Width == image.Width && previous.Height == image.Height)
            {
                JsonObject difference = ImageOps.Diff(previous, image, RepeatThreshold).Stats;
                repeat = JsonText.TryNumber(difference["changedPixels"], out double changed) && changed == 0;
                frame["changedFraction"] = difference["changedFraction"]?.DeepClone();
                frame["meanAbsDiff"] = difference["meanAbsDiff"]?["overall"]?.DeepClone();
                frame["sameAsPrevious"] = repeat;
                repeats += repeat ? 1 : 0;
            }

            string label = (time is double seconds ? FfmpegTools.Label(seconds) : $"#{i + 1}") + (repeat ? " =" : string.Empty);
            cells.Add(new SheetCell(label, image));
            frames.Add(frame);
            previous = image;
        }

        RgbaImage sheet = ContactSheet.Build(cells, options.Columns, options.MaxWidth);
        Png.Save(sheet, sheetPath);
        return new JsonObject
        {
            ["ok"] = true,
            ["file"] = input,
            ["out"] = sheetPath,
            ["width"] = sheet.Width,
            ["height"] = sheet.Height,
            ["columns"] = options.Columns == 0 ? Math.Min(ContactSheet.DefaultColumns(cells.Count), cells.Count) : options.Columns,
            ["frameWidth"] = previous!.Width,
            ["frameHeight"] = previous.Height,
            ["count"] = pictures.Length,
            ["sameAsPrevious"] = repeats,
            ["repeatThreshold"] = RepeatThreshold,
            ["framesDir"] = framesDir,
            ["frames"] = frames,
            ["note"] = pictures.Length < options.Count ? $"the video ended after {pictures.Length} frame(s)" : null,
        };
    }

    /// <summary>The video part of <c>doctor</c>: never a failure (recording is optional), but every problem is a warning with its fix.</summary>
    private void CheckVideo(Action<string, bool, string, string?, string?, JsonNode?> add)
    {
        IVideoHost host = context.Video;
        ObsInstallation obs = host.Locate(Config.VideoObs);
        if (!obs.Installed)
        {
            add("video:obs", true, "OBS Studio is not installed where the harness looks; the video commands need it", null,
                $"install OBS Studio, or set video.obs in {AgentConfig.LocalFileName} (looked at: {string.Join("; ", obs.Tried)})", obs.ToJson());
        }
        else
        {
            ObsProcess? running = host.FindRunning(obs);
            add("video:obs", true, $"OBS {obs.Version ?? "(version unknown)"} at {obs.App ?? obs.Executable}, {(running is null ? "not running" : $"running (process {running.Pid})")}",
                null, running is null ? SentinelLeft(obs) : null, ObsJson(obs, running));
            ObsWebSocketConfig webSocket = ObsWebSocketConfig.Read(obs.WebSocketConfigFile);
            string detail = !webSocket.Exists
                ? $"{obs.WebSocketConfigFile} does not exist yet"
                : $"WebSocket server {(webSocket.Enabled ? "on" : "off")}, port {webSocket.Port}, {(webSocket.AuthRequired ? "password required" : "no password")}";
            string? warning = !webSocket.Exists ? "start OBS once and quit it, so it writes its WebSocket configuration"
                : webSocket.Problem ?? (webSocket.Enabled ? null : running is null
                    ? "the video commands need the server: 'ksa-agent video setup --enable-websocket'"
                    : "the video commands need the server: quit OBS, then 'ksa-agent video setup --enable-websocket'");
            add("video:websocket", true, detail, null, warning, webSocket.ToJson());
        }

        string? ffmpeg = host.FindTool("ffmpeg", Config.VideoFfmpeg);
        string? ffprobe = host.FindTool("ffprobe", Config.VideoFfmpeg);
        add("video:ffmpeg", true, $"ffmpeg: {ffmpeg ?? "not found"}; ffprobe: {ffprobe ?? "not found"}", null,
            ffmpeg is null || ffprobe is null ? "'video frames' needs ffmpeg and 'video stop' reads the picture size and frame rate with ffprobe; install ffmpeg or set video.ffmpeg" : null, null);
        VideoSession session = VideoSession.Load(Layout.VideoSessionFile);
        if (!session.IsEmpty)
        {
            add("video:session", true, $"a video session is open in {Layout.VideoSessionFile}" + (session.Recording ? " with a recording" : string.Empty), null,
                "'ksa-agent video stop' ends it and switches OBS back", session.ToJson());
        }
    }

    private (JsonObject Source, int Width, int Height) CaptureGameWindow(ObsRecorder recorder, string scene, GameTarget game, int fps, JsonArray warnings)
    {
        (CaptureKind? kind, string? kindId, string? problem) = CaptureSources.Choose(context.Os, recorder.InputKinds());
        if (kind is null || kindId is null)
        {
            throw new AgentException(ErrorCodes.VideoUnsupported, problem ?? "No window capture source.");
        }

        // The frame rate first: a capture source takes OBS's rate when it starts capturing.
        int provisionalWidth = Even(game.FramebufferWidth ?? 1920);
        int provisionalHeight = Even(game.FramebufferHeight ?? 1080);
        recorder.SetVideo(provisionalWidth, provisionalHeight, fps);
        List<string> removed = recorder.Clean(scene, ObsRecorder.InputName, kindId);
        if (removed.Count > 0)
        {
            Log.Info($"removed from the harness's scene collection: {string.Join(", ", removed)}");
        }

        int itemId = recorder.EnsureCaptureInput(scene, kind, kindId);
        WindowMatch match = CaptureSources.FindGameWindow(kind, recorder.WindowItems(kind), Config.VideoWindow, game.Owners);
        if (match.Window is not { } window)
        {
            throw new AgentException(ErrorCodes.WindowNotFound, match.Problem ?? "The game's window was not found.",
                new JsonObject { ["windowsOffered"] = match.Offered, ["titleMatches"] = JsonText.Strings(match.TitleMatches.Select(w => w.Name)), ["owners"] = JsonText.Strings(game.Owners) });
        }

        Log.Info($"capturing \"{window.Name}\" with {kindId}");
        recorder.PointAt(kind, window);
        (int Width, int Height) size = recorder.WaitForSourceSize(scene, itemId, TimeSpan.FromSeconds(15)) ?? throw new AgentException(ErrorCodes.WindowNotFound,
            "OBS found the game's window but gets no picture from it. On macOS that usually means OBS lacks the screen-recording permission " +
            "(System Settings > Privacy & Security > Screen & System Audio Recording); elsewhere, that the window is minimised.");

        // The window includes its title bar; the game's picture is the part below it. With the bridge's framebuffer
        // size the picture's height in captured pixels is known (the capture may be at another scale than the framebuffer).
        int pictureHeight = size.Height;
        if (game.FramebufferWidth is int fbWidth && game.FramebufferHeight is int fbHeight && fbWidth > 0)
        {
            pictureHeight = Math.Min(size.Height, (int)Math.Round((double)fbHeight * size.Width / fbWidth));
        }
        else
        {
            warnings.Add("the bridge did not report the game's framebuffer size, so the window's title bar (if any) is not cropped");
        }

        int cropTop = size.Height - pictureHeight;
        int width = Even(size.Width);
        int height = Even(pictureHeight);
        recorder.SetVideo(width, height, fps);
        recorder.Fit(scene, itemId, width, height, cropTop, 0, size.Width - width, pictureHeight - height);
        if (game.FramebufferWidth is int framebuffer && size.Width < framebuffer)
        {
            warnings.Add($"OBS captures the window at {size.Width} pixels wide while the game renders {framebuffer}: the video has the capture's resolution " +
                "(on macOS, window capture works in screen points, half the pixels of a Retina display)");
        }

        return (new JsonObject
        {
            ["kind"] = kindId,
            ["description"] = kind.Description,
            ["window"] = window.Title,
            ["owner"] = window.Owner,
            ["captured"] = new JsonObject { ["width"] = size.Width, ["height"] = size.Height },
            ["crop"] = new JsonObject { ["top"] = cropTop, ["right"] = size.Width - width, ["bottom"] = pictureHeight - height },
            ["game"] = new JsonObject { ["framebufferWidth"] = game.FramebufferWidth, ["framebufferHeight"] = game.FramebufferHeight, ["pid"] = game.Pid, ["pacing"] = game.Pacing?.DeepClone() },
            ["cursor"] = kind.CursorSetting is null ? "not captured by this source" : "hidden",
        }, width, height);
    }

    /// <summary>The running game as the video commands need it: its process (whose name the window must belong to) and its picture size.</summary>
    private sealed record GameTarget(int? Pid, IReadOnlyList<string> Owners, int? FramebufferWidth, int? FramebufferHeight, JsonObject? Pacing);

    private GameTarget FindGameTarget()
    {
        JsonObject status = Status();
        string state = (string?)status["state"] ?? "stopped";
        if (state is "stopped" or "crashed")
        {
            throw new AgentException(ErrorCodes.WindowNotFound,
                $"The game is not running (status: {state}). Start it with 'ksa-agent launch', or record an empty scene with --empty to check the OBS setup.");
        }

        int? pid = (int?)status["process"]?["gamePid"] ?? (int?)status["bridge"]?["pid"];
        var owners = new List<string>();
        if (pid is int id)
        {
            try
            {
                using Process process = Process.GetProcessById(id);
                owners.Add(process.ProcessName);
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Gone or unreadable: the bundle's names below still identify the game on macOS.
            }
        }

        // On macOS the system may name the window's owner after the app bundle the game's program sits in.
        if (FindGame().Directory is { } gameDir && gameDir.Contains(".app", StringComparison.OrdinalIgnoreCase))
        {
            string bundle = gameDir[..(gameDir.IndexOf(".app", StringComparison.OrdinalIgnoreCase) + 4)];
            owners.Add(Path.GetFileNameWithoutExtension(bundle));
            string plist = Path.Combine(bundle, "Contents", "Info.plist");
            string? text = File.Exists(plist) ? File.ReadAllText(plist) : null;
            foreach (string key in new[] { "CFBundleName", "CFBundleDisplayName", "CFBundleExecutable" })
            {
                if (ObsLocator.PlistString(text, key) is { Length: > 0 } name)
                {
                    owners.Add(name);
                }
            }
        }

        int? width = null;
        int? height = null;
        try
        {
            using BridgeClient client = BridgeClient.Open(Layout.EndpointFile);
            JsonObject reply = client.Call("window.get", [], 5_000);
            width = (int?)reply["result"]?["framebufferWidth"];
            height = (int?)reply["result"]?["framebufferHeight"];
        }
        catch (AgentException error)
        {
            Log.Warn($"the bridge did not report the game window's size: {error.Message}");
        }

        return new GameTarget(pid, [.. owners.Distinct(StringComparer.OrdinalIgnoreCase)], width, height, status["bridge"]?["pacing"]?.DeepClone() as JsonObject);
    }

    /// <summary>
    /// Undoes a start that failed half-way, as far as it can: stops a recording it may have started, switches OBS back
    /// to the user's profile and scene collection, and quits OBS when the harness started it.
    /// </summary>
    private JsonObject CleanUpAfterFailure(ObsClient? client, ObsInstallation obs, VideoSession session, bool switched)
    {
        var report = new JsonObject();
        if (client is not null)
        {
            try
            {
                if ((bool?)client.Request("GetRecordStatus")["outputActive"] == true && switched)
                {
                    new ObsRecorder(client, Log).StopRecording(TimeSpan.FromSeconds(60));
                    report["stoppedRecording"] = true;
                }
            }
            catch (AgentException error)
            {
                report["stopRecordingError"] = error.Message;
            }

            if (switched)
            {
                try
                {
                    report["restored"] = new ObsRecorder(client, Log).Restore(session.PreviousProfile, session.PreviousSceneCollection);
                    session.PreviousProfile = null;
                    session.PreviousSceneCollection = null;
                }
                catch (AgentException error)
                {
                    report["restoreError"] = error.Message;
                }
            }

            client.Dispose();
        }
        else if (session.PreviousProfile is not null || session.PreviousSceneCollection is not null)
        {
            report["restoreError"] = "not connected to OBS, so it may open on the harness's profile and scene collection next time; " +
                "'ksa-agent video stop' switches it back once OBS accepts the connection";
        }

        session.ForgetRecording();
        report["obs"] = QuitIfOurs(obs, session, keep: false);
        try
        {
            session.Save(Layout.VideoSessionFile);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            report["sessionError"] = error.Message;
        }

        return report;
    }

    /// <summary>Quits OBS when the harness started it (and it is still that process); otherwise leaves it running.</summary>
    private JsonObject QuitIfOurs(ObsInstallation obs, VideoSession session, bool keep)
    {
        if (session.StartedObs is not { } process)
        {
            return new JsonObject { ["startedByHarness"] = false, ["running"] = context.Video.FindRunning(obs) is not null, ["note"] = "OBS was not started by the harness; it was left as it is" };
        }

        if (keep)
        {
            return new JsonObject { ["startedByHarness"] = true, ["running"] = true, ["pid"] = process.Pid, ["note"] = "kept running (--keep-obs); a later 'video stop' quits it" };
        }

        try
        {
            Log.Info($"quitting OBS (process {process.Pid})");
            string how = context.Video.Quit(obs, process, TimeSpan.FromSeconds(30), Log);
            session.ObsPid = null;
            session.ObsStartUtc = null;
            session.Save(Layout.VideoSessionFile);
            return new JsonObject { ["startedByHarness"] = true, ["running"] = false, ["pid"] = process.Pid, ["quit"] = how };
        }
        catch (AgentException error)
        {
            return new JsonObject { ["startedByHarness"] = true, ["running"] = true, ["pid"] = process.Pid, ["quitError"] = error.Message };
        }
    }

    /// <summary>
    /// Starts OBS hidden, on the given profile and scene collection when they exist (OBS falls back to its last ones
    /// otherwise), remembering in the session that the harness started it.
    /// </summary>
    private ObsProcess StartObs(ObsInstallation obs, VideoSession session, ObsWebSocketConfig webSocket, string? profile, string? collection)
    {
        if (SentinelLeft(obs) is { } sentinel)
        {
            throw new AgentException(ErrorCodes.LaunchFailed, sentinel + ". Start OBS by hand once, answer that dialog, quit OBS, then try again.");
        }

        List<string> arguments = ["--minimize-to-tray", "--disable-updater", "--disable-missing-files-check", "--multi"];
        if (context.Video.SupportsArgument(obs, "--disable-shutdown-check"))
        {
            arguments.Add("--disable-shutdown-check");
        }

        if (profile is not null)
        {
            arguments.AddRange(["--profile", profile]);
        }

        if (collection is not null)
        {
            arguments.AddRange(["--collection", collection]);
        }

        Log.Info($"starting OBS ({string.Join(" ", arguments)})");
        ObsProcess process = context.Video.Start(obs, arguments, Layout.VideoObsLog, Log);
        session.ObsPid = process.Pid;
        session.ObsStartUtc = process.StartUtc;
        session.Save(Layout.VideoSessionFile);
        Log.Info($"OBS started (process {process.Pid}); waiting for its WebSocket server on port {webSocket.Port}");
        return process;
    }

    /// <summary>Connects to OBS; a freshly started OBS gets time to open its server, and an OBS that exits meanwhile ends the wait.</summary>
    private static ObsClient ConnectToObs(ObsWebSocketConfig webSocket, ObsProcess process, bool startedNow) =>
        ObsClient.ConnectWhenReady(webSocket.Port, webSocket.Password, startedNow ? ObsStartTimeout : TimeSpan.FromSeconds(10),
            () => ProcessProbe.Probe(process.Pid, process.StartUtc) == ProcessState.Gone
                ? "OBS exited before its WebSocket server answered" + (startedNow ? " (its log, in OBS's configuration folder under logs/, says why)." : ".")
                : null);

    /// <summary>The session file, with what no longer holds removed: an OBS the harness started that has since exited.</summary>
    private VideoSession LoadVideoSession(ObsInstallation obs, out ObsProcess? running)
    {
        VideoSession session = VideoSession.Load(Layout.VideoSessionFile);
        running = context.Video.FindRunning(obs);
        if (session.StartedObs is { } ours && (running is null || running.Pid != ours.Pid || (running.StartUtc - ours.StartUtc).Duration() > ProcessProbe.Tolerance))
        {
            session.ObsPid = null;
            session.ObsStartUtc = null;
        }

        return session;
    }

    private ObsInstallation RequireObs()
    {
        ObsInstallation obs = context.Video.Locate(Config.VideoObs);
        return obs.Installed ? obs : throw ObsMissing(obs);
    }

    private static AgentException ObsMissing(ObsInstallation obs) => new(ErrorCodes.ObsNotFound,
        $"OBS Studio was not found (looked at: {string.Join("; ", obs.Tried)}). Install it from https://obsproject.com, or set video.obs in {AgentConfig.LocalFileName}.");

    private static ObsWebSocketConfig RequireWebSocket(ObsInstallation obs, ObsProcess? running)
    {
        ObsWebSocketConfig webSocket = ObsWebSocketConfig.Read(obs.WebSocketConfigFile);
        if (!webSocket.Exists)
        {
            throw new AgentException(ErrorCodes.ObsWebSocketDisabled,
                $"{obs.WebSocketConfigFile} does not exist: OBS writes it the first time it starts. Start OBS once and quit it, then run 'ksa-agent video setup --enable-websocket'.");
        }

        if (webSocket.Problem is not null)
        {
            throw new AgentException(ErrorCodes.ObsWebSocketDisabled, webSocket.Problem);
        }

        if (!webSocket.Enabled)
        {
            throw new AgentException(ErrorCodes.ObsWebSocketDisabled, running is null
                ? "OBS's WebSocket server is switched off. Run 'ksa-agent video setup --enable-websocket' once (while OBS is not running)."
                : "OBS's WebSocket server is switched off. Quit OBS and run 'ksa-agent video setup --enable-websocket', or switch it on in OBS (Tools > WebSocket Server Settings).");
        }

        return webSocket;
    }

    /// <summary>The message for a crash marker OBS left behind, or null when OBS last shut down cleanly.</summary>
    private static string? SentinelLeft(ObsInstallation obs)
    {
        try
        {
            return Directory.Exists(obs.SentinelDir) && Directory.EnumerateFileSystemEntries(obs.SentinelDir).Any()
                ? $"OBS did not shut down cleanly last time (a marker is left in {obs.SentinelDir}), so at its next start it asks whether to start in safe mode, and nobody is there to answer"
                : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? ReadTextOrNull(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static JsonObject ObsJson(ObsInstallation obs, ObsProcess? running)
    {
        JsonObject json = obs.ToJson();
        json["running"] = running is not null;
        json["pid"] = running?.Pid;
        return json;
    }

    /// <summary>The recording's file as reported: moved to <paramref name="destination"/> when one is given, then measured.</summary>
    private JsonObject DescribeRecording(string path, string? destination, double? obsSeconds)
    {
        WaitUntilStable(path);
        string final = path;
        if (destination is not null && File.Exists(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Move(path, destination, overwrite: true);
            final = destination;
        }

        var file = new JsonObject
        {
            ["path"] = final,
            ["exists"] = File.Exists(final),
            ["bytes"] = File.Exists(final) ? (long?)new FileInfo(final).Length : null,
            ["seconds"] = obsSeconds,
            ["secondsFrom"] = obsSeconds is null ? null : "obs",
        };
        string? ffprobe = context.Video.FindTool("ffprobe", Config.VideoFfmpeg);
        if (ffprobe is null || !File.Exists(final))
        {
            file["probe"] = ffprobe is null ? "ffprobe not found: no picture size or frame rate" : null;
            return file;
        }

        ChildResult probed;
        try
        {
            probed = ChildProcess.Run([ffprobe, .. FfmpegTools.ProbeArguments(final)], Path.GetDirectoryName(final)!, Log, TimeSpan.FromMinutes(2), tailLines: 2_000, echo: false);
        }
        catch (AgentException error)
        {
            file["probe"] = error.Message;
            return file;
        }

        JsonObject? probe = probed.ExitCode == 0 ? FfmpegTools.ParseProbe(string.Join("\n", probed.Tail)) : null;
        if (probe is null)
        {
            file["probe"] = $"ffprobe failed: {string.Join(" ", probed.Tail.TakeLast(3))}";
            return file;
        }

        foreach ((string name, JsonNode? value) in probe)
        {
            if (name == "seconds" && value is null)
            {
                continue;
            }

            file[name] = value?.DeepClone();
        }

        if (probe["seconds"] is not null)
        {
            file["secondsFrom"] = "ffprobe";
        }

        return file;
    }

    /// <summary>Waits (a few seconds at most) until the file's size stops changing.</summary>
    private static void WaitUntilStable(string path)
    {
        long last = -1;
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(10))
        {
            long size = File.Exists(path) ? new FileInfo(path).Length : -1;
            if (size >= 0 && size == last)
            {
                return;
            }

            last = size;
            Thread.Sleep(250);
        }
    }

    /// <summary>The newest recording in the folder written since the recording started; for when OBS did not name it.</summary>
    private static string? NewestRecording(string? directory, DateTime? since) =>
        directory is null || !Directory.Exists(directory)
            ? null
            : new DirectoryInfo(directory).GetFiles("ksa-agent-*")
                .Where(f => since is null || f.LastWriteTimeUtc >= since.Value.AddSeconds(-5))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .FirstOrDefault()?.FullName;

    /// <summary>The container OBS writes for an output file name: .mkv (also the default), .mp4 or .mov (both fragmented, so crash-safe).</summary>
    internal static string ContainerFor(string? outFile)
    {
        string extension = outFile is null ? ".mkv" : Path.GetExtension(outFile).ToLowerInvariant();
        return extension switch
        {
            ".mkv" => "mkv",
            ".mp4" => "fragmented_mp4",
            ".mov" => "fragmented_mov",
            _ => throw new AgentException(ErrorCodes.Usage, $"--out must end in .mkv, .mp4 or .mov, not \"{extension}\"."),
        };
    }

    internal static (int Width, int Height) ParseSize(string text)
    {
        string[] parts = text.ToLowerInvariant().Split('x');
        if (parts.Length == 2 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int width) &&
            int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int height) && width is >= 16 and <= 8192 && height is >= 16 and <= 8192)
        {
            return (Even(width), Even(height));
        }

        throw new AgentException(ErrorCodes.Usage, $"--size must be WIDTHxHEIGHT in pixels (16 to 8192 each), not \"{text}\".");
    }

    internal static PixelRect ParseRect(string rect)
    {
        string[] parts = rect.Split(',', StringSplitOptions.TrimEntries);
        int[] values = new int[4];
        if (parts.Length != 4 || parts.Where((p, i) => !int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out values[i])).Any() || values[2] < 1 || values[3] < 1)
        {
            throw new AgentException(ErrorCodes.Usage, $"--rect must be x,y,width,height in pixels of the video, not \"{rect}\".");
        }

        return new PixelRect(values[0], values[1], values[2], values[3]);
    }

    /// <summary>Video encoders want even sizes.</summary>
    private static int Even(int value) => Math.Max(2, value - (value % 2));
}
