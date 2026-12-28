using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Hyperion.Windows;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed partial class WindowsEnrollmentTests
{
    [Fact]
    public async Task SyncDelaySkipsTemporaryFilesAndUsesCurrentContentAfterRestart()
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "hyperion-delay-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(directory, "source");
        Directory.CreateDirectory(source);
        var file = Path.Combine(source, "work.txt");
        var transient = Path.Combine(source, "cache.bin");
        var state = new HyperionStateStore(Path.Combine(directory, "hyperion.db"));
        await state.InitializeAsync(ct);
        var mapping = new SyncMapping("delayed", "client", source, true, DateTimeOffset.UtcNow) { SyncDelaySeconds = 3600 };
        await state.AddMappingAsync(mapping, ct);
        var remote = new ConcurrentDictionary<string, CorpusItem>(StringComparer.Ordinal);
        remote["source"] = new(true, [], null);
        using var backend = new CorpusMetadataHandler(new Handler("Assigned"), remote);
        using var http = new HttpClient(backend);
        var connection = new WindowsConnection(new("https://kernel.test"), "fixture", new string('b', 43), "Assigned");
        var profile = new WindowsProfileContext("delay", directory, false);
        await File.WriteAllTextAsync(file, "first", ct);
        DateTimeOffset due;
        await using (var service = new WindowsSyncService(profile, http))
        {
            var scheduled = await service.SyncIncrementalAsync("client", [mapping], connection, ct: ct);
            due = Assert.Single(scheduled.Scheduled).Due;
            Assert.Equal(0, scheduled.DeferredFiles);
            await File.WriteAllTextAsync(file, "intermediate", ct);
            await File.WriteAllBytesAsync(transient, new byte[4096], ct);
            File.Delete(transient);
            Assert.Equal(0, backend.Requests);
            Assert.Equal(0, service.LegacyContentReads.Files);
        }
        await File.WriteAllTextAsync(file, "final", ct);
        await using (var service = new WindowsSyncService(profile, http))
        {
            var scheduled = await service.SyncIncrementalAsync("client", [mapping], connection, ct: ct);
            Assert.Equal(due, Assert.Single(scheduled.Scheduled).Due);
            Assert.Equal(0, backend.Requests);
            var result = await service.SyncIncrementalAsync("client", [mapping], connection, ct: ct, forceAudit: true);
            Assert.Equal(0, result.DeferredFiles);
            Assert.Empty(result.Scheduled);
            Assert.Equal(1, backend.Puts);
            Assert.Equal("final"u8.ToArray(), remote["source/work.txt"].Bytes);
            Assert.False(remote.ContainsKey("source/cache.bin"));
            Assert.Equal(0, backend.Deletes);
        }
    }

    [Fact]
    public async Task SyncDelayAutomaticallyDispatchesOnlyAfterQuietPeriod()
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "hyperion-delay-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(directory, "source");
        Directory.CreateDirectory(source);
        var state = new HyperionStateStore(Path.Combine(directory, "hyperion.db"));
        await state.InitializeAsync(ct);
        var mapping = new SyncMapping("delayed", "client", source, true, DateTimeOffset.UtcNow) { SyncDelaySeconds = 1 };
        await state.AddMappingAsync(mapping, ct);
        var remote = new ConcurrentDictionary<string, CorpusItem>(StringComparer.Ordinal);
        remote["source"] = new(true, [], null);
        using var backend = new CorpusMetadataHandler(new Handler("Assigned"), remote);
        using var http = new HttpClient(backend);
        var connection = new WindowsConnection(new("https://kernel.test"), "fixture", new string('b', 43), "Assigned");
        await using var service = new WindowsSyncService(new("delay", directory, false), http);
        using var wake = new SemaphoreSlim(0);
        service.MappingWorkAvailable += _ => wake.Release();
        var file = Path.Combine(source, "work.txt");
        await File.WriteAllTextAsync(file, "first", ct);
        var scheduled = await service.SyncIncrementalAsync("client", [mapping], connection, ct: ct);
        Assert.Single(scheduled.Scheduled);
        Assert.Equal(0, backend.Requests);
        await File.WriteAllTextAsync(file, "final", ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (backend.Puts == 0)
        {
            await wake.WaitAsync(timeout.Token);
            var result = await service.SyncIncrementalAsync("client", [mapping], connection, ct: timeout.Token);
            Assert.Equal(0, result.DeferredFiles);
        }
        Assert.Equal(1, backend.Puts);
        Assert.Equal("final"u8.ToArray(), remote["source/work.txt"].Bytes);
    }

    [Fact]
    public async Task PopulatedDirectoryMovedIntoSourcePublishesChildrenBeforeBlockedAuditEnds()
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "neptune-moved-tree-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(directory, "source"); Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "existing.md"), "same", ct);
        var digest = Convert.ToHexStringLower(SHA256.HashData("same"u8));
        var remote = new ConcurrentDictionary<string, CorpusItem>(StringComparer.Ordinal);
        remote["source"] = new(true, [], null); remote["source/existing.md"] = new(false, "same"u8.ToArray(), digest);
        var state = new HyperionStateStore(Path.Combine(directory, "hyperion.db")); await state.InitializeAsync(ct);
        var mapping = new SyncMapping("source", "client", source, true, DateTimeOffset.UtcNow); await state.AddMappingAsync(mapping, ct);
        await state.UpsertSyncFileAsync(new(mapping.MappingId, "existing.md", 4, new(File.GetLastWriteTimeUtc(Path.Combine(source, "existing.md"))), digest,
            $"\"sha256-{digest}\"", "synced", DateTimeOffset.UtcNow, null), ct);
        using var backend = new CorpusMetadataHandler(new Handler("Assigned"), remote); using var http = new HttpClient(backend);
        await using var service = new WindowsSyncService(new("movefixture", directory, false), http);
        var connection = new WindowsConnection(new("https://kernel.test"), "fixture", new string('b', 43), "Assigned");
        await service.SyncIncrementalAsync("client", [mapping], connection, ct: ct);
        backend.HoldNextFileBatch = true;
        var forced = service.SyncIncrementalAsync("client", [mapping], connection, ct: ct, forceAudit: true);
        try
        {
            await backend.Held.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            var staging = Path.Combine(directory, "staging"); Directory.CreateDirectory(Path.Combine(staging, "nested"));
            await File.WriteAllTextAsync(Path.Combine(staging, "nested", "new.md"), "new data", ct);
            var publication = backend.Publication("source/incoming/nested/new.md");
            Directory.Move(staging, Path.Combine(source, "incoming"));
            await publication.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.False(forced.IsCompleted);
            Assert.Equal("new data"u8.ToArray(), remote["source/incoming/nested/new.md"].Bytes);
            await service.SetMappingEnabledAsync(mapping.MappingId, "client", false, ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
            await forced.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.True(backend.AuditCancelled); Assert.Equal(0, backend.Deletes);
            Assert.Equal("new data", await File.ReadAllTextAsync(Path.Combine(source, "incoming", "nested", "new.md"), ct));
        }
        finally { backend.Release.TrySetResult(); await forced; SqliteConnection.ClearAllPools(); }
    }
}
