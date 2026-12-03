using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KsaAgent.Commands;
using KsaAgent.Processes;
using KsaAgent.Protocol;

namespace KsaAgent.Bridge;

/// <summary>
/// Talks to the in-game bridge: reads the endpoint file the bridge writes into the instance, connects to its
/// loopback port and sends one JSON line per request. One connection is kept for many calls, and replaced when the
/// bridge has restarted (the endpoint file then names another port, token or process).
/// </summary>
internal sealed class BridgeClient : IDisposable
{
    /// <summary>Time added to a request's own limit before the client gives up: the bridge enforces the limit itself.</summary>
    public const int GraceMs = 5_000;

    private const int ConnectTimeoutMs = 3_000;

    private readonly string _endpointFile;
    private readonly MemoryStream _pending = new();
    private BridgeEndpoint _endpoint;
    private TcpClient? _tcp;
    private NetworkStream? _stream;
    private bool _fresh;
    private int _next;

    private BridgeClient(string endpointFile, BridgeEndpoint endpoint)
    {
        _endpointFile = endpointFile;
        _endpoint = endpoint;
    }

    public BridgeEndpoint Endpoint => _endpoint;

    /// <summary>Reads and checks the endpoint file. It connects on the first call.</summary>
    public static BridgeClient Open(string endpointFile) => new(endpointFile, ReadEndpoint(endpointFile));

