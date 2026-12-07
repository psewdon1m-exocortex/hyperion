using System.Net;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Hyperion.Windows;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed partial class WindowsEnrollmentTests
{
    [Fact]
    public async Task EmptyRetainedSpoolReportsVerificationWithoutUploadingAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "neptune-legacy-status-" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(root, "notes"); Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "note.md"), "original", ct);
        var digest = Convert.ToHexStringLower(SHA256.HashData("original"u8.ToArray()));
        var uploads = 0;
        using var handler = new Handler("Assigned");
        handler.DavOverride = request =>
        {
            if (request.Method != HttpMethod.Put && request.Method != HttpMethod.Head) return null;
            if (request.Method == HttpMethod.Put) uploads++;
            var response = new HttpResponseMessage(uploads == 0 ? HttpStatusCode.NotFound : HttpStatusCode.OK);
            if (uploads > 0) response.Headers.ETag = new($"\"sha256-{digest}\"");
            return response;
        };
        using var http = new HttpClient(handler);
        try
        {
            await using var service = new WindowsSyncService(new("fixture", root, false), http);
            var connection = new WindowsConnection(new Uri("https://kernel.test"), "fixture", new string('b', 43), "Assigned");
            var mapping = new SyncMapping("notes", "client", folder, true, DateTimeOffset.UtcNow);
            var state = new HyperionStateStore(Path.Combine(root, "hyperion.db")); await state.InitializeAsync(ct); await state.AddMappingAsync(mapping, ct);
            await service.SyncAsync("client", [mapping], connection, cancellationToken: ct);
            Assert.True(File.Exists(Path.Combine(root, "legacy-originals", "owner.lock")));
            var text = new List<string>(); var work = new List<WindowsSyncProgress>();
            var result = await service.SyncAsync("client", [mapping], connection, new SyncProgressCallback<string>(text.Add), ct,
                new SyncProgressCallback<WindowsSyncProgress>(work.Add));
            Assert.Equal(0, result.UploadedFiles); Assert.Equal(1, uploads);
            Assert.DoesNotContain(text, value => value.StartsWith("Recovering", StringComparison.Ordinal));
            Assert.Contains(text, value => value.Contains("checking remote folders", StringComparison.Ordinal));
            Assert.Contains(work, value => value.MappingName == "notes" && value.Work.Stage == SyncProgressStage.Verifying);
            Assert.DoesNotContain(work, value => value.Work.Stage == SyncProgressStage.Syncing);
            Assert.Equal(SyncProgressStage.Completed, work[^1].Work.Stage);
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(root, true); }
    }

    [Fact]
    public async Task RestartPrioritizesInterruptedMirrorBeforeRecheckingConfirmedMirror()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "neptune-legacy-priority-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var mappings = new[] { "first", "second", "third" }.Select(name => new SyncMapping(name, "client", Path.Combine(root, name), true, DateTimeOffset.UtcNow)).ToArray();
        foreach (var mapping in mappings) { Directory.CreateDirectory(mapping.LocalPath); await File.WriteAllTextAsync(Path.Combine(mapping.LocalPath, "file.md"), mapping.MappingId, ct); }
        var remote = new Dictionary<string, string>(); var failSecond = true;
        using var handler = new Handler("Assigned");
        handler.DavOverride = request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (failSecond && path.Contains("/second/", StringComparison.Ordinal)) return new(HttpStatusCode.ServiceUnavailable);
            if (request.Method != HttpMethod.Put && request.Method != HttpMethod.Head) return null;
            if (request.Method == HttpMethod.Put) remote[path] = Convert.ToHexStringLower(SHA256.HashData(request.Content!.ReadAsByteArrayAsync(ct).GetAwaiter().GetResult()));
            var response = new HttpResponseMessage(remote.ContainsKey(path) ? HttpStatusCode.OK : HttpStatusCode.NotFound);
            if (remote.TryGetValue(path, out var hash)) response.Headers.ETag = new($"\"sha256-{hash}\"");
            return response;
        };
        using var http = new HttpClient(handler);
        try
        {
            var connection = new WindowsConnection(new Uri("https://kernel.test"), "fixture", new string('b', 43), "Assigned");
            var state = new HyperionStateStore(Path.Combine(root, "hyperion.db")); await state.InitializeAsync(ct);
            foreach (var mapping in mappings) await state.AddMappingAsync(mapping, ct);
            await using (var interrupted = new WindowsSyncService(new("fixture", root, false), http))
                await Assert.ThrowsAsync<GuardedCycleRemoteException>(() => interrupted.SyncAsync("client", mappings, connection, cancellationToken: ct));
            Assert.Equal("first", Assert.Single(await state.ListSyncMappingStatsAsync("client", ct)).MappingId);
            Assert.DoesNotContain(handler.DavRequests, uri => uri.AbsolutePath.Contains("/third/", StringComparison.Ordinal));
            failSecond = false;
            var work = new List<WindowsSyncProgress>();
            await using var restarted = new WindowsSyncService(new("fixture", root, false), http);
            var result = await restarted.SyncAsync("client", mappings, connection, cancellationToken: ct,
                detailedProgress: new SyncProgressCallback<WindowsSyncProgress>(work.Add));
            Assert.Equal(new[] { "second", "third", "first" }, work.Where(value => value.Work.Stage == SyncProgressStage.Scanning).Select(value => value.MappingName).ToArray());
            Assert.Equal(2, result.UploadedFiles);
            Assert.Equal(3, (await state.ListSyncMappingStatsAsync("client", ct)).Count);
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(root, true); }
    }
}
