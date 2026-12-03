using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KsaAgent.Commands;
using KsaAgent.Common;

namespace KsaAgent.Video;

/// <summary>OBS's answer to one request: whether it succeeded, its status code and comment, and the response data.</summary>
internal sealed record ObsReply(string RequestType, bool Ok, int Code, string? Comment, JsonObject Data)
{
    /// <summary>The failure as the command layer's error, naming the request, the status and OBS's comment.</summary>
    public AgentException ToError(string? context = null) => new(ErrorCodes.ObsRequestFailed,
        $"OBS refused {RequestType}{(context is null ? string.Empty : " (" + context + ")")}: {ObsProtocol.DescribeStatus(Code)}" +
        (string.IsNullOrWhiteSpace(Comment) ? "." : $": {Comment}"),
        new JsonObject { ["obs"] = new JsonObject { ["request"] = RequestType, ["code"] = Code, ["comment"] = Comment } });
}

/// <summary>
/// A client of obs-websocket 5 on the loopback address: connects, identifies (answering the password challenge when
/// OBS asks for one), sends requests and matches each answer to its request by id, and keeps the events it
/// subscribed to so a caller can wait for one. Every wait has a limit, so a modal dialog in OBS or a server that
/// stops answering ends in an error that says so rather than a hang.
/// </summary>
/// <remarks>
/// The password is used only to compute the authentication string and is not kept. Answers are read on a
/// background task; the public methods are synchronous, like the rest of the controller.
/// </remarks>
internal sealed class ObsClient : IDisposable
{
    /// <summary>How long OBS gets to answer one request unless the caller says otherwise.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(20);

    private readonly ClientWebSocket _socket = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> _pending = new(StringComparer.Ordinal);
    private readonly List<JsonObject> _events = [];
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private Task? _reader;
    private int _nextId;
    private volatile string? _closed;

    private ObsClient(int port) => Port = port;

    public int Port { get; }

    /// <summary>The server's obs-websocket version, from its Hello.</summary>
    public string ServerVersion { get; private set; } = string.Empty;

    public int NegotiatedRpcVersion { get; private set; }

    /// <summary>Whether OBS asked for a password.</summary>
    public bool Authenticated { get; private set; }

    /// <summary>Connects to <c>ws://127.0.0.1:&lt;port&gt;</c> and identifies.</summary>
    /// <param name="password">OBS's password, when its configuration has one; used only for the challenge.</param>
    /// <exception cref="AgentException"><see cref="ErrorCodes.ObsUnreachable"/> or <see cref="ErrorCodes.ObsAuthFailed"/>.</exception>
    public static ObsClient Connect(int port, string? password, TimeSpan timeout, int eventSubscriptions = ObsProtocol.EventsConfig | ObsProtocol.EventsOutputs)
    {
        var client = new ObsClient(port);
        try
        {
            client.Open(password, timeout, eventSubscriptions);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Connects, trying again until <paramref name="timeout"/> while nothing listens yet (OBS opens the port a few
    /// seconds after it starts). A wrong password is not retried.
    /// </summary>
    public static ObsClient ConnectWhenReady(int port, string? password, TimeSpan timeout, Func<string?>? stillWorthWaiting = null)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            AgentException last;
            try
            {
                return Connect(port, password, TimeSpan.FromSeconds(10));
            }
            catch (AgentException error) when (error.Code == ErrorCodes.ObsUnreachable)
            {
                last = error;
            }

            if (stillWorthWaiting?.Invoke() is { } reason)
            {
                throw new AgentException(ErrorCodes.ObsUnreachable, reason);
            }

            if (clock.Elapsed >= timeout)
            {
                throw last;
            }

            Thread.Sleep(500);
        }
    }

    /// <summary>
    /// Sends a request and returns OBS's answer, successful or not. While OBS reports it is not ready (it is starting
    /// or changing scene collection) the request is sent again until the time limit.
    /// </summary>
    /// <exception cref="AgentException">No answer in time (<see cref="ErrorCodes.Timeout"/>) or the connection is gone.</exception>
    public ObsReply Send(string requestType, JsonObject? data = null, TimeSpan? timeout = null)
    {
        TimeSpan limit = timeout ?? DefaultTimeout;
        var clock = Stopwatch.StartNew();
        while (true)
        {
            ObsReply reply = SendOnce(requestType, data, limit - clock.Elapsed);
            if (reply.Code != ObsProtocol.StatusNotReady || clock.Elapsed >= limit)
            {
                return reply;
            }

            Thread.Sleep(250);
        }
    }

    /// <summary>Sends a request and returns its response data; any status but success throws <see cref="ErrorCodes.ObsRequestFailed"/>.</summary>
    public JsonObject Request(string requestType, JsonObject? data = null, TimeSpan? timeout = null)
    {
        ObsReply reply = Send(requestType, data, timeout);
        return reply.Ok ? reply.Data : throw reply.ToError();
    }

    /// <summary>A mark in the event list: <see cref="WaitForEvent"/> only looks at events that arrived after it.</summary>
    public int EventMark()
    {
        lock (_events)
        {
            return _events.Count;
        }
    }

    /// <summary>Waits for an event of the type (and, if given, the condition) that arrived after <paramref name="mark"/>.</summary>
    /// <returns>The event's data, or null when none came in time or the connection closed.</returns>
    public JsonObject? WaitForEvent(string eventType, int mark, TimeSpan timeout, Func<JsonObject, bool>? match = null)
    {
        var clock = Stopwatch.StartNew();
        lock (_events)
        {
            int next = mark;
            while (true)
            {
                for (; next < _events.Count; next++)
                {
                    JsonObject candidate = _events[next];
                    if ((string?)candidate["eventType"] == eventType && candidate["eventData"] is JsonObject data && (match is null || match(data)))
                    {
                        return data;
                    }
                }

                TimeSpan left = timeout - clock.Elapsed;
                if (left <= TimeSpan.Zero || _closed is not null)
                {
                    return null;
                }

                Monitor.Wait(_events, left);
            }
        }
    }

    public void Dispose()
    {
        if (_socket.State == WebSocketState.Open)
        {
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", limit.Token).GetAwaiter().GetResult();
            }
            catch (Exception error) when (error is WebSocketException or OperationCanceledException or ObjectDisposedException)
            {
                // Closing is a courtesy; the server copes with a dropped connection.
            }
        }

        _stop.Cancel();
        try
        {
            _reader?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // The reader ends with the connection; how is of no interest here.
        }

        _socket.Dispose();
        Fail("the client was closed");
    }

