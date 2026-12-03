using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KsaAgent.Protocol;

namespace AgentBridge.Core;

/// <summary>
/// Listens on the loopback interface, authenticates each request with the run's token, and answers it: directly for
/// commands that need no game thread, through the <see cref="Dispatcher"/> for the rest.
/// </summary>
internal sealed class BridgeServer : IDisposable
{
    private readonly CommandRegistry _registry;
    private readonly Dispatcher _dispatcher;
    private readonly string _stateFolder;
    private readonly string _bridgeVersion;
    private readonly string _gameVersion;
    private readonly byte[] _token;
    private readonly CancellationTokenSource _stop = new();
    private TcpListener? _listener;
    private Thread? _acceptThread;

    public BridgeServer(CommandRegistry registry, Dispatcher dispatcher, string stateFolder, string bridgeVersion, string gameVersion)
    {
        _registry = registry;
        _dispatcher = dispatcher;
        _stateFolder = stateFolder;
        _bridgeVersion = bridgeVersion;
        _gameVersion = gameVersion;
        string? fixedToken = Environment.GetEnvironmentVariable(BridgeProtocol.TokenEnv);
        Token = string.IsNullOrWhiteSpace(fixedToken) ? Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant() : fixedToken.Trim();
        _token = Encoding.UTF8.GetBytes(Token);
    }

    public string Token { get; }

    public int Port { get; private set; }

    public string EndpointPath => Path.Combine(_stateFolder, BridgeProtocol.EndpointFile);

