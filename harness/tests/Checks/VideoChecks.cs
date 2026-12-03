using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using KsaAgent.Cli;
using KsaAgent.Commands;
using KsaAgent.Configuration;
using KsaAgent.Video;

namespace KsaAgent.Checks;

/// <summary>
/// The video commands against a fake obs-websocket server in this process: the authentication string, matching
/// answers to requests, error statuses, the start and stop sequence (and putting OBS back after a failure half-way),
/// choosing the game's window, the one edit of OBS's configuration, and the ffmpeg command lines.
/// </summary>
public static class VideoChecks
{
    private const string Password = "checks secret";

    public static void Run(CheckRunner checks)
    {
        Authentication(checks);
        Client(checks);
        Pure(checks);
        ConfigEdit(checks);
        StartAndStop(checks);
        FailureHalfWay(checks);
        GameWindow(checks);
        FramesAndCommandLine(checks);
    }

    private static AgentException? Refused(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (AgentException error)
        {
            return error;
        }
    }

    private static void Authentication(CheckRunner checks)
    {
        checks.Group("obs-websocket authentication");
        const string expected = "1Ct943GAT+6YQUUX47Ia/ncufilbe6+oD6lY+5kaCu4=";
        checks.Equal(ObsProtocol.Authentication("supersecretpassword", FakeObs.Salt, FakeObs.Challenge), expected, "the authentication string matches the protocol's published example");
        checks.Equal(FakeObs.Expected("supersecretpassword", FakeObs.Salt, FakeObs.Challenge), expected, "the fake server's own implementation agrees with it");
    }

    private static void Client(CheckRunner checks)
    {
        checks.Group("obs-websocket client");
        using var project = new TestProject();
        using var obs = new FakeObs(Password) { RecordDirectory = project.PathOf("recordings") };
        using (ObsClient client = ObsClient.Connect(obs.Port, Password, TimeSpan.FromSeconds(10)))
        {
            checks.Check(client.Authenticated && client.NegotiatedRpcVersion == 1 && client.ServerVersion == "5.99.0-fake", "connects, answers the challenge and is identified");
            Task<JsonObject>[] echoes = [.. Enumerable.Range(0, 12).Select(i => Task.Run(() => client.Request("Echo", new JsonObject { ["n"] = i, ["delayMs"] = (12 - i) * 15 })))];
            Task.WaitAll(echoes);
            checks.Check(echoes.Select((t, i) => (int?)t.Result["n"] == i).All(same => same), "answers that overtake each other reach the request they belong to");

            ObsReply unknown = client.Send("NoSuchRequest");
            checks.Check(!unknown.Ok && unknown.Code == ObsProtocol.StatusUnknownRequestType && unknown.Comment is { Length: > 0 }, "an unknown request comes back as status 204 with OBS's comment");
            AgentException? failed = Refused(() => client.Request("NoSuchRequest"));
            checks.Check(failed?.Code == ErrorCodes.ObsRequestFailed && (int?)failed.Details?["obs"]?["code"] == 204 && failed.Message.Contains("NoSuchRequest", StringComparison.Ordinal),
                "Request turns a failed status into obs_request_failed naming the request and code", failed?.Message);
            obs.NotReady = 2;
            checks.Check(client.Send("GetVersion").Ok, "a 'not ready' answer (207) is asked again until OBS is ready");
            obs.Fail["SetRecordDirectory"] = (500, "The output is running.");
            ObsReply refused = client.Send("SetRecordDirectory", new JsonObject { ["recordDirectory"] = "x" });
            checks.Check(!refused.Ok && refused.Code == 500 && refused.Comment == "The output is running.", "an error status and its comment are passed on");
            obs.Fail.Clear();

            int mark = client.EventMark();
            client.Request("StartRecord");
            checks.Check(client.WaitForEvent("RecordStateChanged", mark, TimeSpan.FromSeconds(5), e => (string?)e["outputState"] == "OBS_WEBSOCKET_OUTPUT_STARTED") is not null,
                "an event sent after the mark is seen");
            client.Request("StopRecord");
        }

        checks.Check(Refused(() => ObsClient.Connect(obs.Port, "not it", TimeSpan.FromSeconds(10)).Dispose()) is { Code: ErrorCodes.ObsAuthFailed } wrong && !wrong.Message.Contains("not it", StringComparison.Ordinal),
            "a wrong password: obs_auth_failed (OBS closes with 4009), and the message does not repeat it");
        checks.Check(Refused(() => ObsClient.Connect(obs.Port, null, TimeSpan.FromSeconds(10)).Dispose())?.Code == ErrorCodes.ObsAuthFailed, "no password where OBS asks for one: obs_auth_failed");
        using (var open = new FakeObs(null))
        using (ObsClient client = ObsClient.Connect(open.Port, null, TimeSpan.FromSeconds(10)))
        {
            checks.Check(!client.Authenticated && client.Request("GetVersion")["obsVersion"] is not null, "a server without a password is used without one");
        }

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int closed = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        checks.Check(Refused(() => ObsClient.Connect(closed, Password, TimeSpan.FromSeconds(5)).Dispose())?.Code == ErrorCodes.ObsUnreachable, "nothing listening: obs_unreachable");
        var clock = Stopwatch.StartNew();
        AgentException? gaveUp = Refused(() => ObsClient.ConnectWhenReady(closed, Password, TimeSpan.FromSeconds(30), () => "OBS exited.").Dispose());
        checks.Check(gaveUp?.Code == ErrorCodes.ObsUnreachable && gaveUp.Message == "OBS exited." && clock.Elapsed < TimeSpan.FromSeconds(10),
            "waiting for OBS ends at once when OBS is gone");
    }

