using Microsoft.Data.Sqlite;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed partial class WindowsReadOnlyJournalRecoveryTests
{
    private static async Task<long> Scalar(Fixture f, string sql)
    {
        await using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = f.Database, Pooling = false }.ToString());
        await db.OpenAsync(Ct); using var q = db.CreateCommand(); q.CommandText = sql;
        return Convert.ToInt64(await q.ExecuteScalarAsync(Ct));
    }

    private static async Task<long> CompletedAudit(Fixture f, IncrementalSyncQueue queue)
    {
        var epoch = await queue.BeginAuditAsync("mapping", 1, Ct);
        // The test's single-file byte baseline is read, not inferred from USN.
        Assert.Equal("old!", await File.ReadAllTextAsync(Path.Combine(f.Source, "one.md"), Ct));
        Assert.True(await queue.SaveAuditMembersAsync("mapping", 1, epoch, [("one.md", false)], Ct));
        Assert.True(await queue.FinishAuditBuildAsync("mapping", 1, epoch, Ct));
        Assert.True(await queue.CompleteAuditAsync("mapping", 1, epoch, TimeSpan.FromMinutes(30), Ct));
        return epoch;
    }

    private static async Task<IncrementalSyncQueue> AuditQueue(Fixture f)
    {
        var queue = await IncrementalSyncQueue.OpenAsync(Path.Combine(f.Directory, "schedule.db"), ct: Ct);
        await queue.ConfigureAsync(new Dictionary<string, (string, bool)> { ["mapping"] = ("fingerprint", true) }, Ct);
        return queue;
    }

    [Fact]
    public async Task ActualNativeReaderSurvives1025ReplacementsCleans256BacklogAndKeepsBoundedHistory()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Actual NTFS fixture required"); return; }
        await using var f = new Fixture(); await using var queue = await AuditQueue(f);
        for (var generation = 1; generation <= 1026; generation++)
        {
            await using var reader = await f.Open(); var session = Session(reader);
            Assert.Equal(generation, (await session.ReadStateAsync(Ct)).Binding.SubscriptionGeneration);
            Assert.True(await reader.TransferAsync((_, _) => Task.FromResult(true), Ct));
            if (generation <= 256) Assert.Equal(generation, await Scalar(f, "SELECT count(*) FROM local_source_roots"));
            if (generation >= 256)
            {
                var epoch = await CompletedAudit(f, queue);
                Assert.True(await reader.CompleteVerifiedAuditAsync(epoch, token => queue.IsCompletedAuditAsync("mapping", 1, epoch, token), Ct));
                // Resume the same bounded maintenance used by idle transfers.
                for (var batch = 0; batch < 10_000; batch++)
                    if (await session.RetireVerifiedReadOnlySubscriptionBatchAsync(Ct) == 0) break;
                Assert.Equal(3, await Scalar(f, "SELECT count(*) FROM local_source_roots"));
                Assert.InRange(await Scalar(f, "SELECT count(*) FROM incremental_reader_retired"), 1, 2);
                Assert.Equal(1, await Scalar(f, "SELECT count(*) FROM incremental_reader_retention"));
            }
            if (generation < 1026) await session.MarkGapAsync("JournalGap", Ct);
            else
            {
                await File.WriteAllTextAsync(Path.Combine(f.Source, "one.md"), "after 1025 replacements", Ct);
                var paths = new List<string>();
                Assert.True(await reader.TransferAsync((p, _) => { paths.AddRange(p); return Task.FromResult(true); }, Ct));
                Assert.Contains("one.md", paths);
            }
        }
        Assert.Equal(0, await Scalar(f, "SELECT count(*) FROM pragma_foreign_key_check"));
        Assert.Equal(0, await Scalar(f, "SELECT abs((SELECT inbox_records FROM local_source_format)-(SELECT count(*) FROM local_source_inbox))"));
        Assert.Equal(0, await Scalar(f, "SELECT abs((SELECT inbox_bytes FROM local_source_format)-(SELECT coalesce(sum(byte_count),0) FROM local_source_inbox))"));
        Assert.Equal(0, await Scalar(f, "SELECT abs((SELECT bytes FROM local_namespace_format)-(SELECT coalesce(sum(bytes),0) FROM local_namespace_candidates))"));
        Assert.Equal(0, await Scalar(f, "SELECT abs((SELECT bytes FROM local_coherence_format)-(SELECT coalesce(sum(bytes),0) FROM local_coherence_roots))"));
        Assert.Equal("{\"preserve\":true}", await File.ReadAllTextAsync(Path.Combine(f.Directory, "settings.json"), Ct));
    }

    [Theory]
    [InlineData("incomplete")][InlineData("pending")][InlineData("disabled")][InlineData("wrong-epoch")][InlineData("cancelled")][InlineData("native-gap")]
    public async Task UnverifiedAuditCannotCloseOrDeleteOldGenerations(string failure)
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Actual NTFS fixture required"); return; }
        await using var f = new Fixture(); await using var queue = await AuditQueue(f);
        for (var n = 0; n < 4; n++) { await using var reader = await f.Open(); await Session(reader).MarkGapAsync("JournalGap", Ct); }
        await using var current = await f.Open();
        Assert.True(await current.TransferAsync((_, _) => Task.FromResult(true), Ct));
        var before = await f.Original(); var epoch = await CompletedAudit(f, queue);
        switch (failure)
        {
            case "incomplete": await queue.RequireAuditAsync("mapping", Ct); break;
            case "pending": await queue.EnqueueAsync("mapping", 1, ["one.md"], ct: Ct); break;
            case "disabled": await queue.DisableAsync("mapping", Ct); break;
            case "wrong-epoch": epoch++; break;
            case "native-gap": await Session(current).MarkGapAsync("JournalGap", Ct); break;
        }
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        if (failure == "cancelled") cancelled.Cancel();
        try
        {
            Assert.False(await current.CompleteVerifiedAuditAsync(epoch,
                token => queue.IsCompletedAuditAsync("mapping", 1, epoch, token), cancelled.Token));
        }
        catch (OperationCanceledException) when (failure == "cancelled") { }
        catch (LocalSourceGapException) when (failure == "native-gap") { }
        Assert.Equal(5, await Scalar(f, "SELECT count(*) FROM local_source_roots"));
        Assert.Equal(before, await f.Original());
        Assert.Equal(0, await Scalar(f, "SELECT count(*) FROM sqlite_schema WHERE name='incremental_reader_retention'"));
    }

    [Fact]
    public async Task CertifiedCleanupResumesAfterRestartAndCannotConsumeNewUnverifiedGenerations()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Actual NTFS fixture required"); return; }
        await using var f = new Fixture(); await using var queue = await AuditQueue(f);
        for (var n = 0; n < 24; n++) { await using var reader = await f.Open(); await Session(reader).MarkGapAsync("JournalGap", Ct); }
        await using (var current = await f.Open())
        {
            Assert.True(await current.TransferAsync((_, _) => Task.FromResult(true), Ct));
            var epoch = await CompletedAudit(f, queue);
            Assert.True(await current.CompleteVerifiedAuditAsync(epoch, token => queue.IsCompletedAuditAsync("mapping", 1, epoch, token), Ct));
            Assert.True(await Scalar(f, "SELECT count(*) FROM local_source_roots") > 3); // bounded pass interrupted by disposal
            await Session(current).MarkGapAsync("JournalGap", Ct);
        }
        for (var n = 0; n < 4; n++)
        {
            await using var reader = await f.Open(); var session = Session(reader);
            for (var batch = 0; batch < 1000; batch++) if (await session.RetireVerifiedReadOnlySubscriptionBatchAsync(Ct) == 0) break;
            Assert.Equal(3 + n + 1, await Scalar(f, "SELECT count(*) FROM local_source_roots"));
            await session.MarkGapAsync("JournalGap", Ct);
        }
    }

    [Theory]
    [InlineData("consumer")][InlineData("format")][InlineData("foreign-binding")][InlineData("active-namespace")]
    public async Task RetentionRefusesForeignConsumersUnknownFormatsBindingsAndActiveGraphs(string failure)
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Actual NTFS fixture required"); return; }
        await using var f = new Fixture(); await using var queue = await AuditQueue(f);
        for (var n = 0; n < 4; n++) { await using var reader = await f.Open(); await Session(reader).MarkGapAsync("JournalGap", Ct); }
        await using var current = await f.Open(); var session = Session(current);
        Assert.True(await current.TransferAsync((_, _) => Task.FromResult(true), Ct));
        var epoch = await CompletedAudit(f, queue);
        var coherence = await session.ResumeReadOnlyCoherenceAsync(Ct);
        Assert.NotNull(coherence);
        await session.CertifyReadOnlyAuditAsync(coherence, epoch, Ct);
        await using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = f.Database, Pooling = false }.ToString()))
        {
            await db.OpenAsync(Ct); using var q = db.CreateCommand();
            q.CommandText = failure switch
            {
                "consumer" => "CREATE TABLE local_parent_reconcile_unknown(original TEXT NOT NULL); INSERT INTO local_parent_reconcile_unknown VALUES('business UNKNOWN original')",
                "format" => "ALTER TABLE incremental_reader_retention ADD COLUMN unknown_version INTEGER",
                "foreign-binding" => "UPDATE incremental_reader_retention SET binding_json=json_set(binding_json,'$.profileId','foreign-profile')",
                _ => "UPDATE local_namespace_active SET candidate_id=(SELECT candidate_id FROM local_namespace_candidates ORDER BY rowid LIMIT 1)"
            };
            await q.ExecuteNonQueryAsync(Ct);
        }
        var before = await f.Original();
        if (failure == "active-namespace") Assert.Equal(0, await session.RetireVerifiedReadOnlySubscriptionBatchAsync(Ct));
        else await Assert.ThrowsAsync<InvalidDataException>(() => session.RetireVerifiedReadOnlySubscriptionBatchAsync(Ct));
        Assert.Equal(5, await Scalar(f, "SELECT count(*) FROM local_source_roots"));
        Assert.Equal(before, await f.Original());
        if (failure == "consumer") Assert.Equal(1, await Scalar(f, "SELECT count(*) FROM local_parent_reconcile_unknown WHERE original='business UNKNOWN original'"));
    }

    [Fact]
    public async Task VerifiedBaselineClosesActualUncertainDirectoryObservationsWithoutChangingBusinessOriginals()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Actual NTFS fixture required"); return; }
        await using var f = new Fixture(); await using var queue = await AuditQueue(f);
        var originalPath = Path.Combine(f.Directory, "business-unknown-original.json");
        var original = "{\"operation\":\"UNKNOWN\",\"payload\":\"must survive\"}";
        await File.WriteAllTextAsync(originalPath, original, Ct);
        await using (var first = await f.Open())
        {
            var child = Path.Combine(f.Source, "child"); Directory.CreateDirectory(child);
            var note = Path.Combine(child, "note.md"); await File.WriteAllTextAsync(note, "new directory observation", Ct);
            Assert.False(await first.TransferAsync((_, _) => Task.FromResult(true), Ct));
            Assert.True(await Scalar(f, "SELECT coalesce(sum(unresolved_count),0) FROM local_coherence_roots") > 0);
            File.Delete(note); Directory.Delete(child);
        }
        for (var generation = 2; generation <= 4; generation++)
        {
            await using var reader = await f.Open();
            Assert.True(await reader.TransferAsync((_, _) => Task.FromResult(true), Ct));
            var epoch = await CompletedAudit(f, queue);
            Assert.True(await reader.CompleteVerifiedAuditAsync(epoch, token => queue.IsCompletedAuditAsync("mapping", 1, epoch, token), Ct));
            if (generation < 4) await Session(reader).MarkGapAsync("JournalGap", Ct);
        }
        Assert.Equal(3, await Scalar(f, "SELECT count(*) FROM local_source_roots"));
        Assert.Equal(1, await Scalar(f, "SELECT count(*) FROM incremental_reader_retired WHERE generation=1 AND observations>0 AND reason='SupersededByVerifiedAudit'"));
        Assert.Equal(original, await File.ReadAllTextAsync(originalPath, Ct));
        Assert.Equal(0, await Scalar(f, "SELECT count(*) FROM pragma_foreign_key_check"));
        Assert.Equal(0, await Scalar(f, "SELECT abs((SELECT inbox_bytes FROM local_source_format)-(SELECT coalesce(sum(byte_count),0) FROM local_source_inbox))"));
    }
}
