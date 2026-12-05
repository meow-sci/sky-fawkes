using System.Security.Cryptography;
using System.Text;

namespace KsaAgent.Video;

/// <summary>
/// The parts of the obs-websocket 5 protocol (RPC version 1) the harness uses: message operations, event
/// subscription bits, request status codes and the authentication string.
/// </summary>
/// <remarks>
/// A session is: the server sends Hello (op 0), with <c>authentication {challenge, salt}</c> when it requires a
/// password; the client answers Identify (op 1) with <c>rpcVersion</c> and, if asked, the authentication string; the
/// server confirms with Identified (op 2) or closes the connection (4009 when the password is wrong). Requests are
/// op 6 <c>{requestType, requestId, requestData}</c> and are answered by op 7 with the same <c>requestId</c> and a
/// <c>requestStatus {result, code, comment}</c>; events are op 5.
/// </remarks>
internal static class ObsProtocol
{
    public const int RpcVersion = 1;

    /// <summary>The JSON flavour of the protocol (the server's default; named so no other is negotiated).</summary>
    public const string SubProtocol = "obswebsocket.json";

    public const int OpHello = 0;
    public const int OpIdentify = 1;
    public const int OpIdentified = 2;
    public const int OpEvent = 5;
    public const int OpRequest = 6;
    public const int OpRequestResponse = 7;

    /// <summary>Events of the configuration: scene collection and profile changes.</summary>
    public const int EventsConfig = 1 << 1;

    /// <summary>Events of the outputs: <c>RecordStateChanged</c> and the like.</summary>
    public const int EventsOutputs = 1 << 6;

    public const int StatusSuccess = 100;
    public const int StatusUnknownRequestType = 204;

    /// <summary>The server is busy (starting, shutting down, changing scene collection); asking again later works.</summary>
    public const int StatusNotReady = 207;

    public const int StatusOutputRunning = 500;
    public const int StatusOutputNotRunning = 501;
    public const int StatusResourceNotFound = 600;
    public const int StatusResourceAlreadyExists = 601;

    public const int CloseNotIdentified = 4007;
    public const int CloseAuthenticationFailed = 4009;
    public const int CloseUnsupportedRpcVersion = 4010;

    /// <summary><c>base64(sha256(base64(sha256(password + salt)) + challenge))</c>, as the server expects.</summary>
    public static string Authentication(string password, string salt, string challenge)
    {
        string secret = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(password + salt)));
        return Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(secret + challenge)));
    }

    /// <summary>A request status code in words, for messages.</summary>
    public static string DescribeStatus(int code) => code switch
    {
        StatusSuccess => "success",
        203 => "missing request type",
        StatusUnknownRequestType => "unknown request type (this OBS is too old for the harness?)",
        205 => "generic error",
        StatusNotReady => "OBS is not ready (still starting, or changing scene collection)",
        300 => "a required field is missing",
        301 => "request data is missing",
        400 => "a field has an invalid value",
        401 => "a field has the wrong type",
        402 => "a field is out of range",
        403 => "a field is empty",
        StatusOutputRunning => "the output is running",
        StatusOutputNotRunning => "the output is not running",
        504 => "the output is disabled",
        StatusResourceNotFound => "not found",
        StatusResourceAlreadyExists => "already exists",
        602 => "wrong kind of resource",
        604 => "the resource is in the wrong state",
        605 => "unknown input kind",
        700 => "OBS could not create it",
        701 => "OBS could not do it",
        702 => "OBS failed to process the request",
        703 => "OBS cannot do that now",
        _ => $"status {code}",
    };

    /// <summary>A close code from the server in words.</summary>
    public static string DescribeClose(int code) => code switch
    {
        1000 => "normal closure (OBS is shutting down?)",
        1001 => "OBS went away (shutting down?)",
        4002 => "OBS could not decode a message",
        4003 => "a field was missing",
        4004 => "a field had the wrong type",
        4005 => "a field had an invalid value",
        4006 => "unknown operation",
        CloseNotIdentified => "a request was sent before identifying",
        4008 => "already identified",
        CloseAuthenticationFailed => "authentication failed: the password does not match OBS's",
        CloseUnsupportedRpcVersion => "OBS does not speak RPC version 1",
        4011 => "the session was invalidated (kicked by OBS)",
        4012 => "an unsupported feature was requested",
        _ => $"close code {code}",
    };
}
