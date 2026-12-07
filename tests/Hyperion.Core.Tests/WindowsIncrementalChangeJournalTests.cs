using Xunit;

namespace Hyperion.Core.Tests;

[Collection("Native fresh cycle")]
public sealed class WindowsIncrementalChangeJournalTests
{
    [Fact, Trait("Lane", "Live")]
    public async Task RejectedQueueCommitReplaysAndFutureCursorNeverClaimsNoChanges()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Requires native NTFS USN reader"); return; }
        var ct = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Environment.GetEnvironmentVariable("HYPERION_FRESH_CYCLE_TEST_ROOT") ?? Path.GetTempPath(), "neptune-native-replay-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(directory, "source"); Directory.CreateDirectory(source);
        var file = Path.Combine(source, "one.md"); await File.WriteAllTextAsync(file, "old!", ct);
        var mapping = new SyncMapping("replay", "client", source, true, DateTimeOffset.UtcNow);
        var database = Path.Combine(directory, "journal.db");
        await using (var journal = await WindowsIncrementalChangeJournal.OpenAsync(database, "replay", mapping, ct))
        {
            Assert.True(await journal.TransferAsync((_, _) => Task.FromResult(true), ct));
            await File.WriteAllTextAsync(file, "new!", ct);
            var rejected = new List<string>();
            Assert.False(await journal.TransferAsync((page, _) => { rejected.AddRange(page); return Task.FromResult(false); }, ct));
            var retry = new List<string>();
            Assert.True(await journal.TransferAsync((page, _) => { retry.AddRange(page); return Task.FromResult(true); }, ct));
            Assert.Contains("one.md", rejected); Assert.Equal(rejected, retry);
        }
        await using (var db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
        {
            await db.OpenAsync(ct); using var command = db.CreateCommand(); command.CommandText = "UPDATE incremental_reader_checkpoint SET after_usn=9223372036854775807";
            Assert.Equal(1, await command.ExecuteNonQueryAsync(ct));
        }
        await using (var journal = await WindowsIncrementalChangeJournal.OpenAsync(database, "replay", mapping, ct))
            await Assert.ThrowsAsync<InvalidDataException>(() => journal.TransferAsync((_, _) => Task.FromResult(true), ct));
        Assert.Equal("new!", await File.ReadAllTextAsync(file, ct));
        await Assert.ThrowsAsync<InvalidDataException>(() => WindowsIncrementalChangeJournal.OpenAsync(database, "replay", mapping with { MappingId = "replacement" }, ct));
    }

