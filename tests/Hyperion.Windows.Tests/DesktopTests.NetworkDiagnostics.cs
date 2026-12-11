using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Windows.Documents;
using System.Windows.Threading;
using Hyperion.Core;
using Hyperion.Windows;
using Hyperion.Windows.Desktop;
using Xunit;

namespace Hyperion.Windows.Tests;

public sealed partial class DesktopTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task BackgroundConnectionReasonsAreRenderedAndPersistedWithoutStartingAFileSync(bool recover) => Sta.Run(async () =>
    {
        var ct = TestContext.Current.CancellationToken; var profile = Profile();
        var connection = new WindowsConnection(new Uri("https://kernel.test"), new string('a', 43), new string('b', 43), "Assigned", WindowsKernelCredentialKind.LegacyNeptuneOutdoorToken);
        new WindowsConnectionStore(profile.StateDirectory).Write(connection);
        using var transport = new DiagnosticRecoveryTransport(recover); using var http = new HttpClient(transport);
        await using (var controller = await DesktopSyncController.OpenAsync(profile, () => new(profile, http)))
        {
            using var window = new DesktopWindow(controller, withTray: false, startAutomatically: false);
            window.Navigate(View.Activity);
            await Assert.ThrowsAsync<GuardedCycleRemoteException>(() => controller.Service.ConnectAsync(controller.ClientId, connection, ct));
            await transport.Probe.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            var action = recover ? "Connection probe succeeded" : "Recovery probe failed";
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(5));
            while (!controller.State.Log.Any(e => e.Action == action)) { await Task.Delay(20, deadline.Token); await Dispatcher.Yield(DispatcherPriority.Background); }
            Assert.False(controller.Active); // no enabled mappings; only the independent recovery worker ran
            Assert.Contains(controller.State.Log, e => e.Action == "Connection waiting" && e.Detail.Contains("HTTP 503") && e.Detail.Contains("Saturn heartbeat"));
            var entry = Assert.Single(controller.State.Log, e => e.Action == action);
            if (!recover)
            {
                Assert.Contains("DNS", entry.Detail); Assert.Contains("Saturn heartbeat", entry.Detail);
                Assert.Contains("attempt 1", entry.Detail); Assert.Contains("next probe", entry.Detail);
                Assert.Contains("DNS", controller.Headline); Assert.Contains("DNS", controller.Notice);
                Assert.Contains("DNS", TrayPresentation.Read(controller).Title);
                for (var i = 0; i < 100; i++) controller.Service.NotifyNetworkChanged();
                await Dispatcher.Yield(DispatcherPriority.Background);
                Assert.Single(controller.State.Log, e => e.Action == "Connection waiting");
                Assert.Contains("DNS", controller.Service.NetworkDiagnostic!.Title);
            }
            else
            {
                Assert.Equal("Recovering operations", controller.Service.NetworkState);
                Assert.Contains("HTTP 503", entry.Detail); Assert.Contains("authenticated probe succeeded", entry.Detail);
                Assert.Equal("Recovering operations", TrayPresentation.Read(controller).Title);
            }
            // Re-render the actual Activity page and inspect its document.
            window.Navigate(View.Overview); window.Navigate(View.Activity);
            var terminal = FindTerminal(window.Surface)!;
            var text = new TextRange(terminal.Document.ContentStart, terminal.Document.ContentEnd).Text;
            Assert.Contains(recover ? "authenticated probe succeeded" : "DNS", text);
            var stored = new DesktopViewStore(profile.StateDirectory).Read()!;
            Assert.Contains(stored.Log, e => e.Action == action);
            var json = JsonSerializer.Serialize(stored.Log);
            foreach (var secret in new[] { new string('a', 43), new string('b', 43), "private-body-token", "password", "private-query" }) Assert.DoesNotContain(secret, json);
            Assert.True(stored.Log.Count <= 100);
        }
        await using var reopened = await DesktopSyncController.OpenAsync(profile);
        Assert.Contains(reopened.State.Log, e => e.Action == (recover ? "Connection probe succeeded" : "Recovery probe failed"));
        Assert.Contains(reopened.State.Log, e => e.Detail.Contains("HTTP 503") && e.Detail.Contains("Saturn heartbeat"));
    });

    private sealed class DiagnosticRecoveryTransport(bool recover) : HttpMessageHandler
    {
        private int heartbeats;
        internal TaskCompletionSource Probe = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (request.RequestUri!.AbsolutePath == "/api/v1/outdoor/resolve") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    schema = "exocortex.register.resolution.v1",
                    register_revision = "diagnostic-fixture",
                    values = new Dictionary<string, object>
                    {
                        ["services.saturn.sni"] = new { value = "saturn.test", secret = false },
                        ["services.saturn.port"] = new { value = "443", secret = false },
                        ["services.saturn.paths.sync"] = new { value = "/dav/sync", secret = false },
                        ["services.saturn.paths.sync_preferences"] = new { value = "/api/v1/sync/preferences", secret = false }
                    }
                })
            });
            Assert.Equal("/api/v1/device-session/heartbeat", request.RequestUri.AbsolutePath);
            if (Interlocked.Increment(ref heartbeats) == 1) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("Bearer private-body-token") });
            Probe.TrySetResult();
            if (!recover) return Task.FromException<HttpResponseMessage>(new HttpRequestException(HttpRequestError.NameResolutionError, "https://name:password@host/?token=private-query"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { id = "82b44ad9-6360-45cc-9a0c-a36cce13b559", syncRootId = "d3eeae64-79d8-492b-b4b7-3b535ebd2a48", syncFolderName = "Assigned" }) });
        }
    }
}
