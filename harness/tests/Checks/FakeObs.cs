using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AgentBridge.Core;
using KsaAgent.Commands;
using KsaAgent.Common;
using KsaAgent.Configuration;
using KsaAgent.Video;

namespace KsaAgent.Checks;

/// <summary>
/// An obs-websocket 5 server in this process: the HTTP upgrade done by hand on a TCP listener, then the protocol's
/// Hello, Identify (with its own implementation of the authentication string, so the client's is checked against
/// something independent), requests, responses and events. Behind it a small model of OBS: profiles and their
/// parameters, scene collections with inputs, scene items and special (global audio) inputs, the canvas, and the
/// record output. Failures can be injected per request type.
/// </summary>
internal sealed class FakeObs : IDisposable
{
    public const string Salt = "lM1GncleQOaCu9lT1yeUZhFYnqhsLLP1G5lAGo3ixaI=";
    public const string Challenge = "+IxH4CnCiqpX1rM9scsNynZzbOe4KhDeYcTNS3PDaeY=";

    private readonly TcpListener _listener;
    private readonly Thread _acceptor;
    private readonly object _gate = new();
    private volatile bool _stopped;

    public FakeObs(string? password)
    {
        Password = password;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Collections["Untitled"] = NewCollection();
        Collections["Untitled"].Inputs["User camera"] = ("av_capture_input", new JsonObject());
        Collections["Untitled"].Items.Add((1, "User camera"));
        _acceptor = new Thread(Accept) { IsBackground = true, Name = "fake obs" };
        _acceptor.Start();
    }

    public int Port { get; }

    public string? Password { get; }

    public sealed class Collection
    {
        public Dictionary<string, (string Kind, JsonObject Settings)> Inputs { get; } = new(StringComparer.Ordinal);

        public List<(int Id, string Source)> Items { get; } = [];

        public Dictionary<string, string?> Special { get; } = new(StringComparer.Ordinal);

        public int NextItemId { get; set; } = 10;

        public JsonObject? LastTransform { get; set; }
    }

    public List<string> Profiles { get; } = ["Untitled"];

    public string CurrentProfile { get; set; } = "Untitled";

    public Dictionary<string, Collection> Collections { get; } = new(StringComparer.Ordinal);

    public string CurrentCollection { get; set; } = "Untitled";

    /// <summary>"profile/Category/Name" to value.</summary>
    public Dictionary<string, string> Parameters { get; } = new(StringComparer.Ordinal);

    public List<string> Kinds { get; } = [.. CaptureSources.Table.Where(k => k.Os == HostResolver.CurrentOs).Select(k => k.Kind), "coreaudio_input_capture", "color_source_v3"];

    /// <summary>The windows the capture input's list property offers.</summary>
    public List<(string Name, JsonNode Value)> Windows { get; } = [];

    /// <summary>The size the capture source reports once it points at a window.</summary>
    public (int Width, int Height) SourceSize { get; set; } = (1280, 752);

    public (int BaseWidth, int BaseHeight, int OutputWidth, int OutputHeight, int FpsNumerator, int FpsDenominator) Video { get; set; } = (1920, 1080, 1920, 1080, 30, 1);

    public string RecordDirectory { get; set; } = string.Empty;

    public bool Recording { get; set; }

    public bool Streaming { get; set; }

    /// <summary>OBS's own habit of giving a new scene collection global audio devices; the harness must remove them.</summary>
    public bool AddAudioToNewCollections { get; set; }

    /// <summary>Request types that fail, every time, with the code and comment given.</summary>
    public Dictionary<string, (int Code, string Comment)> Fail { get; } = new(StringComparer.Ordinal);

    /// <summary>How many of the next requests are answered "not ready" (207) first.</summary>
    public int NotReady { get; set; }

    /// <summary>Requests in the order they arrived, with the switches as "profile:x" and "collection:x".</summary>
    public List<string> Log { get; } = [];

    public int Connections { get; private set; }

    public string? LastIdentifyAuthentication { get; private set; }

    public Collection Current => Collections[CurrentCollection];

    public static Collection NewCollection() => new();