    private static void Pure(CheckRunner checks)
    {
        checks.Group("video: windows, sources, ffmpeg and OBS's files (pure functions)");
        CaptureKind mac = CaptureSources.Table.First(k => k.Os == HostResolver.MacOs && k.Kind == "screen_capture");
        List<(string, JsonNode?)> macWindows =
        [
            (" ", JsonValue.Create(0)),
            ("[Browser] Kitten Space Agency (KSA) wiki", JsonValue.Create(7)),
            ("[Kitten Space Agency] Kitten Space Agency (KSA) v2026.11.25.5949", JsonValue.Create(42)),
            ("[Finder] Downloads", JsonValue.Create(9)),
        ];
        WindowMatch found = CaptureSources.FindGameWindow(mac, macWindows, "Kitten Space Agency", ["KSA", "Kitten Space Agency"]);
        checks.Check(found.Window is { Owner: "Kitten Space Agency" } w && (int?)w.Value == 42 && found.Offered == 3 && found.TitleMatches.Count == 2,
            "macOS: the game's window is the one whose title and application match; another application's window with the same title is not taken");
        WindowMatch foreign = CaptureSources.FindGameWindow(mac, macWindows.Where(i => !i.Item1.StartsWith("[Kitten", StringComparison.Ordinal)).ToList(), "Kitten Space Agency", ["KSA"]);
        checks.Check(foreign.Window is null && foreign.Problem!.Contains("never recorded", StringComparison.Ordinal), "a title match in another application is refused, not recorded");
        WindowMatch two = CaptureSources.FindGameWindow(mac, [.. macWindows, ("[KSA] Kitten Space Agency (KSA) v2", JsonValue.Create(43))], "Kitten Space Agency", ["KSA", "Kitten Space Agency"]);
        checks.Check(two.Window is null && two.Problem!.Contains("2 windows qualify", StringComparison.Ordinal), "two game windows: refused rather than guessed");
        WindowMatch none = CaptureSources.FindGameWindow(mac, [macWindows[0], macWindows[3]], "Kitten Space Agency", ["KSA"]);
        checks.Check(none.Window is null && none.Problem!.Contains("None of the 1 windows", StringComparison.Ordinal), "no window with the title: says how many were offered");
        CaptureKind windows = CaptureSources.Table.First(k => k.Os == HostResolver.Windows);
        WindowMatch onWindows = CaptureSources.FindGameWindow(windows,
            [("[KSA.exe]: Kitten Space Agency (KSA) v1", JsonValue.Create("Kitten Space Agency (KSA) v1:GLFW30:KSA.exe")), ("[chrome.exe]: Kitten Space Agency (KSA) wiki", JsonValue.Create("x:y:chrome.exe"))],
            "Kitten Space Agency", ["ksa"]);
        checks.Check(onWindows.Window is { Title: "Kitten Space Agency (KSA) v1" } wv && (string?)wv.Value == "Kitten Space Agency (KSA) v1:GLFW30:KSA.exe",
            "Windows: \"[program.exe]: title\", the program compared without .exe and ignoring case");
        CaptureKind linux = CaptureSources.Table.First(k => k.Os == HostResolver.Linux);
        WindowCandidate? x11 = CaptureSources.Parse(linux, "Kitten Space Agency (KSA) v1", JsonValue.Create("12\r\nKitten Space Agency (KSA) v1\r\nKSA"));
        checks.Check(x11 is { Title: "Kitten Space Agency (KSA) v1", Owner: null } && CaptureSources.Parse(linux, "", JsonValue.Create("")) is null,
            "Linux X11: the title comes from the value; empty placeholders are skipped");
        checks.Check(mac.CreateSettings()["show_cursor"]?.GetValue<bool>() == false && windows.CreateSettings()["cursor"]?.GetValue<bool>() == false
            && (int?)mac.WindowSettings(found.Window!)["window"] == 42 && (int?)mac.CreateSettings()["type"] == 1, "every source is created with the cursor hidden, and pointed by its window property");
        checks.Check(CaptureSources.Choose(HostResolver.MacOs, ["window_capture", "screen_capture", "coreaudio_input_capture"]).KindId == "screen_capture"
            && CaptureSources.Choose(HostResolver.Windows, ["game_capture"]).KindId == "game_capture"
            && CaptureSources.Choose(HostResolver.Linux, ["xcomposite_input_v2"]).KindId == "xcomposite_input_v2", "the preferred capture source that OBS offers is chosen, version suffix allowed");
        checks.Check(CaptureSources.Choose(HostResolver.Linux, ["pipewire-window-capture-source"]) is { Kind: null } wayland && wayland.Problem!.Contains("PipeWire", StringComparison.Ordinal),
            "Wayland's PipeWire source is refused with the reason (it needs a person to pick the window)");

        List<string> frames = FfmpegTools.FrameArguments("in put.mkv", 1.5, 8, 1, null, "out/frame-%03d.png");
        checks.Equal(string.Join(" ", frames),
            "-hide_banner -nostdin -loglevel info -ss 1.5 -copyts -i in put.mkv -map 0:v:0 -an -sn -dn -vf showinfo -fps_mode passthrough -frames:v 8 -start_number 1 -y out/frame-%03d.png",
            "ffmpeg: consecutive frames from a time, timestamps kept, no frame dropped or repeated");
        List<string> sampled = FfmpegTools.FrameArguments("a.mkv", 0.25, 4, 3, new PixelRect(10, 20, 100, 50), "f-%03d.png");
        checks.Equal(sampled[sampled.IndexOf("-vf") + 1], "select=not(mod(n\\,3)),crop=100:50:10:20,showinfo", "ffmpeg: every n-th frame and a crop go before showinfo");
        checks.Equal(string.Join(",", FfmpegTools.ParseShowInfoTimes([
            "[Parsed_showinfo_0 @ 0x1] config in time_base: 1/1000",
            "[Parsed_showinfo_0 @ 0x1] n:   0 pts:   1500 pts_time:1.5     duration: 17 fmt:yuv420p",
            "frame=1",
            "[Parsed_showinfo_0 @ 0x1] n:   1 pts:   1517 pts_time:1.517   duration: 17 fmt:yuv420p",
        ]).Select(t => t.ToString(System.Globalization.CultureInfo.InvariantCulture))), "1.5,1.517", "showinfo's frame times are read in order");
        JsonObject? probe = FfmpegTools.ParseProbe("""
            {"programs":[],"streams":[{"codec_name":"h264","width":1920,"height":1080,"r_frame_rate":"60/1","avg_frame_rate":"60/1","nb_read_packets":"241"}],
             "format":{"format_name":"matroska,webm","duration":"4.050000","size":"951013"}}
            """);
        checks.Check(probe is not null && (int?)probe["width"] == 1920 && (double?)probe["fps"] == 60 && (int?)probe["frames"] == 241 && (double?)probe["seconds"] == 4.05,
            "ffprobe's JSON gives size, frame rate, frame count and duration");
        checks.Check(Math.Abs(FfmpegTools.Rate("30000/1001")!.Value - 29.97) < 0.01 && FfmpegTools.Rate("0/0") is null && FfmpegTools.Label(1.2333) == "1.233S",
            "frame rates as fractions; frame labels in seconds");
        checks.Check(Agent.ContainerFor(null) == "mkv" && Agent.ContainerFor("a.MP4") == "fragmented_mp4" && Agent.ContainerFor("a.mov") == "fragmented_mov"
            && Refused(() => Agent.ContainerFor("a.avi"))?.Code == ErrorCodes.Usage, "the container follows --out: mkv, or fragmented mp4/mov (all survive a crash)");
        checks.Check(Agent.ParseSize("641x361") == (640, 360) && Refused(() => Agent.ParseSize("big"))?.Code == ErrorCodes.Usage
            && Agent.ParseRect("1, 2,30,40") == new PixelRect(1, 2, 30, 40) && Refused(() => Agent.ParseRect("1,2,0,4"))?.Code == ErrorCodes.Usage, "sizes (made even) and rectangles");

        checks.Check(ObsLocator.CurrentSelection("[General]\nProfile=No\n[Basic]\r\nProfile=Streams\r\nSceneCollection=Main show\r\n", null) == ("Streams", "Main show")
            && ObsLocator.CurrentSelection(null, "[Basic]\nProfile=Old\nSceneCollection=Older\n") == ("Old", "Older") && ObsLocator.CurrentSelection(null, null) == (null, null),
            "the user's last profile and scene collection are read from user.ini, or global.ini before OBS 31");
        string home = "/Users/someone";
        ObsInstallation onMac = ObsLocator.Locate(HostResolver.MacOs, string.Empty, n => n == "HOME" ? home : null, f => f == "/Applications/OBS.app/Contents/MacOS/OBS", _ => false,
            _ => "<plist><dict><key>CFBundleShortVersionString</key>\n<string>33.0.3</string><key>CFBundleIdentifier</key><string>com.obsproject.obs-studio</string></dict></plist>");
        checks.Check(onMac.Installed && onMac.Version == "33.0.3" && onMac.ConfigDir == Path.Combine(home, "Library", "Application Support", "obs-studio") && onMac.ProcessName == "OBS",
            "macOS: OBS.app in /Applications, its version from Info.plist, its configuration in Application Support");
        ObsInstallation windowsInstall = ObsLocator.Locate(HostResolver.Windows, string.Empty, n => n switch { "ProgramFiles" => "C:/PF", "APPDATA" => "C:/AD", _ => null },
            f => f == Path.Combine("C:/PF", "obs-studio", "bin", "64bit", "obs64.exe"), _ => false, _ => null);
        checks.Check(windowsInstall.Installed && windowsInstall.ConfigDir == Path.Combine("C:/AD", "obs-studio") && windowsInstall.ProcessName == "obs64", "Windows: obs64.exe under Program Files, configuration in %APPDATA%");
        ObsInstallation flatpak = ObsLocator.Locate(HostResolver.Linux, string.Empty, n => n == "HOME" ? "/home/k" : null,
            f => f == "/var/lib/flatpak/exports/bin/com.obsproject.Studio", _ => false, _ => null);
        checks.Check(flatpak.Installed && flatpak.ConfigDir == "/home/k/.var/app/com.obsproject.Studio/config/obs-studio", "Linux: the Flatpak keeps its configuration in its own folder");
        ObsInstallation missing = ObsLocator.Locate(HostResolver.Linux, string.Empty, _ => null, _ => false, _ => false, _ => null);
        checks.Check(!missing.Installed && missing.Tried.Count >= 3, "not installed: every place looked at is listed");
    }