    private void Open(string? password, TimeSpan timeout, int eventSubscriptions)
    {
        var uri = new Uri(string.Create(CultureInfo.InvariantCulture, $"ws://127.0.0.1:{Port}"));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        limit.CancelAfter(timeout);
        _socket.Options.AddSubProtocol(ObsProtocol.SubProtocol);
        _socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        try
        {
            _socket.ConnectAsync(uri, limit.Token).GetAwaiter().GetResult();
        }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException or HttpRequestException or IOException)
        {
            throw new AgentException(ErrorCodes.ObsUnreachable, $"Nothing answers on {uri}: {Innermost(error)}");
        }

        JsonObject hello = ReceiveDuringHandshake(limit.Token, "Hello")
            ?? throw new AgentException(ErrorCodes.ObsUnreachable, $"OBS closed the connection before saying hello ({CloseDescription()}).");
        if ((int?)hello["op"] != ObsProtocol.OpHello || hello["d"] is not JsonObject helloData)
        {
            throw new AgentException(ErrorCodes.ObsUnreachable, $"{uri} does not speak obs-websocket 5 (its first message was op {(int?)hello["op"]}).");
        }

        ServerVersion = (string?)helloData["obsWebSocketVersion"] ?? string.Empty;
        var identify = new JsonObject { ["rpcVersion"] = ObsProtocol.RpcVersion, ["eventSubscriptions"] = eventSubscriptions };
        if (helloData["authentication"] is JsonObject challenge)
        {
            if (string.IsNullOrEmpty(password))
            {
                throw new AgentException(ErrorCodes.ObsAuthFailed,
                    "OBS asks for a password, and its WebSocket configuration file has none (or another OBS answers on this port).");
            }

            identify["authentication"] = ObsProtocol.Authentication(password, (string?)challenge["salt"] ?? string.Empty, (string?)challenge["challenge"] ?? string.Empty);
            Authenticated = true;
        }

        SendMessage(new JsonObject { ["op"] = ObsProtocol.OpIdentify, ["d"] = identify }, limit.Token);
        JsonObject? identified = ReceiveDuringHandshake(limit.Token, "Identified");
        if (identified is null)
        {
            int code = (int?)_socket.CloseStatus ?? 0;
            throw new AgentException(code == ObsProtocol.CloseAuthenticationFailed ? ErrorCodes.ObsAuthFailed : ErrorCodes.ObsUnreachable,
                code == ObsProtocol.CloseAuthenticationFailed
                    ? "OBS refused the password from its WebSocket configuration file. If the password was changed in OBS while it ran, quit OBS so it saves the file, then try again."
                    : $"OBS closed the connection while identifying ({CloseDescription()}).");
        }

        if ((int?)identified["op"] != ObsProtocol.OpIdentified)
        {
            throw new AgentException(ErrorCodes.ObsUnreachable, $"OBS answered Identify with op {(int?)identified["op"]} instead of Identified.");
        }