    /// <summary>What OBS does with <c>--profile</c> and <c>--collection</c> at start: open on them when they exist.</summary>
    public void Started(IReadOnlyList<string> arguments)
    {
        lock (_gate)
        {
            for (int i = 0; i + 1 < arguments.Count; i++)
            {
                if (arguments[i] == "--profile" && Profiles.Contains(arguments[i + 1]))
                {
                    CurrentProfile = arguments[i + 1];
                }
                else if (arguments[i] == "--collection" && Collections.ContainsKey(arguments[i + 1]))
                {
                    CurrentCollection = arguments[i + 1];
                }
            }

            Log.Add($"started:{CurrentProfile}/{CurrentCollection}");
        }
    }

    public string Parameter(string profile, string category, string name) =>
        Parameters.TryGetValue($"{profile}/{category}/{name}", out string? value) ? value : string.Empty;

    /// <summary>The authentication string, written out here independently of the controller's.</summary>
    public static string Expected(string password, string salt, string challenge)
    {
        string secret = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(password + salt)));
        return Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(secret + challenge)));
    }

    public void Dispose()
    {
        _stopped = true;
        _listener.Stop();
        _acceptor.Join(TimeSpan.FromSeconds(5));
    }

    private void Accept()
    {
        while (!_stopped)
        {
            TcpClient tcp;
            try
            {
                tcp = _listener.AcceptTcpClient();
            }
            catch (Exception error) when (error is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }

            new Thread(() => Serve(tcp)) { IsBackground = true, Name = "fake obs connection" }.Start();
        }
    }

    private void Serve(TcpClient tcp)
    {
        using (tcp)
        {
            try
            {
                NetworkStream stream = tcp.GetStream();
                var header = new StringBuilder();
                while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                {
                    int b = stream.ReadByte();
                    if (b < 0)
                    {
                        return;
                    }

                    header.Append((char)b);
                }

                string? key = null;
                bool subProtocol = false;
                foreach (string line in header.ToString().Split("\r\n"))
                {
                    int colon = line.IndexOf(':', StringComparison.Ordinal);
                    if (colon <= 0)
                    {
                        continue;
                    }

                    string name = line[..colon].Trim();
                    string value = line[(colon + 1)..].Trim();
                    if (name.Equals("Sec-WebSocket-Key", StringComparison.OrdinalIgnoreCase))
                    {
                        key = value;
                    }
                    else if (name.Equals("Sec-WebSocket-Protocol", StringComparison.OrdinalIgnoreCase))
                    {
                        subProtocol = value.Split(',').Any(p => p.Trim() == ObsProtocol.SubProtocol);
                    }
                }

                if (key is null)
                {
                    return;
                }

                string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                string response = "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                    $"Sec-WebSocket-Accept: {accept}\r\n" + (subProtocol ? $"Sec-WebSocket-Protocol: {ObsProtocol.SubProtocol}\r\n" : string.Empty) + "\r\n";
                stream.Write(Encoding.ASCII.GetBytes(response));
                using WebSocket socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions
                {
                    IsServer = true,
                    SubProtocol = subProtocol ? ObsProtocol.SubProtocol : null,
                    KeepAliveInterval = TimeSpan.Zero,
                });
                lock (_gate)
                {
                    Connections++;
                }

                Session(socket);
            }
            catch (Exception error) when (error is IOException or WebSocketException or ObjectDisposedException or OperationCanceledException)
            {
                // The client went away; nothing to clean up.
            }
        }
    }

    private void Session(WebSocket socket)
    {
        var sendGate = new object();
        void Send(JsonObject message)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(message.ToJsonString());
            lock (sendGate)
            {
                socket.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None).GetAwaiter().GetResult();
            }
        }

        var hello = new JsonObject { ["obsWebSocketVersion"] = "5.99.0-fake", ["rpcVersion"] = 1 };
        if (Password is not null)
        {
            hello["authentication"] = new JsonObject { ["challenge"] = Challenge, ["salt"] = Salt };
        }

        Send(new JsonObject { ["op"] = 0, ["d"] = hello });
        JsonObject? identify = Receive(socket);
        if (identify is null || (int?)identify["op"] != 1)
        {
            socket.CloseOutputAsync((WebSocketCloseStatus)4007, "Not identified.", CancellationToken.None).GetAwaiter().GetResult();
            return;
        }

        LastIdentifyAuthentication = (string?)identify["d"]?["authentication"];
        if (Password is not null && LastIdentifyAuthentication != Expected(Password, Salt, Challenge))
        {
            socket.CloseOutputAsync((WebSocketCloseStatus)4009, "Authentication failed.", CancellationToken.None).GetAwaiter().GetResult();
            return;
        }

        Send(new JsonObject { ["op"] = 2, ["d"] = new JsonObject { ["negotiatedRpcVersion"] = 1 } });
        while (!_stopped)
        {
            JsonObject? message = Receive(socket);
            if (message is null)
            {
                return;
            }

            if ((int?)message["op"] != 6 || message["d"] is not JsonObject request)
            {
                continue;
            }

            string type = (string?)request["requestType"] ?? string.Empty;
            string id = (string?)request["requestId"] ?? string.Empty;
            JsonObject data = request["requestData"] as JsonObject ?? [];
            if (type == "Echo")
            {
                // Answered from another thread after a delay, so answers can overtake each other.
                int delay = (int?)data["delayMs"] ?? 0;
                _ = Task.Run(() =>
                {
                    Thread.Sleep(delay);
                    Send(Response(type, id, 100, null, data.DeepClone().AsObject()));
                });
                continue;
            }

            var events = new List<JsonObject>();
            JsonObject reply;
            lock (_gate)
            {
                Log.Add(type);
                if (NotReady > 0)
                {
                    NotReady--;
                    reply = Response(type, id, 207, "OBS is not ready to perform the request.", null);
                }
                else if (Fail.TryGetValue(type, out (int Code, string Comment) failure))
                {
                    reply = Response(type, id, failure.Code, failure.Comment, null);
                }
                else
                {
                    (int code, string? comment, JsonObject? result) = Handle(type, data, events);
                    reply = Response(type, id, code, comment, result);
                }
            }

            Send(reply);
            foreach (JsonObject e in events)
            {
                Send(new JsonObject { ["op"] = 5, ["d"] = e });
            }
        }
    }

    private static JsonObject Response(string type, string id, int code, string? comment, JsonObject? data)
    {
        var status = new JsonObject { ["result"] = code == 100, ["code"] = code };
        if (comment is not null)
        {
            status["comment"] = comment;
        }

        var d = new JsonObject { ["requestType"] = type, ["requestId"] = id, ["requestStatus"] = status };
        if (data is not null)
        {
            d["responseData"] = data;
        }

        return new JsonObject { ["op"] = 7, ["d"] = d };
    }

    private static JsonObject? Receive(WebSocket socket)
    {
        byte[] buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            WebSocketReceiveResult part = socket.ReceiveAsync(buffer, CancellationToken.None).GetAwaiter().GetResult();
            if (part.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            message.Write(buffer, 0, part.Count);
            if (part.EndOfMessage)
            {
                return JsonNode.Parse(message.ToArray()) as JsonObject;
            }
        }
    }

    private static JsonObject Event(string type, JsonObject data) => new() { ["eventType"] = type, ["eventIntent"] = 64, ["eventData"] = data };

    private (int Code, string? Comment, JsonObject? Data) Handle(string type, JsonObject data, List<JsonObject> events)
    {
        (int, string?, JsonObject?) Ok(JsonObject? result = null) => (100, null, result ?? []);
        (int, string?, JsonObject?) NotFound(string what) => (600, $"No {what} was found.", null);
        string? Str(string name) => (string?)data[name];
        Collection current = Current;
        switch (type)
        {
            case "GetVersion":
                return Ok(new JsonObject { ["obsVersion"] = "30.0.0-fake", ["obsWebSocketVersion"] = "5.99.0-fake", ["rpcVersion"] = 1, ["platformDescription"] = "checks" });
            case "GetRecordStatus":
                return Ok(new JsonObject { ["outputActive"] = Recording, ["outputPaused"] = false, ["outputDuration"] = Recording ? 1500 : 0 });
            case "GetStreamStatus":
                return Ok(new JsonObject { ["outputActive"] = Streaming });
            case "GetReplayBufferStatus":
                return (604, "Replay buffer is not available.", null);
            case "GetVirtualCamStatus":
                return Ok(new JsonObject { ["outputActive"] = false });
            case "GetProfileList":
                return Ok(new JsonObject { ["currentProfileName"] = CurrentProfile, ["profiles"] = JsonText.Strings(Profiles) });
            case "GetSceneCollectionList":
                return Ok(new JsonObject { ["currentSceneCollectionName"] = CurrentCollection, ["sceneCollections"] = JsonText.Strings(Collections.Keys) });
            case "CreateProfile":
            case "SetCurrentProfile":
            {
                string name = Str("profileName") ?? string.Empty;
                bool exists = Profiles.Contains(name);
                if (type == "CreateProfile" && exists)
                {
                    return (601, "A profile already exists by that name.", null);
                }

                if (type == "SetCurrentProfile" && !exists)
                {
                    return NotFound("profile");
                }

                if (!exists)
                {
                    Profiles.Add(name);
                }

                CurrentProfile = name;
                Log.Add("profile:" + name);
                return Ok();
            }

            case "CreateSceneCollection":
            case "SetCurrentSceneCollection":
            {
                string name = Str("sceneCollectionName") ?? string.Empty;
                bool exists = Collections.ContainsKey(name);
                if (type == "CreateSceneCollection" && exists)
                {
                    return (601, "A scene collection already exists by that name.", null);
                }

                if (type == "SetCurrentSceneCollection" && !exists)
                {
                    return NotFound("scene collection");
                }

                if (!exists)
                {
                    Collection fresh = NewCollection();
                    if (AddAudioToNewCollections)
                    {
                        fresh.Inputs["Mic/Aux"] = ("coreaudio_input_capture", new JsonObject());
                        fresh.Special["mic1"] = "Mic/Aux";
                    }

                    Collections[name] = fresh;
                }

                CurrentCollection = name;
                Log.Add("collection:" + name);
                return Ok();
            }

            case "GetProfileParameter":
            {
                string key = $"{CurrentProfile}/{Str("parameterCategory")}/{Str("parameterName")}";
                return Ok(new JsonObject { ["parameterValue"] = Parameters.TryGetValue(key, out string? value) ? value : null, ["defaultParameterValue"] = null });
            }

            case "SetProfileParameter":
                Parameters[$"{CurrentProfile}/{Str("parameterCategory")}/{Str("parameterName")}"] = Str("parameterValue") ?? string.Empty;
                return Ok();
            case "GetCurrentProgramScene":
                return Ok(new JsonObject { ["sceneName"] = "Scene", ["currentProgramSceneName"] = "Scene" });
            case "GetInputKindList":
                return Ok(new JsonObject { ["inputKinds"] = JsonText.Strings(Kinds) });
            case "GetInputList":
                return Ok(new JsonObject
                {
                    ["inputs"] = new JsonArray([.. current.Inputs.Select(i => (JsonNode)new JsonObject { ["inputName"] = i.Key, ["inputKind"] = i.Value.Kind, ["unversionedInputKind"] = i.Value.Kind })]),
                });
            case "GetSpecialInputs":
            {
                var special = new JsonObject();
                foreach (string slot in new[] { "desktop1", "desktop2", "mic1", "mic2", "mic3", "mic4" })
                {
                    special[slot] = current.Special.TryGetValue(slot, out string? name) ? name : null;
                }

                return Ok(special);
            }

            case "RemoveInput":
            {
                string name = Str("inputName") ?? string.Empty;
                if (!current.Inputs.Remove(name))
                {
                    return NotFound("input");
                }

                current.Items.RemoveAll(i => i.Source == name);
                foreach (string slot in current.Special.Where(s => s.Value == name).Select(s => s.Key).ToList())
                {
                    current.Special.Remove(slot);
                }

                return Ok();
            }

            case "GetSceneItemList":
                return Ok(new JsonObject
                {
                    ["sceneItems"] = new JsonArray([.. current.Items.Select(i => (JsonNode)new JsonObject { ["sceneItemId"] = i.Id, ["sourceName"] = i.Source })]),
                });
            case "RemoveSceneItem":
                return current.Items.RemoveAll(i => i.Id == (int?)data["sceneItemId"]) > 0 ? Ok() : NotFound("scene item");
            case "CreateInput":
            {
                string name = Str("inputName") ?? string.Empty;
                if (current.Inputs.ContainsKey(name))
                {
                    return (601, "An input already exists by that name.", null);
                }

                if (!Kinds.Contains(Str("inputKind") ?? string.Empty))
                {
                    return (605, "Your specified input kind is not supported by OBS.", null);
                }

                current.Inputs[name] = (Str("inputKind")!, data["inputSettings"]?.DeepClone() as JsonObject ?? []);
                int id = current.NextItemId++;
                current.Items.Add((id, name));
                return Ok(new JsonObject { ["inputUuid"] = Guid.NewGuid().ToString(), ["sceneItemId"] = id });
            }

            case "SetInputSettings":
            {
                string name = Str("inputName") ?? string.Empty;
                if (!current.Inputs.TryGetValue(name, out (string Kind, JsonObject Settings) input))
                {
                    return NotFound("input");
                }

                JsonObject settings = (bool?)data["overlay"] == false ? [] : input.Settings;
                foreach ((string key, JsonNode? value) in data["inputSettings"] as JsonObject ?? [])
                {
                    settings[key] = value?.DeepClone();
                }

                current.Inputs[name] = (input.Kind, settings);
                return Ok();
            }

            case "GetSceneItemId":
            {
                int? id = current.Items.Where(i => i.Source == Str("sourceName")).Select(i => (int?)i.Id).FirstOrDefault();
                return id is null ? NotFound("scene item") : Ok(new JsonObject { ["sceneItemId"] = id });
            }

            case "SetSceneItemEnabled":
                return Ok();
            case "CreateSceneItem":
            {
                int id = current.NextItemId++;
                current.Items.Add((id, Str("sourceName") ?? string.Empty));
                return Ok(new JsonObject { ["sceneItemId"] = id });
            }

            case "GetInputPropertiesListPropertyItems":
                return Ok(new JsonObject
                {
                    ["propertyItems"] = new JsonArray([.. Windows.Select(w => (JsonNode)new JsonObject { ["itemName"] = w.Name, ["itemEnabled"] = true, ["itemValue"] = w.Value.DeepClone() })]),
                });
            case "GetSceneItemTransform":
            {
                string? source = current.Items.Where(i => i.Id == (int?)data["sceneItemId"]).Select(i => i.Source).FirstOrDefault();
                if (source is null)
                {
                    return NotFound("scene item");
                }

                JsonObject settings = current.Inputs[source].Settings;
                bool pointed = Windows.Any(w => CaptureSources.Table.Any(k => settings[k.WindowProperty] is JsonNode chosen && JsonNode.DeepEquals(chosen, w.Value)));
                return Ok(new JsonObject
                {
                    ["sceneItemTransform"] = new JsonObject { ["sourceWidth"] = pointed ? SourceSize.Width : 0, ["sourceHeight"] = pointed ? SourceSize.Height : 0 },
                });
            }

            case "SetSceneItemTransform":
                current.LastTransform = data["sceneItemTransform"]?.DeepClone() as JsonObject;
                return Ok();
            case "SetVideoSettings":
                if (Recording)
                {
                    return (500, "Video settings cannot be changed while an output is active.", null);
                }

                Video = ((int?)data["baseWidth"] ?? Video.BaseWidth, (int?)data["baseHeight"] ?? Video.BaseHeight, (int?)data["outputWidth"] ?? Video.OutputWidth,
                    (int?)data["outputHeight"] ?? Video.OutputHeight, (int?)data["fpsNumerator"] ?? Video.FpsNumerator, (int?)data["fpsDenominator"] ?? Video.FpsDenominator);
                return Ok();
            case "GetVideoSettings":
                return Ok(new JsonObject
                {
                    ["baseWidth"] = Video.BaseWidth, ["baseHeight"] = Video.BaseHeight, ["outputWidth"] = Video.OutputWidth, ["outputHeight"] = Video.OutputHeight,
                    ["fpsNumerator"] = Video.FpsNumerator, ["fpsDenominator"] = Video.FpsDenominator,
                });
            case "SetRecordDirectory":
                RecordDirectory = Str("recordDirectory") ?? string.Empty;
                return Ok();
            case "StartRecord":
            {
                if (Recording)
                {
                    return (500, "The record output is already running.", null);
                }

                Recording = true;
                string file = Path.Combine(RecordDirectory, "ksa-agent-fake." + (Parameter(CurrentProfile, "SimpleOutput", "RecFormat2") is { Length: > 0 } format ? format.Replace("fragmented_", string.Empty, StringComparison.Ordinal) : "mkv"));
                Directory.CreateDirectory(RecordDirectory);
                File.WriteAllBytes(file, new byte[4096]);
                events.Add(Event("RecordStateChanged", new JsonObject { ["outputActive"] = false, ["outputState"] = "OBS_WEBSOCKET_OUTPUT_STARTING", ["outputPath"] = null }));
                events.Add(Event("RecordStateChanged", new JsonObject { ["outputActive"] = true, ["outputState"] = "OBS_WEBSOCKET_OUTPUT_STARTED", ["outputPath"] = file }));
                LastRecording = file;
                return Ok();
            }

            case "StopRecord":
                if (!Recording)
                {
                    return (501, "The record output is not running.", null);
                }

                Recording = false;
                events.Add(Event("RecordStateChanged", new JsonObject { ["outputActive"] = false, ["outputState"] = "OBS_WEBSOCKET_OUTPUT_STOPPING", ["outputPath"] = null }));
                events.Add(Event("RecordStateChanged", new JsonObject { ["outputActive"] = false, ["outputState"] = "OBS_WEBSOCKET_OUTPUT_STOPPED", ["outputPath"] = LastRecording }));
                return Ok(new JsonObject { ["outputPath"] = LastRecording });
            default:
                return (204, "Your request type is not valid.", null);
        }
    }

    public string? LastRecording { get; private set; }
}