    private static void ConfigEdit(CheckRunner checks)
    {
        checks.Group("video: ksa-agent.json");
        using (var plain = new TestProject())
        using (var custom = new TestProject(TestProject.DefaultConfig.Replace("\"instance\": \"test\",",
            "\"instance\": \"test\", \"video\": { \"obs\": \"tools/OBS.app\", \"window\": \"  My Game  \", \"ffmpeg\": \"tools/ffmpeg\" },", StringComparison.Ordinal)))
        using (var unknown = new TestProject(TestProject.DefaultConfig.Replace("\"instance\": \"test\",", "\"instance\": \"test\", \"video\": { \"camera\": true },", StringComparison.Ordinal)))
        {
            AgentConfig defaults = ConfigLoader.Load(null, plain.Root, plain.Read);
            AgentConfig chosen = ConfigLoader.Load(null, custom.Root, custom.Read);
            checks.Check(defaults.VideoObs.Length == 0 && defaults.VideoWindow == AgentConfig.DefaultVideoWindow && defaults.VideoFfmpeg.Length == 0,
                "without a video section: OBS and ffmpeg looked for, the game's own window title");
            checks.Check(chosen.VideoObs == custom.PathOf("tools/OBS.app") && chosen.VideoWindow == "My Game" && chosen.VideoFfmpeg == custom.PathOf("tools/ffmpeg"),
                "video.obs and video.ffmpeg are relative to the project; video.window is trimmed");
            checks.Check(Refused(() => ConfigLoader.Load(null, unknown.Root, unknown.Read))?.Code == ErrorCodes.Config, "an unknown key in the video section is refused");
        }

        checks.Group("video setup: the one edit of OBS's configuration");
        using var project = new TestProject();
        var host = new FakeVideoHost(project, null);
        project.VideoHost = host;
        File.WriteAllText(host.WebSocketFile,
            """{"alerts_enabled":false,"auth_required":true,"first_load":false,"server_enabled":false,"server_password":"checks secret","server_port":4466,"extra":{"kept":[1,2]}}""");
        var agent = new Agent(project.Context());
        JsonObject report = agent.VideoSetup(enableWebSocket: false);
        checks.Check((bool?)report["ready"] == false && report["problems"]!.AsArray().Any(p => ((string?)p)!.Contains("--enable-websocket", StringComparison.Ordinal))
            && (int?)report["websocket"]?["port"] == 4466 && (bool?)report["websocket"]?["passwordSet"] == true, "setup reports the server off, its port and that a password is set, and how to switch it on");
        string before = File.ReadAllText(host.WebSocketFile);
        host.Running = true;
        checks.Check(Refused(() => agent.VideoSetup(enableWebSocket: true))?.Code == ErrorCodes.ObsRunning && File.ReadAllText(host.WebSocketFile) == before,
            "--enable-websocket is refused while OBS runs, and the file is left as it was");
        host.Running = false;
        JsonObject enabled = agent.VideoSetup(enableWebSocket: true);
        JsonObject after = JsonNode.Parse(File.ReadAllText(host.WebSocketFile))!.AsObject();
        checks.Check((bool?)after["server_enabled"] == true && after.Count == 7 && (string?)after["server_password"] == Password && (int?)after["server_port"] == 4466
            && (bool?)after["auth_required"] == true && (bool?)after["alerts_enabled"] == false && (bool?)after["first_load"] == false && (int?)after["extra"]?["kept"]?[1] == 2,
            "switching the server on changes server_enabled only; every other key keeps its value");
        checks.Check((string?)enabled["changed"]?["server_enabled"] == "switched on" && (bool?)enabled["websocket"]?["enabled"] == true && (bool?)enabled["ready"] == true,
            "the result says what changed");
        checks.Check(!report.ToJsonString().Contains(Password, StringComparison.Ordinal) && !enabled.ToJsonString().Contains(Password, StringComparison.Ordinal),
            "the password is never part of the result");
        checks.Check(!ObsWebSocketConfig.Enable(host.WebSocketFile) && Refused(() => ObsWebSocketConfig.Enable(project.PathOf("none.json")))?.Code == ErrorCodes.ObsWebSocketDisabled,
            "a second time changes nothing; a missing file is not created");
        (int exit, string output, string errors) = McpChecks.Cli(project, "video", "setup");
        checks.Check(exit == CliApp.ExitOk && (bool?)JsonNode.Parse(output)?["websocket"]?["enabled"] == true && !(output + errors).Contains(Password, StringComparison.Ordinal),
            "video setup on the command line: one document, no password");
        (_, output, errors) = McpChecks.Cli(project, "doctor");
        JsonArray doctor = JsonNode.Parse(output)!["checks"]!.AsArray();
        checks.Check(doctor.Any(c => (string?)c!["name"] == "video:websocket" && (bool?)c["ok"] == true) && doctor.Any(c => (string?)c!["name"] == "video:ffmpeg")
            && !(output + errors).Contains(Password, StringComparison.Ordinal), "doctor reports OBS, its server and ffmpeg as warnings only, without the password");
    }

