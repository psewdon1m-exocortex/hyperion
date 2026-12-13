using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Hyperion.Windows;
using Xunit;

namespace Hyperion.Core.Tests;

[Collection("Native fresh cycle")]
public sealed partial class WindowsEnrollmentTests
{
    [Theory,Trait("Lane","Live"),Trait("Qualification","ReadOnlyExternalHardlinks")]
    [InlineData(false,false)][InlineData(true,false)][InlineData(false,true)]
    public async Task NativeFailureRecoveryRequiresFullAuditAndRefusesInvalidRetainedEvidence(bool disableDuringBackoff,bool invalidRetained)
    {
        if(!OperatingSystem.IsWindows()){Assert.Skip("Actual NTFS fixture required");return;}
        var ct=TestContext.Current.CancellationToken;
        var parent=Environment.GetEnvironmentVariable("HYPERION_FRESH_CYCLE_TEST_ROOT")??Path.GetTempPath();
        var directory=Path.Combine(parent,"reader-service-"+Guid.NewGuid().ToString("N"));var source=Path.Combine(directory,"source");Directory.CreateDirectory(source);
        var file=Path.Combine(source,"note.md");await File.WriteAllTextAsync(file,"same",ct);
        var hash=Convert.ToHexStringLower(SHA256.HashData("same"u8));
        var remote=new ConcurrentDictionary<string,CorpusItem>(StringComparer.Ordinal){["source"]=new(true,[],null),["source/note.md"]=new(false,"same"u8.ToArray(),hash)};
        var state=new HyperionStateStore(Path.Combine(directory,"hyperion.db"));await state.InitializeAsync(ct);
        var mapping=new SyncMapping("reader-mapping","client",source,true,DateTimeOffset.UtcNow);await state.AddMappingAsync(mapping,ct);
        await state.UpsertSyncFileAsync(new(mapping.MappingId,"note.md",4,new(File.GetLastWriteTimeUtc(file)),hash,$"\"sha256-{hash}\"","synced",DateTimeOffset.UtcNow,null),ct);
        var preferences=new WindowsPreferencesStore(directory);preferences.Write(WindowsPreferences.Default);var savedPreferences=await File.ReadAllBytesAsync(Path.Combine(directory,"preferences.json"),ct);
        using var backend=new CorpusMetadataHandler(new Handler("Assigned"),remote);using var http=new HttpClient(backend);
        await using var service=new WindowsSyncService(new("reader-service",directory,false),http);
        var connection=new WindowsConnection(new("https://kernel.test"),"fixture",new string('b',43),"Assigned");
        Assert.Equal(0,(await service.SyncIncrementalAsync("client",[mapping],connection,ct:ct)).DeferredFiles);
        var database=Path.Combine(directory,"incremental-sync",Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(mapping.MappingId))),"native.db");
        async Task<long> Generation()
        {
            await using var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=database,Pooling=false}.ToString());await db.OpenAsync(ct);
            using var q=db.CreateCommand();q.CommandText="SELECT binding_json FROM local_source_roots r JOIN local_source_active a ON a.root_key=r.root_key";
            using var json=JsonDocument.Parse((string)(await q.ExecuteScalarAsync(ct))!);return json.RootElement.GetProperty("subscriptionGeneration").GetInt64();
        }
        var scheduler=typeof(WindowsSyncService).GetField("_incremental",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(service)!;
        var roots=(System.Collections.IEnumerable)scheduler.GetType().GetField("_roots",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(scheduler)!;
        var pair=roots.Cast<object>().Single();var root=pair.GetType().GetProperty("Value")!.GetValue(pair)!;
        object Field(string name)=>root.GetType().GetField(name,BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(root)!;
        await using(var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=database,Pooling=false}.ToString()))
        {
            await db.OpenAsync(ct);using var q=db.CreateCommand();
            // Owned fixture only: deterministic loss of the retained source
            // cursor. The real shared volume journal is never changed.
            q.CommandText=invalidRetained?"CREATE TABLE incremental_reader_external_cut(unrecognized INTEGER)":"UPDATE local_source_roots SET valid=0,gap_epoch=gap_epoch+1,gap_code='JournalGap' WHERE root_key IN(SELECT root_key FROM local_source_active)";
            var changed=await q.ExecuteNonQueryAsync(ct);if(!invalidRetained)Assert.Equal(1,changed);
        }
        var timer=Stopwatch.StartNew();
        while(invalidRetained?!((Task)Field("Native")).IsCompleted:(int)Field("NativeUncertainties")==0)
        {Assert.True(timer.Elapsed<TimeSpan.FromSeconds(10));await Task.Delay(20,ct);}
        var before=service.LegacyContentReads.Files;
        var recovery=service.SyncIncrementalAsync("client",[mapping],connection,ct:ct);
        if(invalidRetained)
        {
            Assert.False((bool)Field("RearmNative"));Assert.False((bool)Field("NativeAuditVerified"));
            Assert.Contains("NativeStateInvalid",(string)Field("TrackingNotice"));
            var result=await recovery.WaitAsync(TimeSpan.FromSeconds(20),ct);
            Assert.Equal(0,result.DeferredFiles);Assert.True((bool)Field("NativeAuditVerified"));
            Assert.False((bool)Field("RearmNative"));Assert.Equal(1,await Generation());
            Assert.True(service.LegacyContentReads.Files>before,"Invalid retained metadata still requires a fresh byte audit.");
            await using var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=database,Pooling=false}.ToString());await db.OpenAsync(ct);
            using var q=db.CreateCommand();q.CommandText="SELECT COUNT(*) FROM pragma_table_info('incremental_reader_external_cut') WHERE name='unrecognized'";
            Assert.Equal(1L,await q.ExecuteScalarAsync(ct));
        }
        else if(disableDuringBackoff)
        {
            while((bool)Field("RearmNative") || ((Task)Field("Native")).IsCompleted)
            {Assert.True(timer.Elapsed<TimeSpan.FromSeconds(10));await Task.Delay(5,ct);}
            var actor=(Task)Field("Native");
            Assert.True(((TaskCompletionSource)Field("NativeReady")).Task.IsCompleted,"Tracking cooldown must not keep the completed sync busy.");
            await service.SetMappingEnabledAsync(mapping.MappingId,"client",false,ct).WaitAsync(TimeSpan.FromSeconds(5),ct);
            await recovery.WaitAsync(TimeSpan.FromSeconds(5),ct);Assert.True(actor.IsCompleted);
            Assert.False((await state.ListMappingsAsync(ct)).Single().Enabled);Assert.Equal(1,await Generation());
        }
        else
        {
            var result=await recovery.WaitAsync(TimeSpan.FromSeconds(20),ct);
            // The completed fallback sync may finish during optional native
            // cooldown. Drive later work notifications as the desktop owner
            // does and require a qualified subscription plus its fresh audit.
            timer.Restart();
            while(await Generation()<2 || result.Notices.Count!=0)
            {
                Assert.True(timer.Elapsed<TimeSpan.FromSeconds(20));await Task.Delay(25,ct);
                result=await service.SyncIncrementalAsync("client",[mapping],connection,ct:ct);
            }
            Assert.Equal(0,result.DeferredFiles);Assert.Empty(result.Notices);Assert.Equal(2,await Generation());
            Assert.True(service.LegacyContentReads.Files>=before+2,"The completed fallback audit and fresh native subscription each require an audit.");
            var originalTime=File.GetLastWriteTimeUtc(file);await File.WriteAllTextAsync(file,"edit",ct);File.SetLastWriteTimeUtc(file,originalTime);
            var editHash=Convert.ToHexStringLower(SHA256.HashData("edit"u8));
            timer.Restart();
            while(remote["source/note.md"].Hash!=editHash)
            {Assert.True(timer.Elapsed<TimeSpan.FromSeconds(10));await service.SyncIncrementalAsync("client",[mapping],connection,ct:ct);await Task.Delay(25,ct);}
            Assert.Equal("edit"u8.ToArray(),remote["source/note.md"].Bytes);
        }
        Assert.Equal(savedPreferences,await File.ReadAllBytesAsync(Path.Combine(directory,"preferences.json"),ct));Assert.Equal(0,backend.Deletes);
        // Keep this bounded owned fixture for post-run evidence/cleanup after
        // service/session disposal; no production profile participates.
    }
}
