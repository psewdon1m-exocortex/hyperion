using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed partial class WindowsReadOnlyJournalRecoveryTests
{
    private static async Task Execute(Fixture f, string sql)
    {
        await using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = f.Database, Pooling = false }.ToString());
        await c.OpenAsync(Ct); using var q = c.CreateCommand(); q.CommandText = sql; await q.ExecuteNonQueryAsync(Ct);
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string link, string existing, nint security);

    private static void Link(string link, string existing)
    {
        if (!CreateHardLinkW(WindowsNativePath.ForFile(link), WindowsNativePath.ForFile(existing), nint.Zero))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }
    private static string Coherence(WindowsIncrementalChangeJournal reader)
        => (string)typeof(WindowsIncrementalChangeJournal).GetField("_coherence", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(reader)!;
    private static WindowsLocalCoherenceCoordinator Coordinator(WindowsIncrementalChangeJournal reader)
        => (WindowsLocalCoherenceCoordinator)typeof(WindowsIncrementalChangeJournal).GetField("_coordinator", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(reader)!;
    private static async Task<ReadOnlyNativeStatus> Drain(WindowsIncrementalChangeJournal reader, List<string> paths)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var status = await reader.TransferStatusAsync((p, _) => { paths.AddRange(p); return Task.FromResult(true); }, Ct);
            if (status is not (ReadOnlyNativeStatus.Verifying or ReadOnlyNativeStatus.Advancing)) return status;
            await Task.Delay(20, Ct);
        }
        throw new TimeoutException("Bounded native outside witness did not converge.");
    }

    [Fact, Trait("Lane", "Live"), Trait("Qualification", "ReadOnlyExternalHardlinks")]
    public async Task ForeignHardlinkPreservesSubscriptionAndUnknownWhileInsideEditReachesDurableHandoff()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Actual NTFS required"); return; }
        await using var f = new Fixture(); var outside = Path.Combine(f.Directory, "outside.md");
        await File.WriteAllTextAsync(outside, "outside", Ct);
        long generation;
        await using (var reader = await f.Open())
        {
            generation = (await Session(reader).ReadStateAsync(Ct)).Binding.SubscriptionGeneration;
            Link(outside + ".link", outside);
            await File.WriteAllTextAsync(Path.Combine(f.Source, "one.md"), "real edit", Ct);
            var paths = new List<string>(); Assert.Equal(ReadOnlyNativeStatus.Ready, await Drain(reader, paths));
            Assert.Contains("one.md", paths);
            var state = await Session(reader).ReadStateAsync(Ct);
            Assert.True(state.Cursor.Valid); Assert.Equal(generation, state.Binding.SubscriptionGeneration);
            Assert.Equal("Unknown", state.SourceCycle); Assert.Equal("Unknown", state.LocalCompleteness);
            Assert.True(await Scalar(f, "SELECT COUNT(*) FROM local_coherence_unresolved") > 0);
            Assert.Equal(0, await Scalar(f, "SELECT COUNT(*) FROM local_coherence_dispositions d JOIN local_coherence_unresolved u ON u.coherence_id=d.coherence_id AND u.usn=d.usn WHERE d.kind<>2 OR d.sha256<>u.sha256"));
            Assert.Equal(0, await Scalar(f, "SELECT audited_through FROM incremental_reader_external_cut"));
            var bounds = await Coordinator(reader).QueryJournalAsync(Ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Session(reader).RecoverReadOnlyChangeSubscriptionAsync(
                state.Binding, bounds, Ct));
            Assert.False(await reader.CompleteVerifiedAuditAsync(1, _ => Task.FromResult(false), Ct));
            Assert.Equal(0, await Scalar(f, "SELECT audited_through FROM incremental_reader_external_cut"));
            Assert.True(await reader.CompleteVerifiedAuditAsync(2, _ => Task.FromResult(true), Ct));
            await File.WriteAllTextAsync(Path.Combine(f.Source, "one.md"), "later edit", Ct);
            Assert.Equal(ReadOnlyNativeStatus.Ready, await Drain(reader, paths));
            for (var i = 0; i < 10; i++) await Session(reader).RetireReadOnlyExternalHistoryAsync(Coherence(reader), Ct);
            Assert.True(await Scalar(f, "SELECT retired_observations FROM incremental_reader_external_cut") > 0);
        }
        await using var resumed = await f.Open(); Assert.True(resumed.Resumed);
        Assert.Equal(generation, (await Session(resumed).ReadStateAsync(Ct)).Binding.SubscriptionGeneration);
        await File.WriteAllTextAsync(Path.Combine(f.Source, "one.md"), "after restart", Ct);
        var after = new List<string>(); Assert.Equal(ReadOnlyNativeStatus.Ready, await Drain(resumed, after)); Assert.Contains("one.md", after);
    }

    [Theory, InlineData(false), InlineData(true), Trait("Lane", "Live"), Trait("Qualification", "ReadOnlyExternalHardlinks")]
    public async Task ForeignHardlinkBurstUsesBoundedPrefixesWithoutReplacementAndResumesInterruptedProof(bool deletedAfterPrefix)
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Actual NTFS required"); return; }
        await using var f = new Fixture(); var files = new List<string>();
        for (var i = 0; i < 140; i++) { var name = Path.Combine(f.Directory, "foreign-" + i); await File.WriteAllTextAsync(name, "outside", Ct); files.Add(name); }
        long generation;
        await using (var reader = await f.Open())
        {
            generation = (await Session(reader).ReadStateAsync(Ct)).Binding.SubscriptionGeneration;
            foreach (var name in files) Link(name + ".link", name);
            if (deletedAfterPrefix) foreach (var name in files) { File.Delete(name + ".link"); File.Delete(name); }
            await File.WriteAllTextAsync(Path.Combine(f.Source, "one.md"), "queued during burst", Ct);
            var paths = new List<string>();
            var prefixes = 0;
            Coordinator(reader).ExternalHardlinkProofOpened = _ =>
            {
                if (++prefixes == 2) throw new OperationCanceledException("Interrupted after the first committed native prefix");
                return Task.CompletedTask;
            };
            await Assert.ThrowsAsync<OperationCanceledException>(() => reader.TransferStatusAsync((p, _) => { paths.AddRange(p); return Task.FromResult(true); }, Ct));
            Assert.True((await Session(reader).ReadStateAsync(Ct)).Cursor.Valid);
            Assert.Empty(paths);
        }
        await using var resumed = await f.Open(); Assert.True(resumed.Resumed);
        var changed = new List<string>(); Assert.Equal(ReadOnlyNativeStatus.Ready, await Drain(resumed, changed)); Assert.Contains("one.md", changed);
        Assert.Equal(generation, (await Session(resumed).ReadStateAsync(Ct)).Binding.SubscriptionGeneration);
        Assert.Equal(1, await Scalar(f, "SELECT COUNT(*) FROM local_source_roots"));
        Assert.Equal(1, await Scalar(f, "SELECT COUNT(*) FROM incremental_reader_external_cut"));
    }

    [Fact, Trait("Lane", "Live"), Trait("Qualification", "ReadOnlyExternalHardlinks")]
    public async Task OpenOutsideWriterWithInsideAliasNeverQualifiesAsForeign()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Actual NTFS required"); return; }
        await using var f = new Fixture(); var outside = Path.Combine(f.Directory, "outside.md");
        await File.WriteAllTextAsync(outside, "outside", Ct);
        await using var held = new FileStream(outside, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        await using var reader = await f.Open();
        Link(Path.Combine(f.Source, "inside.md"), outside);
        await held.WriteAsync("actual inside bytes"u8.ToArray(), Ct); await held.FlushAsync(Ct);
        Assert.Equal(ReadOnlyNativeStatus.RequiresAudit, await Drain(reader, []));
        var state = await Session(reader).ReadStateAsync(Ct); Assert.False(state.Cursor.Valid); Assert.Equal("ReadOnlyNamespaceUncertain", state.GapCode);
        Assert.True(await Scalar(f, "SELECT COUNT(*) FROM local_coherence_unresolved") > 0);
        await held.DisposeAsync();
        Assert.Equal("actual inside bytes", await File.ReadAllTextAsync(Path.Combine(f.Source, "inside.md"), Ct));
    }

    [Fact, Trait("Lane", "Live"), Trait("Qualification", "ReadOnlyExternalHardlinks")]
    public async Task InsideAliasCreatedAfterNativeWitnessCannotInstallTheStaleCut()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Actual NTFS required"); return; }
        await using var f = new Fixture(); var outside = Path.Combine(f.Directory, "outside.md");
        await File.WriteAllTextAsync(outside, "outside", Ct); await using var reader = await f.Open();
        Link(outside + ".link", outside); var observed = 0;
        Coordinator(reader).ExternalHardlinkProofOpened = _ =>
        {
            if (Interlocked.Increment(ref observed) == 1) Link(Path.Combine(f.Source, "racing.md"), outside);
            return Task.CompletedTask;
        };
        Assert.Equal(ReadOnlyNativeStatus.RequiresAudit, await Drain(reader, []));
        Assert.True(observed > 0); Assert.False((await Session(reader).ReadStateAsync(Ct)).Cursor.Valid);
        Assert.Equal(0, await Scalar(f, "SELECT COUNT(*) FROM sqlite_schema WHERE name='incremental_reader_external_cut'"));
    }

    [Fact, Trait("Lane", "Live"), Trait("Qualification", "ReadOnlyExternalHardlinks")]
    public async Task CancellationAtExternalWitnessRetainsSameSubscriptionAndPendingInsideEdit()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Actual NTFS required"); return; }
        await using var f = new Fixture(); var outside = Path.Combine(f.Directory, "outside.md");
        await File.WriteAllTextAsync(outside, "outside", Ct); long generation;
        await using (var reader = await f.Open())
        {
            generation = (await Session(reader).ReadStateAsync(Ct)).Binding.SubscriptionGeneration;
            Link(outside + ".link", outside); await File.WriteAllTextAsync(Path.Combine(f.Source, "one.md"), "retained", Ct);
            Coordinator(reader).ExternalHardlinkProofOpened = _ => throw new OperationCanceledException("isolated witness cancellation");
            await Assert.ThrowsAsync<OperationCanceledException>(() => reader.TransferAsync((_, _) => Task.FromResult(true), Ct));
            Assert.True((await Session(reader).ReadStateAsync(Ct)).Cursor.Valid);
            Assert.Equal(0, await Scalar(f, "SELECT COUNT(*) FROM sqlite_schema WHERE name='incremental_reader_external_cut'"));
        }
        await using var resumed = await f.Open(); Assert.True(resumed.Resumed);
        var paths = new List<string>(); Assert.Equal(ReadOnlyNativeStatus.Ready, await Drain(resumed, paths)); Assert.Contains("one.md", paths);
        Assert.Equal(generation, (await Session(resumed).ReadStateAsync(Ct)).Binding.SubscriptionGeneration);
    }

    [Theory, InlineData(false), InlineData(true), Trait("Lane", "Live"), Trait("Qualification", "ReadOnlyExternalHardlinks")]
    public async Task RepeatedForeignHardlinksHaveBoundedAuditedHistoryIncludingTerminalDeletion(bool deleted)
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Actual NTFS required"); return; }
        await using var f = new Fixture(); await using var queue = await AuditQueue(f); await using var reader = await f.Open();
        var generation = (await Session(reader).ReadStateAsync(Ct)).Binding.SubscriptionGeneration;
        var paths = new List<string>();
        for (var cycle = 0; cycle < 40; cycle++)
        {
            var outside = Path.Combine(f.Directory, "outside-" + cycle);
            await File.WriteAllTextAsync(outside, "outside", Ct); Link(outside + ".link", outside);
            if (deleted) { File.Delete(outside + ".link"); File.Delete(outside); }
            Assert.Equal(ReadOnlyNativeStatus.Ready, await Drain(reader, paths));
            var epoch = await CompletedAudit(f, queue);
            Assert.True(await reader.CompleteVerifiedAuditAsync(epoch, token => queue.IsCompletedAuditAsync("mapping", 1, epoch, token), Ct));
            for (var batch = 0; batch < 30; batch++)
                if (await Session(reader).RetireReadOnlyExternalHistoryAsync(Coherence(reader), Ct) == 0) break;
            Assert.Equal(generation, (await Session(reader).ReadStateAsync(Ct)).Binding.SubscriptionGeneration);
            Assert.InRange(await Scalar(f, "SELECT COUNT(*) FROM local_coherence_unresolved"), 0, 256);
        }
        Assert.Empty(paths); Assert.Equal(1, await Scalar(f, "SELECT COUNT(*) FROM local_source_roots"));
        Assert.True(await Scalar(f, "SELECT retired_observations FROM incremental_reader_external_cut") >= 39);
        Assert.Equal(0, await Scalar(f, "SELECT ABS((SELECT bytes FROM local_coherence_format)-(SELECT SUM(bytes) FROM local_coherence_roots))"));
        Assert.Equal(0, await Scalar(f, "SELECT ABS((SELECT SUM(unresolved_count) FROM local_coherence_roots)-(SELECT COUNT(*) FROM local_coherence_unresolved))"));
        Assert.Equal(0, await Scalar(f, "SELECT COUNT(*) FROM pragma_foreign_key_check"));
    }

    [Theory, InlineData(2), InlineData(3), Trait("Lane", "Live"), Trait("Qualification", "ReadOnlyExternalHardlinks")]
    public async Task CurrentNativeOutsideWitnessValidatesBothFileIdWidths(int major)
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Actual NTFS required"); return; }
        await using var f = new Fixture(); var outside = Path.Combine(f.Directory, "outside");
        await File.WriteAllTextAsync(outside, "outside", Ct); Link(outside + ".link", outside);
        await using var source = await WindowsLocalNamespaceSource.OpenAsync(f.Source, Ct);
        await using var directory = await WindowsLocalNamespaceSource.OpenAsync(f.Directory, Ct);
        await using var scan = await directory.OpenDirectoryAsync(new("candidate", directory.RootProof.Handle.FileId128, "", directory.RootProof.Handle.CreationTime, "claim"), Ct);
        var entries = new List<LocalNamespaceEntry>();
        while (true) { var page = await scan.ReadPageAsync(Ct); entries.AddRange(page.Entries); if (page.End) break; }
        var file = Assert.Single(entries, x => x.Name == "outside");
        var claim = new WindowsOutsideHardlinkProof.Claim((ushort)major, major == 3 ? file.FileId128 : file.FileId128[..16], 0);
        using var proof = WindowsOutsideHardlinkProof.Open(source.RootProof, [claim], Ct);
        proof.Validate(Ct); Assert.True(proof.Covers(claim));
        Link(Path.Combine(f.Source, "changed-inside"), outside);
        Assert.Throws<IOException>(() => proof.Validate(Ct));
    }

    [Theory, InlineData("format"), InlineData("digest"), InlineData("writer"), Trait("Lane", "Live"), Trait("Qualification", "ReadOnlyExternalHardlinks")]
    public async Task UnknownFormatCorruptEvidenceOrForeignConsumerCannotInstallReaderOutsideWitness(string failure)
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Actual NTFS required"); return; }
        await using var f = new Fixture(); var outside = Path.Combine(f.Directory, "outside");
        await File.WriteAllTextAsync(outside, "outside", Ct); await using var reader = await f.Open();
        var session = Session(reader); var generation = (await session.ReadStateAsync(Ct)).Binding.SubscriptionGeneration;
        Link(outside + ".link", outside);
        await Coordinator(reader).ObserveChangesAsync(session, Coherence(reader), Ct);
        var count = await Scalar(f, "SELECT COUNT(*) FROM local_coherence_unresolved"); Assert.True(count > 0);
        if (failure == "format") await Execute(f, "CREATE TABLE incremental_reader_external_cut(unrecognized TEXT)");
        if (failure == "digest") await Execute(f, "UPDATE local_coherence_unresolved SET sha256='corrupt'");
        if (failure == "writer") await Execute(f, "CREATE TABLE local_cycle_foreign_consumer(pinned TEXT)");
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.TransferAsync((_, _) => Task.FromResult(true), Ct));
        Assert.Equal(count, await Scalar(f, "SELECT COUNT(*) FROM local_coherence_unresolved"));
        Assert.Equal(1, generation); Assert.Equal(1, await Scalar(f, "SELECT COUNT(*) FROM local_source_roots WHERE valid=1"));
        Assert.Equal(1, await Scalar(f, "SELECT COUNT(*) FROM local_source_roots"));
    }

    [Theory, InlineData(false), InlineData(true), Trait("Lane", "Live"), Trait("Qualification", "ReadOnlyExternalHardlinks")]
    public async Task CorruptPersistedWitnessOrCutCannotHideNewUnknownObservations(bool cut)
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Actual NTFS required"); return; }
        await using var f = new Fixture(); var outside = Path.Combine(f.Directory, "outside");
        await File.WriteAllTextAsync(outside, "outside", Ct); await using var reader = await f.Open(); Link(outside + ".link", outside);
        Assert.Equal(ReadOnlyNativeStatus.Ready, await Drain(reader, []));
        var before = await Scalar(f, "SELECT COUNT(*) FROM local_coherence_unresolved"); Assert.True(before > 0);
        await Execute(f, cut ? "UPDATE incremental_reader_external_cut SET cut_usn=cut_usn+1" : "UPDATE incremental_reader_external_cut SET witness='{}'");
        Link(outside + ".later", outside);
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.TransferAsync((_, _) => Task.FromResult(true), Ct));
        Assert.True(await Scalar(f, "SELECT COUNT(*) FROM local_coherence_unresolved") >= before);
        Assert.Equal(1, await Scalar(f, "SELECT COUNT(*) FROM local_source_roots WHERE valid=1"));
    }

    [Fact, Trait("Lane", "Live"), Trait("Qualification", "ReadOnlyExternalHardlinks")]
    public async Task UnacknowledgedDirtyHandoffRetriesSamePathWithoutGapOrCheckpointLoss()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Actual NTFS required"); return; }
        await using var f = new Fixture(); var outside = Path.Combine(f.Directory, "outside");
        await File.WriteAllTextAsync(outside, "outside", Ct); await using var reader = await f.Open(); Link(outside + ".link", outside);
        await File.WriteAllTextAsync(Path.Combine(f.Source, "one.md"), "pending", Ct);
        var refused = new List<string>();
        for (var attempt = 0; attempt < 100 && refused.Count == 0; attempt++)
        {
            Assert.Contains(await reader.TransferStatusAsync((p, _) => { refused.AddRange(p); return Task.FromResult(false); }, Ct), new[] { ReadOnlyNativeStatus.Verifying, ReadOnlyNativeStatus.Advancing });
            if (refused.Count == 0) await Task.Delay(20, Ct);
        }
        Assert.Contains("one.md", refused); Assert.True((await Session(reader).ReadStateAsync(Ct)).Cursor.Valid);
        var accepted = new List<string>(); Assert.Equal(ReadOnlyNativeStatus.Ready, await Drain(reader, accepted)); Assert.Contains("one.md", accepted);
        Assert.Equal(1, await Scalar(f, "SELECT COUNT(*) FROM local_source_roots"));
    }

    [Fact, Trait("Lane", "Live"), Trait("Qualification", "ReadOnlyExternalHardlinks")]
    public async Task AppliedDuplicateInboxCanRetireBeforeMembershipQualificationWithoutErasingUnknownOrDirtyData()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Actual NTFS required"); return; }
        await using var f = new Fixture(); var outside = Path.Combine(f.Directory, "outside");
        await File.WriteAllTextAsync(outside, "outside", Ct); await using var reader = await f.Open();
        Link(outside + ".link", outside); await File.WriteAllTextAsync(Path.Combine(f.Source, "one.md"), "actual dirty", Ct);
        await Coordinator(reader).ObserveChangesAsync(Session(reader), Coherence(reader), Ct);
        var unknown = await Scalar(f, "SELECT COUNT(*) FROM local_coherence_unresolved"); Assert.True(unknown > 0);
        var inbox = (await Session(reader).ReadStateAsync(Ct)).InboxRecords; Assert.True(inbox > 0);
        var retired = 0;
        for (var batch = 0; batch < 32; batch++)
        {
            var result = await Session(reader).RetireReadOnlyAppliedInboxBatchAsync(Coherence(reader), Ct);
            retired += result.Rows; if (result.Rows == 0) break;
        }
        Assert.True(retired > 0); Assert.True((await Session(reader).ReadStateAsync(Ct)).InboxRecords < inbox);
        Assert.Equal(unknown, await Scalar(f, "SELECT COUNT(*) FROM local_coherence_unresolved"));
        Assert.Equal(unknown, await Scalar(f, "SELECT COUNT(*) FROM local_coherence_dispositions WHERE kind=2"));
        Assert.Equal(0, await Scalar(f, "SELECT COUNT(*) FROM local_coherence_dispositions d JOIN local_coherence_unresolved u ON u.coherence_id=d.coherence_id AND u.usn=d.usn WHERE d.kind<>2 OR d.sha256<>u.sha256"));
        var paths = new List<string>(); Assert.Equal(ReadOnlyNativeStatus.Ready, await Drain(reader, paths)); Assert.Contains("one.md", paths);
    }

    [Fact, Trait("Lane", "Live"), Trait("Qualification", "ReadOnlyExternalHardlinks")]
    public async Task TwoReadersCatchUpDuringContinuingForeignTrafficWithoutReplacingSubscriptions()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Actual NTFS required"); return; }
        await using var f = new Fixture(); await using var g = new Fixture();
        var traffic = Path.Combine(f.Directory, "traffic"); Directory.CreateDirectory(traffic);
        var outside = Path.Combine(traffic, "outside"); await File.WriteAllTextAsync(outside, "outside", Ct);
        await using var first = await f.Open(); await using var second = await g.Open();
        Link(outside + ".link", outside);
        for (var i = 0; i < 8000; i++) await File.WriteAllTextAsync(Path.Combine(traffic, "file-" + i), "initial traffic", Ct);
        await File.WriteAllTextAsync(Path.Combine(f.Source, "one.md"), "first actual edit", Ct);
        await File.WriteAllTextAsync(Path.Combine(g.Source, "one.md"), "second actual edit", Ct);
        var a = new List<string>(); var b = new List<string>(); var complete = false;
        var timer = System.Diagnostics.Stopwatch.StartNew();
        for (var round = 0; round < 30 && timer.Elapsed < TimeSpan.FromSeconds(45); round++)
        {
            // Keep producing unrelated volume events until BOTH subscribers
            // catch up. A quiet finite burst cannot expose the former 2s/page
            // backlog growth or the two readers' own SQLite feedback.
            for (var i = 0; i < 800; i++) await File.WriteAllTextAsync(Path.Combine(traffic, "file-" + i), "round " + round, Ct);
            var one = await first.TransferStatusAsync((p, _) => { a.AddRange(p); return Task.FromResult(true); }, Ct);
            var two = await second.TransferStatusAsync((p, _) => { b.AddRange(p); return Task.FromResult(true); }, Ct);
            Assert.NotEqual(ReadOnlyNativeStatus.RequiresAudit, one); Assert.NotEqual(ReadOnlyNativeStatus.RequiresAudit, two);
            Assert.True((await Session(first).ReadStateAsync(Ct)).Cursor.Valid); Assert.True((await Session(second).ReadStateAsync(Ct)).Cursor.Valid);
            if (one == ReadOnlyNativeStatus.Ready && two == ReadOnlyNativeStatus.Ready) { complete = true; break; }
            await Task.Delay(one == ReadOnlyNativeStatus.Advancing || two == ReadOnlyNativeStatus.Advancing ? 25 : 2000, Ct);
        }
        Assert.True(complete, "Both native readers must catch the continuing input within the declared bounded fixture.");
        Assert.Contains("one.md", a); Assert.Contains("one.md", b);
        Assert.Equal(1, (await Session(first).ReadStateAsync(Ct)).Binding.SubscriptionGeneration);
        Assert.Equal(1, (await Session(second).ReadStateAsync(Ct)).Binding.SubscriptionGeneration);
    }
}
