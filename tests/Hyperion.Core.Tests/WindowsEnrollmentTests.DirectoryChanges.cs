using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Hyperion.Windows;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed partial class WindowsEnrollmentTests
{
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