    private static void StartAndStop(CheckRunner checks)
    {
        checks.Group("video start and stop (empty scene)");
        using var project = new TestProject();
        using var obs = new FakeObs(Password) { AddAudioToNewCollections = true };
        var host = new FakeVideoHost(project, obs);
        project.VideoHost = host;
        var agent = new Agent(project.Context());
        string session = project.Layout.VideoSessionFile;

        JsonObject start = agent.VideoStart(new VideoStartOptions(Fps: 50, Out: "clips/empty.mp4", Empty: true, Size: "641x361"));
        checks.Check(host.Calls.Count == 1 && host.Calls[0].Contains("--minimize-to-tray", StringComparison.Ordinal) && host.Calls[0].EndsWith("--profile ksa-agent --collection ksa-agent", StringComparison.Ordinal),
            "OBS, not running, is started hidden and asked to open on the harness's profile and scene collection", host.Calls.FirstOrDefault());
        checks.Check(obs.CurrentProfile == ObsRecorder.ProfileName && obs.CurrentCollection == ObsRecorder.CollectionName && obs.Recording && (bool?)start["recording"] == true,
            "the harness's own profile and scene collection are created through the API, and it records");
        int collectionAt = obs.Log.IndexOf("collection:ksa-agent");
        int profileAt = obs.Log.IndexOf("profile:ksa-agent");
        checks.Check(collectionAt >= 0 && profileAt > collectionAt, "the scene collection is switched before the profile, so the user's collection never sees the harness's canvas");
        checks.Check(obs.Video == (640, 360, 640, 360, 50, 1), "canvas and output take the size (made even) and the frame rate", obs.Video.ToString());
        string encoder = HostResolver.CurrentOs == HostResolver.MacOs ? "apple_h264" : "x264";
        checks.Check(obs.Parameter("ksa-agent", "SimpleOutput", "RecFormat2") == "fragmented_mp4" && obs.Parameter("ksa-agent", "SimpleOutput", "RecQuality") == "HQ"
            && obs.Parameter("ksa-agent", "SimpleOutput", "RecEncoder") == encoder && obs.Parameter("ksa-agent", "Output", "Mode") == "Simple"
            && !obs.Parameters.Keys.Any(k => k.StartsWith("Untitled/", StringComparison.Ordinal)),
            "output settings go to the harness's profile only: fragmented mp4 for .mp4, high quality, the system's encoder");
        checks.Check(obs.Log.Contains("profile:Untitled") && obs.Log.IndexOf("profile:Untitled") > profileAt, "the profile is loaded again so OBS applies the output settings");
        checks.Check(obs.Collections["ksa-agent"].Inputs.Count == 0 && obs.Collections["ksa-agent"].Special.Count == 0 && (int?)start["inputs"]?["audioInputs"] == 0,
            "the microphone OBS gave the new scene collection is removed; no input is left");
        checks.Check(obs.Collections["Untitled"].Inputs.ContainsKey("User camera") && obs.Collections["Untitled"].Items.Count == 1, "the user's scene collection is not touched");
        checks.Check(obs.RecordDirectory == project.Layout.VideoOutDir && Directory.Exists(project.Layout.VideoOutDir), "OBS records into the home's out/video folder");
        JsonObject saved = JsonNode.Parse(File.ReadAllText(session))!.AsObject();
        checks.Check((string?)saved["previous"]?["profile"] == "Untitled" && (string?)saved["previous"]?["sceneCollection"] == "Untitled" && (bool?)saved["obs"]?["startedByHarness"] == true
            && (bool?)saved["recording"]?["active"] == true, "the session remembers the user's profile and scene collection and that the harness started OBS");
        checks.Check(!File.ReadAllText(session).Contains(Password, StringComparison.Ordinal) && !start.ToJsonString().Contains(Password, StringComparison.Ordinal),
            "neither the result nor the session file holds the password");
        checks.Check(Refused(() => agent.VideoStart(new VideoStartOptions(Empty: true)))?.Code == ErrorCodes.Recording, "a second start while recording is refused");

        JsonObject stop = agent.VideoStop(keepObs: false);
        string moved = project.PathOf("clips/empty.mp4");
        checks.Check(!obs.Recording && (string?)stop["file"]?["path"] == moved && File.Exists(moved) && !File.Exists(obs.LastRecording) && (long?)stop["file"]?["bytes"] == 4096,
            "stop ends the recording and moves the finished file to --out", stop["file"]?.ToJsonString());
        checks.Check(obs.CurrentProfile == "Untitled" && obs.CurrentCollection == "Untitled" && (string?)stop["restored"]?["profile"] == "Untitled",
            "stop switches OBS back to the user's profile and scene collection");
        int profileBack = obs.Log.LastIndexOf("profile:Untitled");
        int collectionBack = obs.Log.LastIndexOf("collection:Untitled");
        checks.Check(profileBack > profileAt && collectionBack > profileBack, "back: the profile first, then the scene collection");
        checks.Check(host.Calls.Count == 2 && host.Calls[1] == "quit" && !host.Running && (bool?)stop["obs"]?["running"] == false, "the OBS the harness started is quit");
        checks.Check(!File.Exists(session), "nothing is left in the session");
        checks.Check(stop["file"]?["probe"] is not null, "without ffprobe the file is still reported, with a note");

        host.Calls.Clear();
        host.Running = true;
        JsonObject recorded = agent.VideoRecord(0.2, new VideoStartOptions(Empty: true), keepObs: false);
        checks.Check(host.Calls.Count == 0 && host.Running && obs.CurrentProfile == "Untitled" && obs.CurrentCollection == "Untitled"
            && (bool?)recorded["obs"]?["startedByHarness"] == false && (string?)recorded["file"]?["path"] == obs.LastRecording,
            "an OBS that was already running is used, switched back, and left running");
        checks.Check(((string?)agent.VideoStop(false)["note"])!.StartsWith("Nothing to stop", StringComparison.Ordinal), "stop with nothing started says so");

        obs.Streaming = true;
        int logged = obs.Log.Count;
        checks.Check(Refused(() => agent.VideoStart(new VideoStartOptions(Empty: true)))?.Code == ErrorCodes.ObsBusy
            && !obs.Log.Skip(logged).Any(l => l.StartsWith("profile:", StringComparison.Ordinal) || l.StartsWith("collection:", StringComparison.Ordinal)) && host.Running,
            "an OBS that streams is left alone: obs_busy, nothing switched, not quit");
        obs.Streaming = false;

        host.Running = false;
        host.WriteWebSocketConfig(enabled: false, obs.Port, Password);
        checks.Check(Refused(() => agent.VideoStart(new VideoStartOptions(Empty: true)))?.Code == ErrorCodes.ObsWebSocketDisabled && host.Calls.Count == 0,
            "the server switched off: obs_websocket_disabled before OBS is started");
        host.WriteWebSocketConfig(enabled: true, obs.Port, "another password");
        checks.Check(Refused(() => agent.VideoStart(new VideoStartOptions(Empty: true)))?.Code == ErrorCodes.ObsAuthFailed && host.Calls.LastOrDefault() == "quit" && !host.Running,
            "a refused password: obs_auth_failed, and the OBS just started is quit again");
        host.Executable = null;
        checks.Check(Refused(() => agent.VideoStart(new VideoStartOptions(Empty: true)))?.Code == ErrorCodes.ObsNotFound, "OBS not installed: obs_not_found");
    }

