using System.Reflection;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Hyperion.Core.Tests;

[Collection("Native fresh cycle")]
public sealed partial class WindowsReadOnlyJournalRecoveryTests
{
    private static CancellationToken Ct=>TestContext.Current.CancellationToken;
    private sealed class Fixture:IAsyncDisposable
    {
        internal readonly string Directory=Path.Combine(Environment.GetEnvironmentVariable("HYPERION_FRESH_CYCLE_TEST_ROOT")??Path.GetTempPath(),"readonly-gap-"+Guid.NewGuid().ToString("N"));
        internal string Source=>Path.Combine(Directory,"source");
        internal string Database=>Path.Combine(Directory,"reader.db");
        internal SyncMapping Mapping=>new("mapping","client",Source,true,DateTimeOffset.UtcNow);
        internal Fixture(){System.IO.Directory.CreateDirectory(Source);File.WriteAllText(Path.Combine(Source,"one.md"),"old!");File.WriteAllText(Path.Combine(Directory,"settings.json"),"{\"preserve\":true}");}
        internal Task<WindowsIncrementalChangeJournal> Open(Func<bool,CancellationToken,Task>? ready=null)
            =>WindowsIncrementalChangeJournal.OpenAsync(Database,"profile",Mapping,Ct,ready);
        internal async Task<object?[]> Original()
        {
            await using var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=Database,Pooling=false}.ToString());await c.OpenAsync(Ct);
            using var q=c.CreateCommand();q.CommandText="SELECT cursor,valid,gap_epoch,gap_code,inbox_records,inbox_bytes FROM local_source_roots ORDER BY rowid LIMIT 1";
            await using var r=await q.ExecuteReaderAsync(Ct);Assert.True(await r.ReadAsync(Ct));return Enumerable.Range(0,r.FieldCount).Select(r.GetValue).Cast<object?>().ToArray();
        }
        public ValueTask DisposeAsync()
        {
            var store=new HyperionStateStore(Database);var property=typeof(HyperionStateStore).GetProperty("ConnectionString",BindingFlags.NonPublic|BindingFlags.Instance)!;
            using var ownPool=new SqliteConnection((string)property.GetValue(store)!);SqliteConnection.ClearPool(ownPool);
            var parent=Path.GetFullPath(Environment.GetEnvironmentVariable("HYPERION_FRESH_CYCLE_TEST_ROOT")??Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar;
            var path=Path.GetFullPath(Directory);if(!path.StartsWith(parent,StringComparison.OrdinalIgnoreCase)||!Path.GetFileName(path).StartsWith("readonly-gap-",StringComparison.Ordinal))throw new InvalidOperationException("Owned native fixture escaped.");
            System.IO.Directory.Delete(path,true);return ValueTask.CompletedTask;
        }
    }
    [Fact, Trait("Lane", "Live")]
    public async Task ExhaustedReadOnlyEvidenceRebuildsOnceAndKeepsTheOriginal()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Windows NTFS required"); return; }
        await using var f = new Fixture();
        await using (var first = await f.Open()) await Session(first).MarkGapAsync("JournalGap", Ct);
        await using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = f.Database, Pooling = false }.ToString()))
        {
            await db.OpenAsync(Ct);
            using var command = db.CreateCommand();
            command.CommandText = """
                UPDATE local_coherence_roots SET status=2,bytes=1073725184,error='CoherenceCapacity';
                UPDATE local_coherence_format SET bytes=1073725184;
                """;
            Assert.Equal(2, await command.ExecuteNonQueryAsync(Ct));
        }
        var before = await f.Original();
        var audits = 0;
        await using (var rebuilt = await f.Open((resumed, _) =>
        {
            Assert.False(resumed);
            audits++;
            return Task.CompletedTask;
        }))
        {
            Assert.False(rebuilt.Resumed);
            Assert.True(await rebuilt.TransferAsync((_, _) => Task.FromResult(true), Ct));
        }
        Assert.Equal(1, audits);
        await using (var restarted = await f.Open()) Assert.True(restarted.Resumed);
        Assert.Equal(before, await f.Original());
        Assert.Equal("old!", File.ReadAllText(Path.Combine(f.Source, "one.md")));
        var replacement = f.Directory + "-reader-v2";
        Assert.True(File.Exists(Path.Combine(replacement, "reader.db")));
        var candidate = new HyperionStateStore(Path.Combine(replacement, "reader.db"));
        var property = typeof(HyperionStateStore).GetProperty("ConnectionString", BindingFlags.NonPublic | BindingFlags.Instance)!;
        using var pool = new SqliteConnection((string)property.GetValue(candidate)!);
        SqliteConnection.ClearPool(pool);
        Directory.Delete(replacement, true);
    }

    private static LocalSourceJournalSession Session(WindowsIncrementalChangeJournal journal)
        =>(LocalSourceJournalSession)typeof(WindowsIncrementalChangeJournal).GetField("_session",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(journal)!;

    [Fact,Trait("Lane","Live")]
    public async Task ActualNativeGapReanchorsPreservesOriginalAndResumesNewEditsAfterRestart()
    {
        if(!OperatingSystem.IsWindows()){Assert.Skip("Actual NTFS fixture required");return;}
        await using var f=new Fixture();
        await using(var original=await f.Open())
        {
            Assert.True(await original.TransferAsync((_,_)=>Task.FromResult(true),Ct));
            await Session(original).MarkGapAsync("JournalGap",Ct);
        }
        var old=await f.Original();Assert.Equal("JournalGap",old[3]);var auditObligations=0;
        await using(var recovered=await f.Open((resumed,_)=>
        {
            Assert.False(resumed);auditObligations++;
            File.WriteAllText(Path.Combine(f.Source,"one.md"),"during-recovery");
            return Task.CompletedTask;
        }))
        {
            Assert.False(recovered.Resumed);Assert.Equal(2,(await Session(recovered).ReadStateAsync(Ct)).Binding.SubscriptionGeneration);
            var paths=new List<string>();Assert.True(await recovered.TransferAsync((p,_)=>{paths.AddRange(p);return Task.FromResult(true);},Ct));
            // A new anchor is metadata, not a byte baseline. The required
            // audit reads the during-rebuild edit even if it is part of that
            // anchor rather than a post-anchor dirty-path observation.
            Assert.Empty(paths);Assert.Equal("during-recovery",await File.ReadAllTextAsync(Path.Combine(f.Source,"one.md"),Ct));
            Assert.Equal(old,await f.Original());
        }
        Assert.Equal(1,auditObligations);
        await using(var resumed=await f.Open((wasResumed,_)=>{Assert.True(wasResumed);return Task.CompletedTask;}))
        {
            Assert.True(resumed.Resumed);var paths=new List<string>();
            Assert.True(await resumed.TransferAsync((p,_)=>{paths.AddRange(p);return Task.FromResult(true);},Ct));Assert.Empty(paths);
            await File.WriteAllTextAsync(Path.Combine(f.Source,"one.md"),"later",Ct);
            Assert.True(await resumed.TransferAsync((p,_)=>{paths.AddRange(p);return Task.FromResult(true);},Ct));Assert.Contains("one.md",paths);
        }
        Assert.Equal("{\"preserve\":true}",await File.ReadAllTextAsync(Path.Combine(f.Directory,"settings.json"),Ct));
    }

    [Fact,Trait("Lane","Live")]
    public async Task InterruptedReplacementBeforeAnchorReusesFreshGenerationAndRequiresAuditAgain()
    {
        if(!OperatingSystem.IsWindows()){Assert.Skip("Actual NTFS fixture required");return;}
        await using var f=new Fixture();
        await using(var original=await f.Open())await Session(original).MarkGapAsync("JournalGap",Ct);
        var old=await f.Original();
        await Assert.ThrowsAsync<OperationCanceledException>(()=>f.Open((resumed,_)=>
        {Assert.False(resumed);throw new OperationCanceledException("Isolated crash boundary before fresh anchor");}));
        await using(var retry=await f.Open((resumed,_)=>{Assert.False(resumed);return Task.CompletedTask;}))
        {
            Assert.Equal(2,(await Session(retry).ReadStateAsync(Ct)).Binding.SubscriptionGeneration);
            Assert.True(await retry.TransferAsync((_,_)=>Task.FromResult(true),Ct));
        }
        Assert.Equal(old,await f.Original());
    }

    [Fact,Trait("Lane","Live")]
    public async Task ChangedNativeRootIncarnationCannotBeRecoveredAsTheOldFolder()
    {
        if(!OperatingSystem.IsWindows()){Assert.Skip("Actual NTFS fixture required");return;}
        await using var f=new Fixture();
        await using(var original=await f.Open())await Session(original).MarkGapAsync("JournalGap",Ct);
        var old=await f.Original();System.IO.Directory.Move(f.Source,f.Source+"-retained");System.IO.Directory.CreateDirectory(f.Source);
        await Assert.ThrowsAsync<InvalidDataException>(()=>f.Open());Assert.Equal(old,await f.Original());
        Assert.Equal("old!",await File.ReadAllTextAsync(Path.Combine(f.Source+"-retained","one.md"),Ct));
    }

    [Fact,Trait("Lane","Live")]
    public async Task RetainedWriterScopeCannotBeOpenedOrRecoveredByTheReadOnlyAdapter()
    {
        if(!OperatingSystem.IsWindows()){Assert.Skip("Actual NTFS fixture required");return;}
        await using var f=await WindowsFreshCycleTests.Fixture.Create();await using var writer=await f.Open();
        await using var native=await WindowsLocalNamespaceSource.OpenAsync(f.Source,Ct);var proof=native.RootProof;
        var binding=new LocalSourceBinding("audit","client","mapping",f.Source,proof.VolumeGuid,proof.Handle.LegacyVolumeSerial.ToString("x8"),"NTFS",proof.Handle.FileId128,proof.Handle.CreationTime,1,"legacy-change-reader-v1","windows-raw-nfc-v1");
        var error=await Assert.ThrowsAsync<InvalidOperationException>(()=>f.Store.ResolveReadOnlyChangeBindingAsync(binding,Ct));
        Assert.Contains("writer",error.Message);Assert.Equal(1L,await f.Scalar("SELECT COUNT(*) FROM local_cycle_scopes"));
    }

    [Fact,Trait("Lane","Live")]
    public async Task DirectoryObservationRequiresFreshAuditRatherThanReplayingTheSameCheckpointForever()
    {
        if(!OperatingSystem.IsWindows()){Assert.Skip("Actual NTFS fixture required");return;}
        await using var f=new Fixture();
        await using(var original=await f.Open())
        {
            Directory.CreateDirectory(Path.Combine(f.Source,"child"));
            await File.WriteAllTextAsync(Path.Combine(f.Source,"child","note.md"),"first",Ct);
            Assert.False(await original.TransferAsync((_,_)=>Task.FromResult(true),Ct));
        }
        var old=await f.Original();Assert.Equal("ReadOnlyNamespaceUncertain",old[3]);
        await using(var rebuilt=await f.Open((resumed,_)=>{Assert.False(resumed);return Task.CompletedTask;}))
        {
            Assert.Equal(2,(await Session(rebuilt).ReadStateAsync(Ct)).Binding.SubscriptionGeneration);
            Assert.True(await rebuilt.TransferAsync((_,_)=>Task.FromResult(true),Ct));
            await File.WriteAllTextAsync(Path.Combine(f.Source,"child","note.md"),"second",Ct);
            var changed=new List<string>();Assert.True(await rebuilt.TransferAsync((p,_)=>{changed.AddRange(p);return Task.FromResult(true);},Ct));
            Assert.Contains("child/note.md",changed);
        }
        Assert.Equal(old,await f.Original());
    }

    [Fact,Trait("Lane","Live")]
    public async Task HealthyQualifiedReaderCannotAllocateAnUnnecessaryReplacement()
    {
        if(!OperatingSystem.IsWindows()){Assert.Skip("Actual NTFS fixture required");return;}
        await using var f=new Fixture();await using var reader=await f.Open();var session=Session(reader);var before=await session.ReadStateAsync(Ct);
        await using var native=await WindowsLocalCoherenceCoordinator.OpenWithModeAsync(f.Source,LocalJournalReadMode.IdentityOnly,Ct);
        var bounds=await native.QueryJournalAsync(Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>session.RecoverReadOnlyChangeSubscriptionAsync(before.Binding,bounds,Ct));
        Assert.Equal(before,await session.ReadStateAsync(Ct));
    }

    [Fact,Trait("Lane","Live")]
    public async Task RetainedReaderSnapshotsRecoverAtTheActualNativeRootWithoutChangingOriginalIndexes()
    {
        var input=Environment.GetEnvironmentVariable("HYPERION_RETAINED_READER_SNAPSHOTS");
        if(!OperatingSystem.IsWindows()||input is null){Assert.Skip("Explicit private retained snapshots required");return;}
        using var manifest=System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(input,Ct));
        var options=new System.Text.Json.JsonSerializerOptions{PropertyNameCaseInsensitive=true};
        var receipts=new List<object>();
        foreach(var row in manifest.RootElement.GetProperty("rows").EnumerateArray())
        {
            var snapshot=Path.GetFullPath(row.GetProperty("snapshot").GetString()!);
            Assert.StartsWith(Path.GetFullPath(Path.GetDirectoryName(input)!+"/../private/retained-reader-snapshots")+Path.DirectorySeparatorChar,snapshot,StringComparison.OrdinalIgnoreCase);
            var original=row.GetProperty("source").GetString()!;
            var expected=row.GetProperty("sourceSHA256Unchanged").GetString()!;
            string Hash(string p){using var f=new FileStream(p,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(f));}
            Assert.Equal(expected,Hash(original));
            var store=new HyperionStateStore(snapshot);var mapping=Assert.Single(await store.ListMappingsAsync(Ct));
            string root;LocalSourceBinding binding;object[] old;
            async Task<SqliteConnection> Connection(){var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=snapshot,Pooling=false}.ToString());await c.OpenAsync(Ct);return c;}
            await using(var c=await Connection())
            {
                using var q=c.CreateCommand();q.CommandText="SELECT r.root_key,r.binding_json,r.cursor,r.valid,r.gap_epoch,r.gap_code FROM local_source_roots r JOIN local_source_active a ON a.root_key=r.root_key";
                await using var r=await q.ExecuteReaderAsync(Ct);Assert.True(await r.ReadAsync(Ct));root=r.GetString(0);binding=System.Text.Json.JsonSerializer.Deserialize<LocalSourceBinding>(r.GetString(1),options)!;
                old=Enumerable.Range(2,4).Select(r.GetValue).ToArray();Assert.Equal("JournalGap",old[3]);
            }
            var mandatoryAudit=0;var observed=0;var clean=false;string? observedGap=null;
            await using(var journal=await WindowsIncrementalChangeJournal.OpenAsync(snapshot,binding.ProfileId,mapping,Ct,(resumed,_)=>
            {Assert.False(resumed);mandatoryAudit++;return Task.CompletedTask;}))
            {
                var state=await Session(journal).ReadStateAsync(Ct);Assert.True(state.Cursor.Valid);Assert.Equal(binding.SubscriptionGeneration+1,state.Binding.SubscriptionGeneration);
                clean=await journal.TransferAsync((paths,_)=>{observed+=paths.Count;return Task.FromResult(true);},Ct);
                if(!clean)
                {
                    // These actual roots are live, not a controlled quiet
                    // fixture. New membership uncertainty must retain fallback
                    // and another audit obligation, never a clean/native PASS.
                    var uncertain=await Session(journal).ReadStateAsync(Ct);
                    Assert.False(uncertain.Cursor.Valid);Assert.Equal("ReadOnlyNamespaceUncertain",uncertain.GapCode);observedGap=uncertain.GapCode;
                }
                Assert.Equal("Unknown",state.SourceCycle);Assert.Equal("Unknown",state.LocalCompleteness);
                await using var c=await Connection();using var q=c.CreateCommand();q.CommandText="SELECT cursor,valid,gap_epoch,gap_code FROM local_source_roots WHERE root_key=$root";q.Parameters.AddWithValue("$root",root);
                await using var r=await q.ExecuteReaderAsync(Ct);Assert.True(await r.ReadAsync(Ct));Assert.Equal(old,Enumerable.Range(0,4).Select(r.GetValue).ToArray());
            }
            Assert.Equal(1,mandatoryAudit);Assert.Equal(expected,Hash(original));
            receipts.Add(new{sourceName=Path.GetFileName(mapping.LocalPath),snapshot,freshAnchorQualified=true,subsequentNativeObservation=clean?"QUALIFIED":"UNCERTAIN_AUDIT_REQUIRED",observedGap,nativeContinuityPassClaimed=clean,mandatoryByteAuditObligations=mandatoryAudit,oldGapAndCursorRetained=true,originalDatabaseSHA256=expected,originalDatabaseBytesUnchanged=true,changedPathsObserved=observed,noSourceContentWrites=true,noProductionHttpRequests=true});
        }
        Assert.Equal(2,receipts.Count);
        var receiptName=Path.GetFileName(input).Replace("retained-reader-snapshots","retained-native-recovery",StringComparison.Ordinal);
        await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(input)!,receiptName),System.Text.Json.JsonSerializer.Serialize(new{status="PASS_RETAINED_GAP_REPLACEMENT_ORIGINAL_PRESERVATION_AND_SAFE_OBSERVATION_CLASSIFICATION",receipts,productionRecovered=false,mandatoryAuditNotReplacedByMetadata=true},new System.Text.Json.JsonSerializerOptions{WriteIndented=true}),Ct);
    }

    [Fact,Trait("Lane","Live")]
    public async Task ActualRetiredJournalPrefixOnOwnedNtfsVolumeRecoversWithoutCursorInjection()
    {
        var ownershipPath=Environment.GetEnvironmentVariable("HYPERION_RECOVERY_OWNED_VOLUME");
        if(!OperatingSystem.IsWindows()||ownershipPath is null){Assert.Skip("Explicit owned NTFS volume required; shared host journal must not be aged");return;}
        using var ownership=System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(ownershipPath,Ct));var owner=ownership.RootElement;
        Assert.Contains(owner.GetProperty("owner").GetString(),new[]{"neptune-journal-recovery-20261206","hyperion032-local-native-20261208"});
        Assert.Equal("R",owner.GetProperty("drive").GetString());
        var fixtureRoot=Path.GetFullPath(owner.GetProperty("fixture").GetString()!).TrimEnd(Path.DirectorySeparatorChar);
        Assert.Equal("R:\\",Path.GetPathRoot(fixtureRoot),StringComparer.OrdinalIgnoreCase);
        Assert.NotEqual(Path.GetPathRoot(Environment.SystemDirectory),Path.GetPathRoot(fixtureRoot),StringComparer.OrdinalIgnoreCase);
        Assert.Equal(fixtureRoot,Path.GetFullPath(Environment.GetEnvironmentVariable("HYPERION_FRESH_CYCLE_TEST_ROOT")!).TrimEnd(Path.DirectorySeparatorChar));
        await using var f=new Fixture();Assert.StartsWith(fixtureRoot+Path.DirectorySeparatorChar,f.Source,StringComparison.OrdinalIgnoreCase);
        long originalCursor;string journalId;
        await using(var reader=await f.Open())
        {
            var state=await Session(reader).ReadStateAsync(Ct);originalCursor=state.Cursor.NextReadUsn;journalId=state.Cursor.JournalIdHex;
        }
        await using var volume=await WindowsLocalCoherenceCoordinator.OpenWithModeAsync(f.Source,LocalJournalReadMode.IdentityOnly,Ct);
        Assert.Contains(volume.RootProof.VolumeGuid,owner.GetProperty("volumeUniqueId").GetString()!,StringComparison.OrdinalIgnoreCase);
        var aging=Path.Combine(fixtureRoot,"gap-aging-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(aging);
        var bounds=await volume.QueryJournalAsync(Ct);var watch=System.Diagnostics.Stopwatch.StartNew();var files=0;
        try
        {
            while(bounds.FirstUsn<=originalCursor)
            {
                Assert.True(watch.Elapsed<TimeSpan.FromSeconds(120),"Owned journal prefix did not retire within declared time budget");Assert.True(files<65536);
                for(var i=0;i<512;i++)
                {
                    Ct.ThrowIfCancellationRequested();var path=Path.Combine(aging,"event-"+(files++).ToString("x8"));
                    File.WriteAllBytes(path,[1]);File.Delete(path);
                }
                bounds=await volume.QueryJournalAsync(Ct);Assert.Equal(journalId,bounds.JournalIdHex);
            }
        }
        finally { Directory.Delete(aging,false); }
        Assert.True(bounds.FirstUsn>originalCursor);var audit=0;
        await using(var recovered=await f.Open((resumed,_)=>{Assert.False(resumed);audit++;return Task.CompletedTask;}))
        {
            var state=await Session(recovered).ReadStateAsync(Ct);Assert.True(state.Cursor.Valid);Assert.Equal(2,state.Binding.SubscriptionGeneration);
            Assert.True(await recovered.TransferAsync((_,_)=>Task.FromResult(true),Ct));
            var old=await f.Original();Assert.Equal(originalCursor,old[0]);Assert.Equal(0L,old[1]);Assert.Equal("JournalGap",old[3]);
        }
        Assert.Equal(1,audit);Assert.Equal("old!",await File.ReadAllTextAsync(Path.Combine(f.Source,"one.md"),Ct));
        var output=Environment.GetEnvironmentVariable("HYPERION_RECOVERY_EVIDENCE")!;
        await File.WriteAllTextAsync(Path.Combine(output,"actual-retired-prefix.json"),System.Text.Json.JsonSerializer.Serialize(new{status="PASS_ACTUAL_PRIVATE_NTFS_JOURNAL_GAP_RECOVERY",originalCursor,retainedFirstUsn=bounds.FirstUsn,journalId,filesCreatedDeleted=files,elapsedMilliseconds=watch.ElapsedMilliseconds,newGeneration=2,mandatoryByteAuditObligations=audit,journalResets=0,cursorSqlInjections=0,sharedHostJournalChanged=false,sourceBytesPreserved=true}),Ct);
    }
}
