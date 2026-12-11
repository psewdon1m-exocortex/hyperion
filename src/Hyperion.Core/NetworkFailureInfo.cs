using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;

namespace Hyperion.Core;

public enum NetworkOperation { Synchronization, KernelDiscovery, SaturnHeartbeat, SaturnPreferences, SaturnDav, RouteChange, SaturnEnrollment }
public enum NetworkRecoveryStage { Waiting, ProbeFailed, ProbeSucceeded, Recovered }

// Only closed classifications and a query/userinfo-free origin cross this
// boundary. Exception messages, bodies, paths, headers and tokens never do.
public sealed record NetworkFailureInfo(string Code, string State, string Title, NetworkOperation Operation,
    string ExceptionType, int? HttpStatus = null, string? TransportError = null,
    string? Origin = null, string? Method = null)
{
    public string Display => $"{OperationLabel}: {Title} [{Code}]"
        + (Origin is null ? "" : $" · {Method} {SafeHost()}")
        + (TransportError is null ? "" : $" · {TransportError}")
        + $" · {ExceptionType}";
    private string SafeHost() => Uri.TryCreate(Origin, UriKind.Absolute, out var uri)
        ? uri.IdnHost + (uri.IsDefaultPort ? "" : ":" + uri.Port) : "[endpoint unavailable]";
    public string OperationLabel => Operation switch
    {
        NetworkOperation.KernelDiscovery => "Kernel discovery",
        NetworkOperation.SaturnHeartbeat => "Saturn heartbeat",
        NetworkOperation.SaturnEnrollment => "Saturn enrollment",
        NetworkOperation.SaturnPreferences => "Saturn preferences",
        NetworkOperation.SaturnDav => "Saturn DAV",
        NetworkOperation.RouteChange => "Network route",
        _ => "Synchronization"
    };
}

public sealed record NetworkRecoveryNotice(long Sequence, NetworkRecoveryStage Stage,
    NetworkFailureInfo Failure, int Attempt, DateTimeOffset At, DateTimeOffset? NextAttempt)
{
    public string Display => Failure.Display
        + (Stage == NetworkRecoveryStage.ProbeSucceeded ? " · authenticated probe succeeded; resuming queued work"
            : Stage == NetworkRecoveryStage.Recovered ? " · connection recovered"
            : $" · recovery attempt {Attempt}" + (NextAttempt is { } next ? $" · next probe {next:O}" : ""));
}