    private static void FailureHalfWay(CheckRunner checks)
    {
        checks.Group("video start: putting OBS back after a failure half-way");
        using var project = new TestProject();
        using var obs = new FakeObs(Password);
        var host = new FakeVideoHost(project, obs);
        project.VideoHost = host;
        var agent = new Agent(project.Context());
        foreach (string step in new[] { "SetVideoSettings", "StartRecord" })
        {
            host.Calls.Clear();
            obs.Fail[step] = (500, $"{step} refused by the checks");
            AgentException? failed = Refused(() => agent.VideoStart(new VideoStartOptions(Empty: true)));
            obs.Fail.Clear();
            checks.Check(failed?.Code == ErrorCodes.ObsRequestFailed && failed.Message.Contains("refused by the checks", StringComparison.Ordinal),
                $"{step} refused: obs_request_failed with OBS's comment", failed?.Message);
            checks.Check(obs.CurrentProfile == "Untitled" && obs.CurrentCollection == "Untitled" && !obs.Recording && failed?.Details?["cleanup"]?["restored"] is JsonObject,
                $"{step} refused: OBS is back on the user's profile and scene collection, and the error reports it");
            checks.Check(host.Calls.Count == 2 && host.Calls[1] == "quit" && !host.Running && !File.Exists(project.Layout.VideoSessionFile),
                $"{step} refused: the OBS the harness started is quit, and no session is left");
        }

        // OBS opens on the harness's profile and scene collection (they exist now) and a request fails before the
        // harness switches anything itself.
        host.Calls.Clear();
        obs.Fail["GetVersion"] = (500, "GetVersion refused by the checks");
        AgentException? early = Refused(() => agent.VideoStart(new VideoStartOptions(Empty: true)));
        obs.Fail.Clear();
        checks.Check(early?.Code == ErrorCodes.ObsRequestFailed && obs.Log.Contains("started:ksa-agent/ksa-agent") && obs.CurrentProfile == "Untitled"
            && obs.CurrentCollection == "Untitled" && host.Calls.LastOrDefault() == "quit" && !File.Exists(project.Layout.VideoSessionFile),
            "a failure before the harness switched anything: the OBS it opened on its own profile is still switched back and quit");

        // Switching back fails in stop: the OBS the harness started is quit all the same, and the session keeps what
        // is still to be switched back.
        agent.VideoStart(new VideoStartOptions(Empty: true));
        obs.Fail["SetCurrentProfile"] = (500, "SetCurrentProfile refused by the checks");
        host.Calls.Clear();
        AgentException? stopFailed = Refused(() => agent.VideoStop(keepObs: true));
        obs.Fail.Clear();
        checks.Check(stopFailed?.Code == ErrorCodes.ObsRequestFailed && stopFailed.Details?["cleanup"]?["file"] is JsonObject && host.Calls.SequenceEqual(["quit"]) && !host.Running
            && File.ReadAllText(project.Layout.VideoSessionFile).Contains("Untitled", StringComparison.Ordinal),
            "stop that cannot switch back still finishes the file and quits the OBS it started (even with --keep-obs), keeping the rest for later");
        obs.CurrentProfile = "Untitled";
        obs.CurrentCollection = "Untitled";
        File.Delete(project.Layout.VideoSessionFile);

        // A command killed half-way: OBS was left on the harness's profile and scene collection and then quit, so it
        // would open on them; the session still knows the user's.
        obs.Started(["--profile", "ksa-agent", "--collection", "ksa-agent"]);
        obs.CurrentProfile = ObsRecorder.ProfileName;
        obs.CurrentCollection = ObsRecorder.CollectionName;
        File.WriteAllText(project.Layout.VideoSessionFile, """{ "previous": { "profile": "Untitled", "sceneCollection": "Untitled" } }""");
        host.Calls.Clear();
        JsonObject stop = agent.VideoStop(keepObs: false);
        checks.Check(host.Calls.Count == 2 && host.Calls[0].EndsWith("--profile Untitled --collection Untitled", StringComparison.Ordinal) && host.Calls[1] == "quit"
            && obs.CurrentProfile == "Untitled" && obs.CurrentCollection == "Untitled" && stop["restored"] is JsonObject && !File.Exists(project.Layout.VideoSessionFile),
            "stop after a command died half-way: OBS is started on the user's profile and scene collection only to put them back, and quit", string.Join(" | ", host.Calls));
    }

