using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using Hyperion.Core;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed class NetworkDiagnosticsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(407)]
    [InlineData(408)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(503)]
    public void HttpStatusAndSafeRequestContextSurviveWithoutSecrets(int status)
    {
        var error = new GuardedCycleRemoteException((HttpStatusCode)status, "Bearer secret-body-token");
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://user:password@saturn.test/api/v1/device-session/heartbeat?token=private#secret");
        NetworkFailure.AtRequest(error, request);
        var info = NetworkFailure.Describe(error);
        Assert.Equal("HTTP_" + status, info.Code); Assert.Equal(status, info.HttpStatus);
        Assert.Equal(NetworkOperation.SaturnHeartbeat, info.Operation); Assert.Equal("POST", info.Method);
        Assert.Contains("HTTP " + status, info.Display); Assert.Contains("saturn.test", info.Display);
        var serialized = JsonSerializer.Serialize(info);
        foreach (var secret in new[] { "password", "private", "secret-body-token", "Bearer", "?token", "user:" }) Assert.DoesNotContain(secret, serialized);
    }
    [Theory]
    [InlineData(HttpRequestError.NameResolutionError, "DNS")]
    [InlineData(HttpRequestError.SecureConnectionError, "TLS")]
    [InlineData(HttpRequestError.ProxyTunnelError, "Proxy")]
    [InlineData(HttpRequestError.ConnectionError, "Connection")]
    [InlineData(HttpRequestError.ResponseEnded, "ended unexpectedly")]
    [InlineData(HttpRequestError.HttpProtocolError, "protocol")]
    [InlineData(HttpRequestError.InvalidResponse, "Invalid HTTP")]
    public void TransportClassesKeepDistinctReasonsWithoutRawMessages(HttpRequestError kind, string expected)
    {
        var info = NetworkFailure.Describe(new HttpRequestException(kind, "https://user:secret@host/?token=private Bearer hidden"));
        Assert.Contains(expected, info.Title); Assert.Equal(kind.ToString(), info.TransportError);
        Assert.DoesNotContain("secret", info.Display); Assert.DoesNotContain("hidden", info.Display);
    }
    [Theory]
    [InlineData(SocketError.HostNotFound, "DNS")]
    [InlineData(SocketError.ConnectionReset, "reset")]
    [InlineData(SocketError.ConnectionRefused, "refused")]
    public void SocketFailuresKeepTheirOperatingSystemReason(SocketError socket, string title)
    {
        var info = NetworkFailure.Describe(new IOException("private-file-path", new SocketException((int)socket)));
        Assert.Contains(title, info.Title); Assert.Equal(socket.ToString(), info.TransportError);
        Assert.DoesNotContain("private-file-path", info.Display);
    }
    [Theory]
    [InlineData("Network control request deadline exceeded; original operation retained.", "TIMEOUT_CONTROL")]
    [InlineData("Network transfer made no progress; original operation retained.", "TIMEOUT_IDLE")]
    [InlineData("secret arbitrary timeout message", "TIMEOUT")]
    public void DeadlinesAreDistinctAndUnknownExceptionTextIsNeverPersisted(string message, string code)
    {
        var info = NetworkFailure.Describe(new TimeoutException(message)); Assert.Equal(code, info.Code);
        Assert.DoesNotContain("secret", info.Display);
    }
    [Fact]
    public async Task SemanticProbeFailureKeepsItsOperationAndExceptionClass()
    {
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => NetworkFailure.During<int>(NetworkOperation.SaturnHeartbeat,
            () => throw new InvalidDataException("raw response contains token=private")));
        var info = NetworkFailure.Describe(error);
        Assert.Equal("RECOVERY_INVALID_RESPONSE", info.Code); Assert.Equal(NetworkOperation.SaturnHeartbeat, info.Operation);
        Assert.Contains(nameof(InvalidDataException), info.Display); Assert.DoesNotContain("private", info.Display);
    }
    [Fact]
    public void WrappedSocketAndTlsCausesAreRetainedWithoutTheirMessages()
    {
        var socket = new IOException("secret outer", new IOException("secret inner", new SocketException((int)SocketError.ConnectionReset)));
        Assert.Equal("ConnectionReset", NetworkFailure.Describe(socket).TransportError);
        var tls = new IOException("secret outer", new System.Security.Authentication.AuthenticationException("private certificate details"));
        var info = NetworkFailure.Describe(tls); Assert.Contains("TLS", info.Title); Assert.DoesNotContain("private", info.Display);
    }
    [Fact]
    public void LocalProbeFailuresDoNotClaimInternetIsDisconnected()
    {
        Assert.Equal("RECOVERY_LOCAL_ACCESS_DENIED", NetworkFailure.Describe(new UnauthorizedAccessException("private-path")).Code);
        Assert.Equal("CONNECTION_CONFIGURATION", NetworkFailure.Describe(new UriFormatException("secret-uri")).Code);
    }
    [Fact]
    public async Task AdmissionAndRouteHintsRetainOriginalCauseAndServerDelay()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var network = new NetworkRecoveryCoordinator(async ct => { started.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); }, TimeSpan.FromMilliseconds(10));
        var error = new GuardedCycleRemoteException(HttpStatusCode.ServiceUnavailable, "private") { RetryAfter = TimeSpan.FromMilliseconds(250) };
        NetworkFailure.At(error, NetworkOperation.SaturnHeartbeat);
        var notices = new List<NetworkRecoveryNotice>(); network.DiagnosticChanged += notices.Add;
        network.Invalidate(error);
        for (var i = 0; i < 100; i++) network.Invalidate();
        var refused = Assert.Throws<NetworkUnavailableException>(() => network.Admit());
        Assert.Equal("HTTP_503", refused.Failure!.Code); Assert.Equal(NetworkOperation.SaturnHeartbeat, refused.Failure.Operation);
        Assert.Same(refused.Failure, NetworkFailure.Describe(refused)); Assert.Equal("Waiting for network", NetworkFailure.State(refused));
        Assert.Single(notices); Assert.NotNull(notices[0].NextAttempt);
        await Task.Delay(80, Ct); Assert.False(started.Task.IsCompleted);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3), Ct);
    }
    [Fact]
    public async Task BackgroundProbeFailureAndRecoveryPublishWithoutAFileEventAndObserverCannotPoisonProbe()
    {
        var failed = new TaskCompletionSource<NetworkRecoveryNotice>(TaskCreationOptions.RunContinuationsAsynchronously);
        var succeeded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var network = new NetworkRecoveryCoordinator(_ =>
        {
            if (Interlocked.Increment(ref calls) == 1) { var e = new InvalidDataException("secret-body"); NetworkFailure.At(e, NetworkOperation.SaturnPreferences); throw e; }
            return Task.CompletedTask;
        }, TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(150));
        network.DiagnosticChanged += n => { if (n.Stage == NetworkRecoveryStage.ProbeFailed) failed.TrySetResult(n); };
        network.DiagnosticChanged += _ => throw new InvalidOperationException("observer must be isolated");
        network.WorkAvailable += () => throw new InvalidOperationException("first observer failed");
        network.WorkAvailable += () => succeeded.TrySetResult();
        network.Invalidate();
        var notice = await failed.Task.WaitAsync(TimeSpan.FromSeconds(3), Ct);
        Assert.Equal("RECOVERY_INVALID_RESPONSE", notice.Failure.Code); Assert.Equal(NetworkOperation.SaturnPreferences, notice.Failure.Operation);
        Assert.Equal(1, notice.Attempt); Assert.NotNull(notice.NextAttempt); Assert.DoesNotContain("secret", notice.Display);
        var admission = Assert.Throws<NetworkUnavailableException>(() => network.Admit()); Assert.Equal(notice.Failure, admission.Failure);
        await succeeded.Task.WaitAsync(TimeSpan.FromSeconds(3), Ct);
        Assert.False(network.Admit().IsCancellationRequested); Assert.Equal("Recovering operations", network.State);
        network.Recovered(); Assert.Null(network.Failure); Assert.Equal("Online", network.State); Assert.Equal(2, calls);
    }
    [Fact]
    public async Task ShutdownOrSupersededProbeDoesNotProduceFalseFailure()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failures = 0;
        var network = new NetworkRecoveryCoordinator(async ct => { started.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); }, TimeSpan.FromMilliseconds(5));
        network.DiagnosticChanged += n => { if (n.Stage == NetworkRecoveryStage.ProbeFailed) Interlocked.Increment(ref failures); };
        network.Invalidate(); await started.Task.WaitAsync(TimeSpan.FromSeconds(3), Ct);
        await network.DisposeAsync(); Assert.Equal(0, failures);
    }
}