    [Fact, Trait("Lane", "Live")]
    public async Task Native100kTreeTransfersOnlyEditsAtRetainedJournalBoundary()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Requires native NTFS USN reader"); return; }
        var audit = Environment.GetEnvironmentVariable("INCREMENTAL_NATIVE100K_AUDIT");
        if (string.IsNullOrWhiteSpace(audit)) { Assert.Skip("Explicit owned 100k fixture directory is required"); return; }
        var ct = TestContext.Current.CancellationToken;
        var directory = Path.Combine(audit, "native100k-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(directory, "source"); Directory.CreateDirectory(source);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (var group = 0; group < 100; group++)
        {
            ct.ThrowIfCancellationRequested();
            var sub = Path.Combine(source, $"d{group:D3}"); Directory.CreateDirectory(sub);
            for (var index = 0; index < 1000; index++) File.WriteAllText(Path.Combine(sub, $"f{index:D4}.md"), "old!");
        }
        var createMilliseconds = watch.ElapsedMilliseconds;
        var mapping = new SyncMapping("native100k", "client100k", source, true, DateTimeOffset.UtcNow);
        var database = Path.Combine(directory, "journal.db");
        var paths = new List<string>();
        Task<bool> Persist(IReadOnlyList<string> page, CancellationToken _) { paths.AddRange(page); return Task.FromResult(true); }
        await using (var journal = await WindowsIncrementalChangeJournal.OpenAsync(database, "native100k", mapping, ct))
        {
            var anchorMilliseconds = watch.ElapsedMilliseconds - createMilliseconds;
            Assert.True(await journal.TransferAsync(Persist, ct));
            Assert.Empty(paths);
            foreach (var path in new[] { "d000/f0000.md", "d050/f0500.md", "d099/f0999.md" })
            {
                var file = Path.Combine(source, path.Replace('/', Path.DirectorySeparatorChar)); var modified = File.GetLastWriteTimeUtc(file);
                File.WriteAllText(file, "new!"); File.SetLastWriteTimeUtc(file, modified);
            }
            var transferStarted = watch.ElapsedMilliseconds;
            Assert.True(await journal.TransferAsync(Persist, ct));
            Assert.Equal(new[] { "d000/f0000.md", "d050/f0500.md", "d099/f0999.md" }, paths.Distinct().Order(StringComparer.Ordinal).ToArray());
            var transferMilliseconds = watch.ElapsedMilliseconds - transferStarted;
            paths.Clear(); Assert.True(await journal.TransferAsync(Persist, ct)); Assert.Empty(paths);
            var report = new { source, database, files = 100000, createMilliseconds, anchorMilliseconds, transferMilliseconds,
                edited = 3, changedPaths = 3, cleanTransferPaths = 0, peakWorkingSetBytes = System.Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64,
                scope = "native metadata membership and USN transfer; not remote byte/receipt acceptance", observedAt = DateTimeOffset.UtcNow };
            await File.WriteAllTextAsync(Path.Combine(directory, "result.json"), System.Text.Json.JsonSerializer.Serialize(report), ct);
        }
        await using (var journal = await WindowsIncrementalChangeJournal.OpenAsync(database, "native100k", mapping, ct))
        {
            Assert.True(journal.Resumed); paths.Clear();
            Assert.True(await journal.TransferAsync(Persist, ct)); Assert.Empty(paths);
        }
    }

    [Fact, Trait("Lane", "Live")]
    public async Task NativeReaderDetectsSameMetadataEditsAndResumesWithoutReplayingTransferredPaths()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Requires native NTFS USN reader"); return; }
        var ct = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Environment.GetEnvironmentVariable("HYPERION_FRESH_CYCLE_TEST_ROOT") ?? Path.GetTempPath(), "neptune-native-changes-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(directory, "source"); Directory.CreateDirectory(source);
        foreach (var name in new[] { "one.md", "two.md" }) await File.WriteAllTextAsync(Path.Combine(source, name), "old!", ct);
        var mapping = new SyncMapping("mapping", "client", source, true, DateTimeOffset.UtcNow);
        var database = Path.Combine(directory, "journal.db");
        var paths = new List<string>();
        Task<bool> Persist(IReadOnlyList<string> page, CancellationToken _) { paths.AddRange(page); return Task.FromResult(true); }
        await using (var journal = await WindowsIncrementalChangeJournal.OpenAsync(database, "nativechanges", mapping, ct))
        {
            Assert.False(journal.Resumed);
            Assert.True(await journal.TransferAsync(Persist, ct));
            paths.Clear();
            var file = Path.Combine(source, "one.md"); var modified = File.GetLastWriteTimeUtc(file);
            await File.WriteAllTextAsync(file, "new!", ct); File.SetLastWriteTimeUtc(file, modified);
            Assert.True(await journal.TransferAsync(Persist, ct));
            Assert.Contains("one.md", paths);
            paths.Clear();
            Assert.True(await journal.TransferAsync(Persist, ct)); Assert.Empty(paths);
        }
        await using (var journal = await WindowsIncrementalChangeJournal.OpenAsync(database, "nativechanges", mapping, ct))
        {
            Assert.True(journal.Resumed);
            paths.Clear();
            Assert.True(await journal.TransferAsync(Persist, ct)); Assert.Empty(paths);
            await File.WriteAllTextAsync(Path.Combine(source, "two.md"), "edit", ct);
            Assert.True(await journal.TransferAsync(Persist, ct));
            Assert.Contains("two.md", paths); Assert.DoesNotContain("one.md", paths);
            await File.WriteAllTextAsync(Path.Combine(source, "new.md"), "new", ct);
            Assert.False(await journal.TransferAsync(Persist, ct));
        }
    }
}
