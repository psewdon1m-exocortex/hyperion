using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Hyperion.Windows;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed partial class WindowsEnrollmentTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcceptedUploadLostAckSurvivesStopAndCannotReplayIntoReplacementMapping(bool remove)
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "neptune-owner-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(directory, "source"); Directory.CreateDirectory(source);
        var neighborPath = Path.Combine(directory, "neighbor"); Directory.CreateDirectory(neighborPath);
        await File.WriteAllTextAsync(Path.Combine(source, "payload.md"), "original", ct);
        var mapping = new SyncMapping("original-id", "client", source, true, DateTimeOffset.UtcNow);
        var neighbor = new SyncMapping("neighbor-id", "client", neighborPath, true, DateTimeOffset.UtcNow);
        var state = new HyperionStateStore(Path.Combine(directory, "hyperion.db")); await state.InitializeAsync(ct);
        await state.AddMappingAsync(mapping, ct); await state.AddMappingAsync(neighbor, ct);
        using var handler = new AcceptedPutBarrier(new Handler("Assigned"));
        using var http = new HttpClient(handler);
        var profile = new WindowsProfileContext("ownerfixture", directory, false);
        var connection = new WindowsConnection(new("https://kernel.test"), "fixture", new string('b', 43), "Assigned");
        try
        {
            await using (var service = new WindowsSyncService(profile, http))
            {
                var sync = service.SyncAsync("client", [mapping, neighbor], connection, cancellationToken: ct);
                await handler.Accepted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                if (remove) await service.RemoveMappingAsync(mapping.MappingId, "client", ct);
                else await service.SetMappingEnabledAsync(mapping.MappingId, "client", false, ct);
                Assert.True(handler.Cancelled);
                await sync.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
            var spool = Path.Combine(directory, "legacy-originals");
            var manifest = Assert.Single(Directory.GetFiles(spool, "*.json"));
            var sealedBytes = Assert.Single(Directory.GetFiles(spool, "*.bin"));
            using (var json = JsonDocument.Parse(await File.ReadAllBytesAsync(manifest, ct)))
                Assert.Equal("neptune.legacy-original.v2", json.RootElement.GetProperty("Schema").GetString());
            var retainedManifest = await File.ReadAllBytesAsync(manifest, ct);
            Assert.Equal("original", await File.ReadAllTextAsync(sealedBytes, ct));
            await File.WriteAllTextAsync(Path.Combine(source, "payload.md"), "new local bytes", ct);
            await File.WriteAllTextAsync(Path.Combine(neighborPath, "payload.md"), "neighbor", ct);
            var sourcePuts = handler.SourcePuts;
            await using (var service = new WindowsSyncService(profile, http))
            {
                if (remove) await state.AddMappingAsync(mapping with { MappingId = "replacement-id" }, ct);
                else await service.SetMappingEnabledAsync(mapping.MappingId, "client", true, ct);
                var result = await service.SyncAsync("client", await state.ListMappingsAsync(ct), connection, cancellationToken: ct);
                Assert.Equal("neighbor", handler.Remote["neighbor"]);
                if (remove)
                {
                    Assert.Contains("replacement-id", result.RecoveryRequiredMappings);
                    Assert.Equal(sourcePuts, handler.SourcePuts);
                    Assert.Equal(retainedManifest, await File.ReadAllBytesAsync(manifest, ct));
                    Assert.Equal("original", await File.ReadAllTextAsync(sealedBytes, ct));
                    Assert.Equal("original", handler.Remote["source"]);
                }
                else
                {
                    Assert.Empty(result.RecoveryRequiredMappings);
                    Assert.Equal("new local bytes", handler.Remote["source"]);
                    Assert.Equal(sourcePuts + 1, handler.SourcePuts); // accepted original is observed, never republished
                    Assert.Empty(Directory.GetFiles(spool, "*.bin"));
                }
            }
            Assert.Equal("new local bytes", await File.ReadAllTextAsync(Path.Combine(source, "payload.md"), ct));
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnattributedOrForeignCredentialOriginalRequiresReviewWithoutChangingBytes(bool foreignCredential)
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "neptune-owner-review-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        var source = Path.Combine(directory, "source"); Directory.CreateDirectory(source);
        var file = Path.Combine(source, "payload.md"); await File.WriteAllTextAsync(file, "valuable", ct);
        var token = new string(foreignCredential ? 'c' : 'b', 43);
        var scope = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("https://saturn.test\n" + token)));
        var spool = Path.Combine(directory, "legacy-originals");
        await using (var original = await RetainedLegacyUpload.OpenAsync(spool, scope, new("https://saturn.test/webdav/sync/Assigned/source/payload.md"), file, null, ct))
            await original.BindAsync(null, ct);
        var before = Directory.GetFiles(spool).ToDictionary(path => path, File.ReadAllBytes);
        var mapping = new SyncMapping("mapping", "client", source, true, DateTimeOffset.UtcNow);
        var state = new HyperionStateStore(Path.Combine(directory, "hyperion.db")); await state.InitializeAsync(ct); await state.AddMappingAsync(mapping, ct);
        using var handler = new Handler("Assigned"); using var http = new HttpClient(handler);
        try
        {
            await using var service = new WindowsSyncService(new("reviewfixture", directory, false), http);
            var result = await service.SyncIncrementalAsync("client", [mapping], new(new("https://kernel.test"), "fixture", new string('b', 43), "Assigned"), ct: ct);
            Assert.Contains(mapping.MappingId, result.RecoveryRequiredMappings); Assert.True(result.DeferredFiles > 0);
            Assert.DoesNotContain(handler.DavRequests, uri => uri.AbsolutePath.Contains("/source/", StringComparison.Ordinal));
            Assert.All(before, pair => Assert.Equal(pair.Value, File.ReadAllBytes(pair.Key)));
        }
        finally { SqliteConnection.ClearAllPools(); /* service owns queue until scope exits */ }
    }

    private sealed class AcceptedPutBarrier(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        internal readonly TaskCompletionSource Accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly Dictionary<string, string> Remote = new(StringComparer.Ordinal);
        internal int SourcePuts;
        internal bool Cancelled;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/payload.md", StringComparison.Ordinal))
            {
                var folder = request.RequestUri.Segments[^2].TrimEnd('/');
                string Tag(string value) => "\"sha256-" + Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value))) + "\"";
                if (request.Method == HttpMethod.Head)
                {
                    var head = new HttpResponseMessage(Remote.ContainsKey(folder) ? HttpStatusCode.OK : HttpStatusCode.NotFound);
                    if (Remote.TryGetValue(folder, out var prior)) head.Headers.ETag = new(Tag(prior));
                    return head;
                }
                if (request.Method == HttpMethod.Put)
                {
                    var value = await request.Content!.ReadAsStringAsync(ct); Remote[folder] = value;
                    if (folder == "source" && ++SourcePuts == 1)
                    {
                        Accepted.TrySetResult();
                        try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { Cancelled = true; throw; }
                    }
                    var response = new HttpResponseMessage(HttpStatusCode.Created); response.Headers.ETag = new(Tag(value)); return response;
                }
            }
            return await base.SendAsync(request, ct);
        }
    }
}
