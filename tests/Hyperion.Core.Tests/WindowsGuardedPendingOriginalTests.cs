using System.Text.Json;
using Hyperion.Windows;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed class WindowsGuardedPendingOriginalTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingLegacyOriginalCannotBeHiddenByEnrollmentOrAnEnrolledDowngrade(bool enrolled)
    {
        var ct = TestContext.Current.CancellationToken;
        var state = Path.Combine(Path.GetTempPath(), "neptune-enrollment-original-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(state);
        var origin = new Uri("https://saturn.test");
        const string device = "82b44ad9-6360-45cc-9a0c-a36cce13b559";
        const string root = "d3eeae64-79d8-492b-b4b7-3b535ebd2a48";
        using var handler = new NoRequests();
        using var http = new HttpClient(handler);
        try
        {
            if (enrolled)
            {
                var directory = Path.Combine(state, "guarded-sync"); Directory.CreateDirectory(directory);
                await File.WriteAllTextAsync(Path.Combine(directory, WindowsGuardedCapabilities.NamespaceKey(origin, device, root) + ".json"),
                    JsonSerializer.Serialize(new { schema = "neptune.guarded-enrollment.v1", origin = "https://saturn.test", device_id = device, root_id = root }), ct);
                await Assert.ThrowsAsync<InvalidDataException>(() => WindowsGuardedCapabilities.NegotiateAsync(http, origin, new string('b', 43), device, root, state, ct, allowEnrollment: false));
            }
            else
            {
                Assert.Null(await WindowsGuardedCapabilities.NegotiateAsync(http, origin, new string('b', 43), device, root, state, ct, allowEnrollment: false));
                Assert.False(Directory.Exists(Path.Combine(state, "guarded-sync")));
            }
            Assert.Equal(0, handler.Calls);
        }
        finally { Directory.Delete(state, true); }
    }

    private sealed class NoRequests : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        { Calls++; throw new InvalidOperationException("Pending original must not negotiate a replacement writer"); }
    }
}