public static partial class NetworkFailure
{
    private sealed record RequestContext(NetworkOperation Operation, string Origin, string Method);
    private const string OperationKey = "Hyperion.Network.Operation.v1", RequestKey = "Hyperion.Network.Request.v1";
    public static void At(Exception error, NetworkOperation operation)
    {
        if (error.Data[OperationKey] is not NetworkOperation current || current == NetworkOperation.Synchronization) error.Data[OperationKey] = operation;
    }
    public static async Task<T> During<T>(NetworkOperation operation, Func<Task<T>> action)
    {
        try { return await action(); }
        catch (Exception error) { At(error, operation); throw; }
    }
    internal static void AtRequest(Exception error, HttpRequestMessage? request)
    {
        if (request?.RequestUri is not { IsAbsoluteUri: true } uri) return;
        var operation = uri.AbsolutePath switch
        {
            "/api/v1/outdoor/resolve" or "/api/v1/register/snapshot" => NetworkOperation.KernelDiscovery,
            "/api/v1/device-session/heartbeat" => NetworkOperation.SaturnHeartbeat,
            "/api/v1/device-enrollments/redeem" => NetworkOperation.SaturnEnrollment,
            "/api/v1/sync/preferences" => NetworkOperation.SaturnPreferences,
            var path when path.StartsWith("/dav", StringComparison.Ordinal) => NetworkOperation.SaturnDav,
            _ => NetworkOperation.Synchronization
        };
        At(error, operation);
        var method = request.Method.Method;
        if (method is not ("GET" or "POST" or "PUT" or "PATCH" or "DELETE" or "HEAD" or "OPTIONS" or "PROPFIND" or "MKCOL" or "MOVE")) method = "HTTP";
        // UriBuilder strips userinfo, path, query and fragment by construction.
        var origin = new UriBuilder(uri.Scheme, uri.IdnHost, uri.Port).Uri.GetLeftPart(UriPartial.Authority);
        error.Data[RequestKey] = new RequestContext(operation, origin, method);
    }
    internal static bool HasContext(Exception error) => error.Data[OperationKey] is NetworkOperation;
    private static IEnumerable<Exception> Causes(Exception error)
    {
        for (var depth = 0; depth < 8; depth++) { yield return error; if (error.InnerException is not { } inner) break; error = inner; }
    }
    public static NetworkFailureInfo Describe(Exception error, NetworkOperation fallback = NetworkOperation.Synchronization)
    {
        if (error is NetworkUnavailableException { Failure: { } prior }) return prior;
        var causes = Causes(error).ToArray();
        var request = causes.Select(e => e.Data[RequestKey]).OfType<RequestContext>().FirstOrDefault();
        var operation = error.Data[OperationKey] is NetworkOperation saved ? saved : request?.Operation ?? fallback;
        var state = causes.Select(State).FirstOrDefault(value => value is not null) ?? "Waiting for connection recovery";
        var type = error.GetType().Name;
        var status = (int?)causes.OfType<GuardedCycleRemoteException>().FirstOrDefault()?.Status ?? (int?)causes.OfType<HttpRequestException>().FirstOrDefault()?.StatusCode;
        NetworkFailureInfo Result(string code, string title, string? transport = null)
            => new(code, state, title, operation, type, status, transport, request?.Origin, request?.Method);
        if (status is { } code)
            return Result("HTTP_" + code, code switch
            {
                401 => "Server authorization required (HTTP 401)",
                403 => "Server access refused (HTTP 403)",
                407 => "Proxy authorization required (HTTP 407)",
                408 => "Server request timeout (HTTP 408)",
                429 => "Server rate limit (HTTP 429)",
                503 => "Server unavailable (HTTP 503)",
                _ => $"Server returned HTTP {code}"
            });
        var socket = causes.OfType<SocketException>().FirstOrDefault();
        if (socket is not null) return Result("SOCKET_" + socket.SocketErrorCode.ToString().ToUpperInvariant(),
            socket.SocketErrorCode switch
            {
                SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData => "DNS name resolution failed",
                SocketError.ConnectionRefused => "Connection refused",
                SocketError.ConnectionReset => "Peer reset the connection",
                SocketError.TimedOut => "Connection timed out",
                SocketError.NetworkDown or SocketError.NetworkUnreachable => "Network route unavailable",
                _ => "Connection failed"
            }, socket.SocketErrorCode.ToString());
        var transport = causes.OfType<HttpRequestException>().FirstOrDefault()?.HttpRequestError
            ?? causes.OfType<HttpIOException>().FirstOrDefault()?.HttpRequestError ?? HttpRequestError.Unknown;
        if (causes.Any(e => e is AuthenticationException)) return Result("TRANSPORT_TLS", "TLS handshake or certificate validation failed", nameof(AuthenticationException));
        if (causes.Any(e => e is HttpRequestException or HttpIOException))
            return Result("TRANSPORT_" + transport.ToString().ToUpperInvariant(), transport switch
            {
                HttpRequestError.NameResolutionError => "DNS name resolution failed",
                HttpRequestError.SecureConnectionError => "TLS handshake or certificate validation failed",
                HttpRequestError.ProxyTunnelError => "Proxy tunnel failed",
                HttpRequestError.ResponseEnded => "Server response ended unexpectedly",
                HttpRequestError.HttpProtocolError => "HTTP protocol failed",
                HttpRequestError.InvalidResponse => "Invalid HTTP response",
                _ => "Connection failed"
            }, transport.ToString());
        if (causes.OfType<TimeoutException>().FirstOrDefault() is { } timeout)
            return timeout.Message switch
            {
                "Network control request deadline exceeded; original operation retained." => Result("TIMEOUT_CONTROL", "Network control request deadline exceeded"),
                "Network transfer made no progress; original operation retained." => Result("TIMEOUT_IDLE", "Network transfer made no progress"),
                _ => Result("TIMEOUT", "Network request timed out")
            };
        if (error is OperationCanceledException) return Result("REQUEST_CANCELLED", "Network recovery request cancelled or deadline exceeded");
        if (error is InvalidDataException && error.Message == "Saturn returned an invalid color palette.") return Result("PREFERENCES_INVALID_PALETTE", "Server preferences contain an invalid color palette");
        if (error is InvalidDataException && error.Message == "Saturn returned no folder assignment.") return Result("HEARTBEAT_EMPTY_ASSIGNMENT", "Heartbeat returned no device assignment");
        if (error is InvalidDataException or JsonException) return Result("RECOVERY_INVALID_RESPONSE", "Recovery response validation failed");
        if (error is UnauthorizedAccessException) return Result("RECOVERY_LOCAL_ACCESS_DENIED", "Local access denied during connection recovery");
        if (error is FileNotFoundException) return Result("RECOVERY_LOCAL_FILE_MISSING", "Required local file missing during connection recovery");
        if (error is ArgumentException or UriFormatException) return Result("CONNECTION_CONFIGURATION", "Connection configuration is invalid");
        if (error is NetworkUnavailableException) return Result("ADMISSION_WAIT", "Connection recovery pending");
        return Result("RECOVERY_FAILURE", "Recovery probe failed");
    }
    internal static NetworkFailureInfo RouteHint(string state)
    {
        var title = state switch
        {
            "Server/proxy authorization required" => "Server or proxy authorization required",
            "Proxy authorization required" => "Proxy authorization required",
            "Server authorization required" => "Server authorization required",
            "Waiting for network (DNS)" => "DNS name resolution failed",
            "TLS connection requires attention" => "TLS handshake or certificate validation failed",
            "Proxy connection requires attention" => "Proxy tunnel failed",
            "Recovering operations" => "Validating restored connection",
            _ => "Network route changed; checking authenticated connectivity"
        };
        var safeState = state is "Server/proxy authorization required" or "Proxy authorization required" or "Server authorization required"
            or "Waiting for network (DNS)" or "TLS connection requires attention" or "Proxy connection requires attention" or "Recovering operations"
            ? state : "Waiting for network";
        return new("ROUTE_RECHECK", safeState, title, NetworkOperation.RouteChange, nameof(NetworkUnavailableException));
    }
}