    private static void GameWindow(CheckRunner checks)
    {
        checks.Group("video start: the game's window");
        using var project = new TestProject();
        using var obs = new FakeObs(Password);
        var host = new FakeVideoHost(project, obs);
        project.VideoHost = host;
        var agent = new Agent(project.Context());
        checks.Check(Refused(() => agent.VideoStart(new VideoStartOptions()))?.Code == ErrorCodes.WindowNotFound && host.Calls.Count == 0,
            "the game not running: window_not_found, and OBS is not even started");

        using var bridge = new InProcessBridge(project.Layout.BridgeStateDir);
        string self = Process.GetCurrentProcess().ProcessName;
        string os = HostResolver.CurrentOs;
        CaptureKind kind = CaptureSources.Table.First(k => k.Os == os);
        (string Name, JsonNode Value) game = os switch
        {
            HostResolver.MacOs => ($"[{self}] Kitten Space Agency (KSA) v1.2.3", JsonValue.Create(42)),
            HostResolver.Windows => ($"[{self}.exe]: Kitten Space Agency (KSA) v1.2.3", JsonValue.Create($"Kitten Space Agency (KSA) v1.2.3#3AGLFW30#3A{self}.exe")),
            _ => ("Kitten Space Agency (KSA) v1.2.3", JsonValue.Create("12\r\nKitten Space Agency (KSA) v1.2.3\r\nKSA")),
        };
        obs.Windows.Add(os == HostResolver.Windows ? ("[explorer.exe]: Downloads", JsonValue.Create("Downloads#3ACabinetWClass#3Aexplorer.exe")) : ("[Finder] Downloads", JsonValue.Create(9)));
        checks.Check(Refused(() => agent.VideoStart(new VideoStartOptions()))?.Code == ErrorCodes.WindowNotFound && obs.CurrentProfile == "Untitled" && !host.Running,
            "no game window among those OBS offers: window_not_found, OBS switched back and quit");
        if (os != HostResolver.Linux)
        {
            obs.Windows.Add(os == HostResolver.MacOs
                ? ("[Browser] Kitten Space Agency (KSA) wiki", JsonValue.Create(7))
                : ("[browser.exe]: Kitten Space Agency (KSA) wiki", JsonValue.Create("Kitten Space Agency (KSA) wiki#3Ax#3Abrowser.exe")));
            AgentException? foreign = Refused(() => agent.VideoStart(new VideoStartOptions()));
            checks.Check(foreign?.Code == ErrorCodes.WindowNotFound && foreign.Message.Contains("never recorded", StringComparison.Ordinal) && obs.CurrentCollection == "Untitled",
                "a window with the game's title that belongs to another program is refused");
        }

        obs.Windows.Add(game);
        obs.SourceSize = (1280, 752);
        JsonObject start = agent.VideoStart(new VideoStartOptions(Fps: 60));
        FakeObs.Collection ours = obs.Collections["ksa-agent"];
        (string Kind, JsonObject Settings) input = ours.Inputs.TryGetValue(ObsRecorder.InputName, out var found) ? found : (string.Empty, []);
        checks.Check(ours.Inputs.Count == 1 && input.Kind == kind.Kind && JsonNode.DeepEquals(input.Settings[kind.WindowProperty], game.Value),
            $"exactly one input, a {kind.Kind} pointed at the game's window", input.Settings.ToJsonString());
        checks.Check(kind.CursorSetting is null || input.Settings[kind.CursorSetting]?.GetValue<bool>() == false, "the mouse pointer is not captured");
        checks.Check(obs.Video == (1280, 720, 1280, 720, 60, 1) && (int?)ours.LastTransform?["cropTop"] == 32 && (int?)ours.LastTransform?["boundsWidth"] == 1280
            && (int?)ours.LastTransform?["boundsHeight"] == 720 && (string?)ours.LastTransform?["boundsType"] == "OBS_BOUNDS_SCALE_INNER",
            "the canvas is the game's picture (from the bridge's framebuffer size) and the window's title bar is cropped", ours.LastTransform?.ToJsonString());
        checks.Check((int?)start["source"]?["crop"]?["top"] == 32 && (string?)start["source"]?["window"] == "Kitten Space Agency (KSA) v1.2.3" && (string?)start["source"]?["cursor"] is not null,
            "the result names the window, the crop and the cursor");
        JsonObject stop = agent.VideoStop(keepObs: true);
        checks.Check(obs.CurrentProfile == "Untitled" && host.Running && (string?)stop["obs"]?["note"] is { } note && note.Contains("--keep-obs", StringComparison.Ordinal),
            "--keep-obs leaves the OBS the harness started running");
        JsonObject last = agent.VideoStop(keepObs: false);
        checks.Check(!host.Running && host.Calls.LastOrDefault() == "quit" && !File.Exists(project.Layout.VideoSessionFile) && (bool?)last["obs"]?["running"] == false,
            "a later stop quits it");
    }

