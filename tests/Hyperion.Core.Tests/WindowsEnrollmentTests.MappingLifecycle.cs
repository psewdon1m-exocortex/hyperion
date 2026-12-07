using System.Net;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Hyperion.Windows;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed partial class WindowsEnrollmentTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FolderStopJoinsActualHttpBeforeMutatingStateAndContinuesNeighbor(bool remove)
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "neptune-mapping-drain-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var mappings = new[] { "stopped", "neighbor" }.Select(name => new SyncMapping(name, "client", Path.Combine(root, name), true, DateTimeOffset.UtcNow)).ToArray();
        var digest = Convert.ToHexStringLower(SHA256.HashData("same"u8));
        using var baseline = new Handler("Assigned");
        baseline.DavOverride = request => request.Method == HttpMethod.Head && request.RequestUri!.AbsolutePath.EndsWith("/file.md", StringComparison.Ordinal)
            ? MatchingHead(digest) : null;
        using var barrier = new FolderReadBarrier(baseline, "stopped");
        using var http = new HttpClient(barrier);
        try
        {
            var state = new HyperionStateStore(Path.Combine(root, "hyperion.db"));
            await state.InitializeAsync(ct);
            foreach (var mapping in mappings)
            {
                Directory.CreateDirectory(mapping.LocalPath);
                await File.WriteAllTextAsync(Path.Combine(mapping.LocalPath, "file.md"), "same", ct);
                await state.AddMappingAsync(mapping, ct);
                await state.UpsertSyncFileAsync(new(mapping.MappingId, "file.md", 4, DateTimeOffset.UtcNow, digest, $"\"sha256-{digest}\"", "synced", DateTimeOffset.UtcNow, null), ct);
            }
            await using var service = new WindowsSyncService(new("fixture", root, false), http);
            var sync = service.SyncAsync("client", mappings, new(new("https://kernel.test"), "fixture", new string('b', 43), "Assigned"), cancellationToken: ct);
            await barrier.Entered.Task.WaitAsync(ct);
            if (remove) await service.RemoveMappingAsync("stopped", "client", ct);
            else await service.SetMappingEnabledAsync("stopped", "client", false, ct);
            Assert.True(barrier.Cancelled);
            var requestCount = barrier.StoppedRequests;
            var result = await sync;
            Assert.Equal(requestCount, barrier.StoppedRequests);
            Assert.Equal(0, result.UploadedFiles);
            Assert.Contains(result.Mirrors, item => item.MappingId == "neighbor");
            var saved = await state.ListMappingsAsync(ct);
            if (remove)
            {
                Assert.DoesNotContain(saved, item => item.MappingId == "stopped");
                Assert.Empty(await state.ListSyncFilesAsync("stopped", ct));
            }
            else Assert.False(saved.Single(item => item.MappingId == "stopped").Enabled);
            foreach (var mapping in mappings) Assert.Equal("same", await File.ReadAllTextAsync(Path.Combine(mapping.LocalPath, "file.md"), ct));
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(root, true); }
    }

    [Fact]
    public async Task RemovedFutureMappingCannotStartFromAlreadyCapturedPassList()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "neptune-mapping-future-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var mappings = new[] { "first", "removed" }.Select(name => new SyncMapping(name, "client", Path.Combine(root, name), true, DateTimeOffset.UtcNow)).ToArray();
        var digest = Convert.ToHexStringLower(SHA256.HashData("same"u8));
        using var baseline = new Handler("Assigned");
        baseline.DavOverride = request => request.Method == HttpMethod.Head && request.RequestUri!.AbsolutePath.EndsWith("/file.md", StringComparison.Ordinal) ? MatchingHead(digest) : null;
        using var barrier = new FolderReadBarrier(baseline, "first");
        using var http = new HttpClient(barrier);
        try
        {
            var state = new HyperionStateStore(Path.Combine(root, "hyperion.db")); await state.InitializeAsync(ct);
            foreach (var mapping in mappings)
            {
                Directory.CreateDirectory(mapping.LocalPath); await File.WriteAllTextAsync(Path.Combine(mapping.LocalPath, "file.md"), "same", ct);
                await state.AddMappingAsync(mapping, ct);
                await state.UpsertSyncFileAsync(new(mapping.MappingId, "file.md", 4, DateTimeOffset.UtcNow, digest, $"\"sha256-{digest}\"", "synced", DateTimeOffset.UtcNow, null), ct);
            }
            await using var service = new WindowsSyncService(new("fixture", root, false), http);
            var sync = service.SyncAsync("client", mappings, new(new("https://kernel.test"), "fixture", new string('b', 43), "Assigned"), cancellationToken: ct);
            await barrier.Entered.Task.WaitAsync(ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.RemoveMappingAsync("first", "different-client", ct));
            Assert.False(barrier.Cancelled);
            await service.RemoveMappingAsync("removed", "client", ct);
            barrier.Release.SetResult();
            await sync;
            Assert.DoesNotContain(baseline.DavRequests, uri => uri.AbsolutePath.Contains("/removed/", StringComparison.Ordinal));
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(root, true); }
    }

    private static HttpResponseMessage MatchingHead(string digest)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Headers.ETag = new($"\"sha256-{digest}\"");
        return response;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoppedMappingOriginalRemainsSealedAcrossRestartWithoutBlockingLegacyNeighbor(bool remove)
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "neptune-mapping-original-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        const string clientId = "client";
        var token = new string('b', 43);
        var stopped = new SyncMapping("stopped", clientId, Path.Combine(root, "stopped"), true, DateTimeOffset.UtcNow);
        var neighbor = new SyncMapping("neighbor", clientId, Path.Combine(root, "neighbor"), true, DateTimeOffset.UtcNow);
        Directory.CreateDirectory(stopped.LocalPath); Directory.CreateDirectory(neighbor.LocalPath);
        var source = Path.Combine(stopped.LocalPath, "original.md");
        await File.WriteAllTextAsync(source, "valuable sealed original", ct);
        var namespaceRoot = new Uri("https://saturn.test/webdav/sync/Assigned/");
        var target = new Uri(namespaceRoot, "stopped/original.md");
        var scope = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("https://saturn.test\n" + token)));
        var spools = Path.Combine(root, "legacy-originals");
        using var handler = new Handler("Assigned");
        using var http = new HttpClient(handler);
        try
        {
            var state = new HyperionStateStore(Path.Combine(root, "hyperion.db")); await state.InitializeAsync(ct);
            await state.AddMappingAsync(stopped, ct); await state.AddMappingAsync(neighbor, ct);
            var checkpoint = new SyncUploadCheckpoint(scope, target.AbsoluteUri, "same-idempotency-key", "same-intent", "same-upload");
            await state.SaveSyncUploadCheckpointAsync(checkpoint, ct);
            await using (var original = await RetainedLegacyUpload.OpenAsync(spools, scope, target, source, null, ct)) await original.BindAsync(null, ct);
            var before = Directory.GetFiles(spools).ToDictionary(path => path, File.ReadAllBytes);
            await using (var service = new WindowsSyncService(new("fixture", root, false), http))
            {
                if (remove) await service.RemoveMappingAsync(stopped.MappingId, clientId, ct);
                else await service.SetMappingEnabledAsync(stopped.MappingId, clientId, false, ct);
            }
            await using var restarted = new WindowsSyncService(new("fixture", root, false), http);
            var result = await restarted.SyncAsync(clientId, await state.ListMappingsAsync(ct), new(new("https://kernel.test"), "fixture", token, "Assigned"), cancellationToken: ct);
            Assert.Equal(0, result.UploadedFiles);
            Assert.Contains(result.Mirrors, item => item.MappingId == neighbor.MappingId);
            Assert.DoesNotContain(handler.DavRequests, uri => uri.AbsolutePath.Contains("/stopped/", StringComparison.Ordinal));
            Assert.Equal(checkpoint, Assert.Single(await state.ListSyncUploadCheckpointsAsync(scope, ct)));
            Assert.All(before, pair => Assert.Equal(pair.Value, File.ReadAllBytes(pair.Key)));
            Assert.True(new WebDavSyncClient(http, state) { RetainedOriginalsDirectory = spools }.HasRetainedUploads(namespaceRoot, token));
            Assert.False(Directory.Exists(Path.Combine(root, "guarded-sync")));
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(root, true); }
    }

    private sealed class FolderReadBarrier(HttpMessageHandler inner, string folder) : DelegatingHandler(inner)
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Cancelled;
        internal int StoppedRequests;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.Contains("/" + folder + "/", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref StoppedRequests);
                if (request.Method == HttpMethod.Head && request.RequestUri.AbsolutePath.EndsWith("/file.md", StringComparison.Ordinal))
                {
                    Entered.TrySetResult();
                    try { await Release.Task.WaitAsync(ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { Cancelled = true; throw; }
                }
            }
            return await base.SendAsync(request, ct);
        }
    }
}