    public void Start()
    {
        int port = 0;
        string? fixedPort = Environment.GetEnvironmentVariable(BridgeProtocol.PortEnv);
        if (!string.IsNullOrWhiteSpace(fixedPort) && (!int.TryParse(fixedPort, out port) || port is < 0 or > 65535))
        {
            BridgeLog.Warn($"{BridgeProtocol.PortEnv}='{fixedPort}' is not a port; letting the system choose one.");
            port = 0;
        }

        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;

        Directory.CreateDirectory(_stateFolder);
        var endpoint = new BridgeEndpoint(
            BridgeProtocol.Version,
            IPAddress.Loopback.ToString(),
            Port,
            Token,
            Environment.ProcessId,
            BridgeEndpoint.Timestamp(DateTime.UtcNow),
            _bridgeVersion,
            _gameVersion);
        // Written under another name first, so a controller never reads half a file.
        string temporary = EndpointPath + ".tmp";
        File.WriteAllText(temporary, endpoint.ToJson());
        File.Move(temporary, EndpointPath, overwrite: true);

        _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "agent-bridge accept" };
        _acceptThread.Start();
        BridgeLog.Info($"listening on 127.0.0.1:{Port} (protocol {BridgeProtocol.Version}); endpoint file {EndpointPath}");
    }

    public void Dispose()
    {
        if (_stop.IsCancellationRequested)
        {
            return;
        }

        _stop.Cancel();
        try
        {
            _listener?.Stop();
        }
        catch (SocketException)
        {
            // Already closed.
        }

        try
        {
            if (File.Exists(EndpointPath))
            {
                File.Delete(EndpointPath);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            BridgeLog.Warn($"could not remove {EndpointPath}: {error.Message}");
        }
    }

    private void AcceptLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = _listener!.AcceptTcpClient();
            }
            catch (Exception error) when (error is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                if (!_stop.IsCancellationRequested)
                {
                    BridgeLog.Warn($"accept failed: {error.Message}");
                }

                return;
            }

            var thread = new Thread(() => Serve(client)) { IsBackground = true, Name = "agent-bridge client" };
            thread.Start();
        }
    }

    private void Serve(TcpClient client)
    {
        try
        {
            using (client)
            {
                client.NoDelay = true;
                using NetworkStream stream = client.GetStream();
                var buffer = new byte[16 * 1024];
                var line = new MemoryStream();
                while (!_stop.IsCancellationRequested)
                {
                    int read = stream.Read(buffer, 0, buffer.Length);
                    if (read <= 0)
                    {
                        return;
                    }

                    int start = 0;
                    for (int i = 0; i < read; i++)
                    {
                        if (buffer[i] != (byte)'\n')
                        {
                            continue;
                        }

                        line.Write(buffer, start, i - start);
                        start = i + 1;
                        byte[] reply = Handle(line.GetBuffer().AsSpan(0, (int)line.Length));
                        line.SetLength(0);
                        stream.Write(reply, 0, reply.Length);
                    }

                    line.Write(buffer, start, read - start);
                    if (line.Length > BridgeProtocol.MaxLineBytes)
                    {
                        byte[] reply = Encode(Reply(null, Outcome.Failure(BridgeProtocol.Errors.BadRequest, "The request line is too long."), 0.0));
                        stream.Write(reply, 0, reply.Length);
                        return;
                    }
                }
            }
        }
        catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException)
        {
            // The other side went away; nothing to answer.
        }
        catch (Exception error)
        {
            BridgeLog.Error("connection", error);
        }
    }

    private byte[] Handle(ReadOnlySpan<byte> line)
    {
        long began = Stopwatch.GetTimestamp();
        JsonNode? id = null;
        Outcome outcome;
        try
        {
            if (JsonNode.Parse(line) is not JsonObject request)
            {
                throw new JsonException("not an object");
            }

            id = request["id"]?.DeepClone();
            outcome = Run(request);
        }
        catch (JsonException error)
        {
            outcome = Outcome.Failure(BridgeProtocol.Errors.BadRequest, $"The request is not a JSON object: {error.Message}");
        }
        catch (BridgeException error)
        {
            outcome = Outcome.Failure(error.Code, error.Message);
        }
        catch (Exception error)
        {
            BridgeLog.Error("request", error);
            outcome = Outcome.Failure(BridgeProtocol.Errors.Failed, $"{error.GetType().Name}: {error.Message}");
        }

        return Encode(Reply(id, outcome, Stopwatch.GetElapsedTime(began).TotalMilliseconds));
    }

    private Outcome Run(JsonObject request)
    {
        string? token = request["token"] is JsonValue tokenValue && tokenValue.TryGetValue(out string? t) ? t : null;
        if (token is null || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token), _token))
        {
            return Outcome.Failure(BridgeProtocol.Errors.Unauthorized, "Missing or wrong token; read it from the endpoint file.");
        }

        string? method = request["method"] is JsonValue methodValue && methodValue.TryGetValue(out string? m) ? m : null;
        if (string.IsNullOrEmpty(method))
        {
            return Outcome.Failure(BridgeProtocol.Errors.BadRequest, "'method' is required.");
        }

        if (!_registry.TryGet(method, out CommandInfo info))
        {
            return Outcome.Failure(BridgeProtocol.Errors.UnknownMethod, $"No command named '{method}'. 'bridge.commands' lists them.");
        }

        JsonObject parameters = request["params"] switch
        {
            null => [],
            JsonObject map => (JsonObject)map.DeepClone(),
            _ => throw new BridgeException(BridgeProtocol.Errors.BadRequest, "'params' must be an object."),
        };

        int timeoutMs = BridgeProtocol.DefaultTimeoutMs;
        if (request["timeoutMs"] is JsonValue timeoutValue && timeoutValue.TryGetValue(out double requested) && requested > 0)
        {
            timeoutMs = (int)Math.Min(requested, BridgeProtocol.MaxTimeoutMs);
        }

        var context = new CommandContext(method, parameters);
        if (info.MainThread)
        {
            return _dispatcher.Submit(info, context, TimeSpan.FromMilliseconds(timeoutMs));
        }

        object? value = info.Invoke(context);
        return Outcome.Success(JsonUtil.ToNode(value));
    }

    private JsonObject Reply(JsonNode? id, Outcome outcome, double milliseconds)
    {
        var reply = new JsonObject { ["id"] = id, ["ok"] = outcome.Ok };
        if (outcome.Ok)
        {
            reply["result"] = outcome.Result;
        }
        else
        {
            reply["error"] = new JsonObject { ["code"] = outcome.ErrorCode, ["message"] = outcome.ErrorMessage };
        }

        reply["frame"] = _dispatcher.Frame;
        reply["ms"] = Math.Round(milliseconds, 2);
        return reply;
    }

    private static byte[] Encode(JsonObject reply)
    {
        // The default encoder escapes every non-ASCII character and never writes a raw newline, so the reply is one line.
        string text = reply.ToJsonString(JsonUtil.Compact);
        byte[] bytes = new byte[Encoding.UTF8.GetByteCount(text) + 1];
        Encoding.UTF8.GetBytes(text, bytes);
        bytes[^1] = (byte)'\n';
        return bytes;
    }
}