    private static void FramesAndCommandLine(CheckRunner checks)
    {
        checks.Group("video frames and the command line");
        using var project = new TestProject();
        var host = new FakeVideoHost(project, null);
        project.VideoHost = host;
        project.WriteFile("clip.mkv", "not really a video");
        var agent = new Agent(project.Context());
        AgentException? missing = Refused(() => agent.VideoFrames(new VideoFramesOptions("clip.mkv", 1, "strip.png")));
        checks.Check(missing?.Code == ErrorCodes.FfmpegMissing && missing.Message.Contains("install", StringComparison.OrdinalIgnoreCase), "no ffmpeg: ffmpeg_missing, with how to install it");
        (int exit, string output, _) = McpChecks.Cli(project, "video", "frames", "clip.mkv", "--at", "1", "--out", "strip.png");
        checks.Check(exit == CliApp.ExitFailed && (string?)JsonNode.Parse(output)?["error"]?["code"] == ErrorCodes.FfmpegMissing, "the same on the command line");
        checks.Check(McpChecks.Cli(project, "video", "frames", "clip.mkv", "--out", "strip.png").Exit == CliApp.ExitUsage
            && McpChecks.Cli(project, "video", "record").Exit == CliApp.ExitUsage && McpChecks.Cli(project, "video", "frames", "clip.mkv", "--at", "1", "--out", "s.png", "--rect", "1,2").Exit == CliApp.ExitUsage
            && McpChecks.Cli(project, "video", "start", "--size", "10x10").Exit == CliApp.ExitUsage && McpChecks.Cli(project, "video", "start", "--out", "a.avi").Exit == CliApp.ExitUsage,
            "missing and malformed options are usage errors");
        (exit, output, _) = McpChecks.Cli(project, "video", "--help");
        checks.Check(exit == CliApp.ExitOk && new[] { "video setup", "video start", "video stop", "video record", "video frames" }.All(c => output.Contains(c, StringComparison.Ordinal)),
            "video --help lists the commands");
        const string initialize = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"checks","version":"1"}}}""";
        List<JsonObject> replies = McpChecks.Serve(project, initialize, """{"jsonrpc":"2.0","method":"notifications/initialized"}""", McpChecks.Request(2, "tools/list"),
            McpChecks.Call(3, "ksa_video_frames", new JsonObject { ["file"] = "clip.mkv", ["at"] = 0.5 }));
        string[] names = [.. replies.First(r => (int?)r["id"] == 2)["result"]!["tools"]!.AsArray().Select(t => (string)t!["name"]!)];
        checks.Check(new[] { "ksa_video_setup", "ksa_video_start", "ksa_video_stop", "ksa_video_record", "ksa_video_frames" }.All(names.Contains), "mcp: the video tools are listed");
        JsonObject frames = replies.First(r => (int?)r["id"] == 3);
        checks.Check((bool?)frames["result"]?["isError"] == true && ((string?)frames["result"]?["content"]?[0]?["text"])!.Contains(ErrorCodes.FfmpegMissing, StringComparison.Ordinal),
            "mcp: ksa_video_frames without ffmpeg is a tool error");
    }
}