/// <summary>
/// The system as the video commands see it, for the checks: an OBS "installed" in the throw-away project, whose
/// process is this checks process while it "runs", whose start and quit are recorded, and ffmpeg found or not at will.
/// </summary>
internal sealed class FakeVideoHost : IVideoHost
{
    private static readonly ObsProcess Self = new(Environment.ProcessId, Process.GetCurrentProcess().StartTime.ToUniversalTime());

    public FakeVideoHost(TestProject project, FakeObs? obs, string password = "checks secret")
    {
        Obs = obs;
        ConfigDir = project.PathOf("obs config");
        Executable = project.PathOf("obs/obs");
        Directory.CreateDirectory(Path.GetDirectoryName(WebSocketFile)!);
        if (obs is not null)
        {
            WriteWebSocketConfig(enabled: true, obs.Port, password);
        }

        project.WriteFile("obs config/user.ini", "[General]\nName=x\n\n[Basic]\nProfile=Untitled\nProfileDir=Untitled\nSceneCollection=Untitled\nSceneCollectionFile=Untitled.json\n");
    }

    public FakeObs? Obs { get; }

    public string ConfigDir { get; }

    public string? Executable { get; set; }

    public bool Running { get; set; }

    public string? Ffmpeg { get; set; }

    public List<string> Calls { get; } = [];