    /// <summary>
    /// The endpoint the bridge announced, after checking that it is complete, speaks this protocol and belongs to a
    /// process that still runs (a game that crashed leaves its endpoint file behind).
    /// </summary>
    public static BridgeEndpoint ReadEndpoint(string endpointFile)
    {
        string text;
        try
        {
            text = File.ReadAllText(endpointFile);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new AgentException(ErrorCodes.BridgeUnreachable,
                $"There is no bridge endpoint file at {endpointFile}: the game is not running, or the bridge mod has not started yet.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new AgentException(ErrorCodes.BridgeUnreachable, $"The bridge endpoint file {endpointFile} cannot be read: {error.Message}");
        }

        BridgeEndpoint endpoint = BridgeEndpoint.TryParse(text)
            ?? throw new AgentException(ErrorCodes.BridgeUnreachable, $"The bridge endpoint file {endpointFile} is damaged.");
        if (endpoint.Protocol != BridgeProtocol.Version)
        {
            throw new AgentException(ErrorCodes.BridgeUnreachable,
                $"The bridge speaks protocol {endpoint.Protocol} and this controller speaks {BridgeProtocol.Version}; rebuild and redeploy both.");
        }

        if (!ProcessProbe.Exists(endpoint.Pid))
        {
            throw new AgentException(ErrorCodes.BridgeUnreachable,
                $"The bridge endpoint file {endpointFile} is stale: process {endpoint.Pid} is not running.");
        }

        return endpoint;
    }

    /// <summary>
    /// Sends one request and returns the bridge's reply object as it arrived (<c>ok</c>, <c>result</c> or
    /// <c>error</c>, <c>frame</c>, <c>ms</c>). Bridge-side failures come back as replies with <c>ok:false</c>;
    /// only transport failures throw.
    /// </summary>
    /// <exception cref="AgentException">The bridge cannot be reached, did not answer in time, or dropped the connection.</exception>
    public JsonObject Call(string method, JsonObject? parameters = null, int timeoutMs = BridgeProtocol.DefaultTimeoutMs)
    {
        int id = ++_next;
        timeoutMs = Math.Clamp(timeoutMs, 1, BridgeProtocol.MaxTimeoutMs);
        for (int attempt = 0; ; attempt++)
        {
            EnsureConnected();
            bool reused = !_fresh;
            _fresh = false;
            var request = new JsonObject
            {
                ["id"] = id,
                ["token"] = _endpoint.Token,
                ["method"] = method,
                ["params"] = parameters?.DeepClone() ?? new JsonObject(),
                ["timeoutMs"] = timeoutMs,
            };
            byte[] line = Encoding.UTF8.GetBytes(request.ToJsonString() + "\n");
            try
            {
                _stream!.Write(line, 0, line.Length);
            }
            catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException)
            {
                Reset();
                if (attempt == 0 && reused)
                {
                    continue;
                }

                throw new AgentException(ErrorCodes.BridgeDisconnected, $"The connection to the bridge failed while sending '{method}': {error.Message}");
            }

            try
            {
                return ReadReply(id, timeoutMs + GraceMs);
            }
            catch (TimeoutException)
            {
                // A late reply must never be taken for the answer to a later request, so the connection goes.
                Reset();
                throw new AgentException(ErrorCodes.Timeout, $"The bridge did not answer '{method}' within {(timeoutMs + GraceMs) / 1000.0:0.#} s.");
            }
            catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException)
            {
                Reset();
                // A connection kept from before a bridge restart dies on first use: retry once on the new endpoint.
                if (attempt == 0 && reused && EndpointChanged())
                {
                    continue;
                }

                throw new AgentException(ErrorCodes.BridgeDisconnected,
                    $"The bridge closed the connection before answering '{method}' (the game may have exited).");
            }
        }
    }

    public void Dispose() => Reset();

    private void EnsureConnected()
    {
        if (_tcp is not null && (EndpointChanged() || !SocketAlive()))
        {
            Reset();
        }

        if (_tcp is not null)
        {
            return;
        }

        _endpoint = ReadEndpoint(_endpointFile);
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            Task connect = tcp.ConnectAsync(_endpoint.Host, _endpoint.Port);
            if (!connect.Wait(ConnectTimeoutMs))
            {
                throw new TimeoutException();
            }
        }
        catch (Exception error) when (error is AggregateException or SocketException or TimeoutException)
        {
            tcp.Dispose();
            string reason = error is AggregateException { InnerException: { } inner } ? inner.Message : error.Message;
            throw new AgentException(ErrorCodes.BridgeUnreachable, $"Cannot connect to the bridge at {_endpoint.Host}:{_endpoint.Port}: {reason}");
        }

        _tcp = tcp;
        _stream = tcp.GetStream();
        _pending.SetLength(0);
        _fresh = true;
    }

    private bool EndpointChanged()
    {
        try
        {
            BridgeEndpoint? now = BridgeEndpoint.TryParse(File.ReadAllText(_endpointFile));
            return now is null || now.Port != _endpoint.Port || now.Token != _endpoint.Token || now.Pid != _endpoint.Pid;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>False when the other side has closed the connection (readable with nothing to read).</summary>
    private bool SocketAlive()
    {
        try
        {
            Socket socket = _tcp!.Client;
            return !(socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0);
        }
        catch (Exception error) when (error is SocketException or ObjectDisposedException)
        {
            return false;
        }
    }

    private JsonObject ReadReply(int id, int timeoutMs)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        byte[] buffer = new byte[64 * 1024];
        while (true)
        {
            // A reply to an earlier request that timed out on the bridge side is skipped.
            while (TakeLine() is { } line)
            {
                JsonObject? reply = Parse(line);
                if (reply is not null && (reply["id"] is null || (reply["id"] is JsonValue echoed && echoed.TryGetValue(out int got) && got == id)))
                {
                    return reply;
                }
            }

            int remaining = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
            if (remaining <= 0)
            {
                throw new TimeoutException();
            }

            _tcp!.ReceiveTimeout = remaining;
            int read;
            try
            {
                read = _stream!.Read(buffer, 0, buffer.Length);
            }
            catch (IOException error) when (error.InnerException is SocketException { SocketErrorCode: SocketError.TimedOut or SocketError.WouldBlock })
            {
                throw new TimeoutException();
            }

            if (read <= 0)
            {
                throw new IOException("the bridge closed the connection");
            }

            _pending.Write(buffer, 0, read);
            if (_pending.Length > BridgeProtocol.MaxLineBytes * 4L)
            {
                throw new IOException("the bridge sent a reply longer than the protocol allows");
            }
        }
    }

    private byte[]? TakeLine()
    {
        byte[] data = _pending.GetBuffer();
        int length = (int)_pending.Length;
        int newline = Array.IndexOf(data, (byte)'\n', 0, length);
        if (newline < 0)
        {
            return null;
        }

        byte[] line = data[..newline];
        byte[] rest = data[(newline + 1)..length];
        _pending.SetLength(0);
        _pending.Write(rest, 0, rest.Length);
        return line;
    }

    private static JsonObject? Parse(byte[] line)
    {
        try
        {
            return JsonNode.Parse(line) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void Reset()
    {
        _stream?.Dispose();
        _tcp?.Dispose();
        _stream = null;
        _tcp = null;
        _pending.SetLength(0);
    }
}