        NegotiatedRpcVersion = (int?)identified["d"]?["negotiatedRpcVersion"] ?? ObsProtocol.RpcVersion;
        _reader = Task.Run(ReadLoop);
    }

    private JsonObject? ReceiveDuringHandshake(CancellationToken token, string expected)
    {
        try
        {
            return ReceiveMessage(token);
        }
        catch (OperationCanceledException)
        {
            throw new AgentException(ErrorCodes.ObsUnreachable, $"OBS did not send {expected} in time; something else may be listening on port {Port}.");
        }
        catch (Exception error) when (error is WebSocketException or IOException)
        {
            throw new AgentException(ErrorCodes.ObsUnreachable, $"The connection to OBS failed while waiting for {expected}: {Innermost(error)}");
        }
    }

    /// <summary>One whole text message as JSON, or null when the server closed the connection.</summary>
    private JsonObject? ReceiveMessage(CancellationToken token)
    {
        byte[] buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            WebSocketReceiveResult part = _socket.ReceiveAsync(new ArraySegment<byte>(buffer), token).GetAwaiter().GetResult();
            if (part.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            message.Write(buffer, 0, part.Count);
            if (part.EndOfMessage)
            {
                break;
            }
        }

        try
        {
            return JsonNode.Parse(message.ToArray()) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void ReadLoop()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                JsonObject? message = ReceiveMessage(_stop.Token);
                if (message is null)
                {
                    if (_socket.State is WebSocketState.CloseReceived or WebSocketState.Closed)
                    {
                        break;
                    }

                    continue;
                }

                switch ((int?)message["op"])
                {
                    case ObsProtocol.OpRequestResponse:
                        string? id = (string?)message["d"]?["requestId"];
                        if (id is not null && _pending.TryRemove(id, out TaskCompletionSource<JsonObject>? waiter))
                        {
                            waiter.TrySetResult((JsonObject)message["d"]!);
                        }

                        break;
                    case ObsProtocol.OpEvent when message["d"] is JsonObject data:
                        lock (_events)
                        {
                            _events.Add(data);
                            Monitor.PulseAll(_events);
                        }

                        break;
                }
            }

            Fail($"OBS closed the connection ({CloseDescription()})");
        }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            Fail(_stop.IsCancellationRequested ? "the client was closed" : $"the connection to OBS broke: {Innermost(error)}");
        }
    }

    private ObsReply SendOnce(string requestType, JsonObject? data, TimeSpan timeout)
    {
        if (_closed is { } why)
        {
            throw new AgentException(ErrorCodes.ObsUnreachable, $"Cannot send {requestType}: {why}.");
        }

        string id = Interlocked.Increment(ref _nextId).ToString(CultureInfo.InvariantCulture);
        var waiter = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = waiter;
        var request = new JsonObject { ["requestType"] = requestType, ["requestId"] = id };
        if (data is not null)
        {
            request["requestData"] = data.DeepClone();
        }

        try
        {
            using var limit = new CancellationTokenSource(timeout > TimeSpan.Zero ? timeout : TimeSpan.FromMilliseconds(1));
            SendMessage(new JsonObject { ["op"] = ObsProtocol.OpRequest, ["d"] = request }, limit.Token);
        }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            _pending.TryRemove(id, out _);
            throw new AgentException(ErrorCodes.ObsUnreachable, $"Could not send {requestType} to OBS: {Innermost(error)}");
        }

        bool answered;
        try
        {
            answered = waiter.Task.Wait(timeout > TimeSpan.Zero ? timeout : TimeSpan.Zero);
        }
        catch (AggregateException error)
        {
            throw error.InnerException as AgentException ?? new AgentException(ErrorCodes.ObsUnreachable, Innermost(error));
        }

        if (!answered)
        {
            _pending.TryRemove(id, out _);
            throw new AgentException(ErrorCodes.Timeout,
                $"OBS did not answer {requestType} within {timeout.TotalSeconds:0} s. A dialog in OBS (or a permission prompt from the system) may be " +
                "waiting for someone to answer it; look at the OBS window.");
        }

        JsonObject response = waiter.Task.Result;
        JsonObject status = response["requestStatus"] as JsonObject ?? [];
        return new ObsReply(
            requestType,
            (bool?)status["result"] == true,
            (int?)status["code"] ?? 0,
            (string?)status["comment"],
            response["responseData"]?.DeepClone() as JsonObject ?? []);
    }

    private void SendMessage(JsonObject message, CancellationToken token)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(JsonText.ToCompact(message));
        _sendGate.Wait(token);
        try
        {
            _socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, token).GetAwaiter().GetResult();
        }
        finally
        {
            _sendGate.Release();
        }
    }

    /// <summary>Ends every waiting request with the reason, and wakes event waiters.</summary>
    private void Fail(string reason)
    {
        _closed ??= reason;
        foreach (string id in _pending.Keys)
        {
            if (_pending.TryRemove(id, out TaskCompletionSource<JsonObject>? waiter))
            {
                waiter.TrySetException(new AgentException(ErrorCodes.ObsUnreachable, $"No answer from OBS: {reason}."));
            }
        }

        lock (_events)
        {
            Monitor.PulseAll(_events);
        }
    }

    private string CloseDescription()
    {
        int? code = (int?)_socket.CloseStatus;
        return code is int value ? ObsProtocol.DescribeClose(value) + (string.IsNullOrEmpty(_socket.CloseStatusDescription) ? string.Empty : $": {_socket.CloseStatusDescription}") : "no close code";
    }

    private static string Innermost(Exception error)
    {
        Exception inner = error;
        while (inner.InnerException is not null)
        {
            inner = inner.InnerException;
        }

        return inner.Message;
    }
}