    public string WebSocketFile => Path.Combine(ConfigDir, "plugin_config", "obs-websocket", "config.json");

    public void WriteWebSocketConfig(bool enabled, int port, string? password)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(WebSocketFile)!);
        var json = new JsonObject
        {
            ["alerts_enabled"] = false,
            ["auth_required"] = password is not null,
            ["first_load"] = false,
            ["server_enabled"] = enabled,
            ["server_password"] = password ?? string.Empty,
            ["server_port"] = port,
        };
        File.WriteAllText(WebSocketFile, json.ToJsonString());
    }

    public ObsInstallation Locate(string configured) =>
        new(HostResolver.CurrentOs, null, Executable, "30.0.0-fake", null, ConfigDir, "obs", "checks", [Executable ?? "nowhere"]);

    public ObsProcess? FindRunning(ObsInstallation obs) => Running ? Self : null;

    public ObsProcess Start(ObsInstallation obs, IReadOnlyList<string> arguments, string logFile, ProgressLog log)
    {
        Calls.Add("start " + string.Join(" ", arguments));
        Running = true;
        Obs?.Started(arguments);
        return Self;
    }

    public string Quit(ObsInstallation obs, ObsProcess process, TimeSpan timeout, ProgressLog log)
    {
        Calls.Add("quit");
        Running = false;
        return "quit";
    }

    public bool SupportsArgument(ObsInstallation obs, string argument) => false;

    public string? FindTool(string name, string configured) => Ffmpeg is null ? null : Path.Combine(Path.GetDirectoryName(Ffmpeg)!, name);
}

/// <summary>Stand-in for the game layer's <c>window.get</c>: the size of the game's framebuffer.</summary>
internal static class VideoStandIns
{
    [BridgeCommand("window.get", "Stand-in: the game window's framebuffer size.")]
    private static object Window(CommandContext context) => new JsonObject { ["framebufferWidth"] = 1280, ["framebufferHeight"] = 720 };
}
