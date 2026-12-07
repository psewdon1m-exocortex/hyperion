using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed class HyperionSpoolRelocationTests
{
    [Theory]
    [InlineData("unknown",false)]
    [InlineData("spooled",true)]
    public async Task RealStoredRunReadsCanonicalSpoolWithoutRewritingHistoryOrChangingRecoveryEligibility(string status,bool recoverable)
    {
        using var f=new Fixture();var ct=TestContext.Current.CancellationToken;
        var sourceDb=Path.Combine(f.Legacy,"profiles/default/neptune.db");Directory.CreateDirectory(Path.GetDirectoryName(sourceDb)!);
        var sourceSpool=Path.Combine(f.Legacy,"profiles/default/spool/original.zip");Directory.CreateDirectory(Path.GetDirectoryName(sourceSpool)!);File.WriteAllBytes(sourceSpool,[1,2,3]);
        var state=new HyperionStateStore(sourceDb);await state.InitializeAsync(ct);
        var now=DateTimeOffset.UtcNow;
        var original=new BackupRun("run","project","client",status,sourceSpool,3,Convert.ToHexStringLower(SHA256.HashData([1,2,3])),"retained-receipt",2,1,now,now,"Original state retained",null);
        await state.AddRunAsync(original,ct);SqliteConnection.ClearAllPools();
        var targetDb=Path.Combine(f.Canonical,"profiles/default/hyperion.db");Directory.CreateDirectory(Path.GetDirectoryName(targetDb)!);File.Copy(sourceDb,targetDb);
        var targetSpool=Path.Combine(f.Canonical,"profiles/default/spool/original.zip");Directory.CreateDirectory(Path.GetDirectoryName(targetSpool)!);File.Copy(sourceSpool,targetSpool);File.SetLastWriteTimeUtc(targetSpool,DateTime.UtcNow.AddDays(-3));
        using var alias=ProfileSpoolPaths.RegisterVerifiedMigration(f.Legacy,f.Canonical);
        var current=new HyperionStateStore(targetDb);var read=await current.GetRunAsync("client","run",ct);
        Assert.NotNull(read);Assert.Equal(original with{SpoolPath=Path.GetFullPath(targetSpool)},read);
        var recovery=await current.ListRecoverableRunsAsync("client",ct);
        if(recoverable)Assert.Equal(Path.GetFullPath(targetSpool),Assert.Single(recovery).SpoolPath);
        else Assert.Empty(recovery);
        await current.PruneSpoolAsync(Path.GetDirectoryName(targetSpool)!,ct);Assert.True(File.Exists(targetSpool));
        await using(var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=targetDb,Mode=SqliteOpenMode.ReadOnly,Pooling=false}.ToString()))
        {await db.OpenAsync(ct);await using var q=db.CreateCommand();q.CommandText="SELECT spool_path FROM backup_runs WHERE run_id='run'";Assert.Equal(sourceSpool,await q.ExecuteScalarAsync(ct));}
        File.Delete(read.SpoolPath!);Assert.Equal(new byte[]{1,2,3},File.ReadAllBytes(sourceSpool));
    }
    [Theory]
    [InlineData("hyperion.db")]
    [InlineData("guarded-sync/ns/map/cycle.db")]
    [InlineData("incremental-sync/map/native.db")]
    public void OnlyActiveProfileDatabasesMapTheirOwnSpoolFields(string database)
    {
        using var f=new Fixture();using var alias=ProfileSpoolPaths.RegisterVerifiedMigration(f.Legacy,f.Canonical);
        var db=Path.Combine(f.Canonical,"profiles/default",database);var old=Path.Combine(f.Legacy,"profiles/default/spool/item.spool");
        Assert.Equal(Path.GetFullPath(Path.Combine(f.Canonical,"profiles/default/spool/item.spool")),ProfileSpoolPaths.Resolve(db,old));
        Assert.Throws<InvalidDataException>(()=>ProfileSpoolPaths.Resolve(db,Path.Combine(f.Legacy,"profiles/default/spool/../item.spool")));
        Assert.Throws<InvalidDataException>(()=>ProfileSpoolPaths.Resolve(db,Path.Combine(f.Legacy,"profiles/other/spool/item.spool")));
        var outside=Path.Combine(f.Root,"Neptune-other/profiles/default/spool/item.spool");Assert.Equal(outside,ProfileSpoolPaths.Resolve(db,outside));
        var archive=Path.Combine(f.Canonical,"profiles/default/.update-backups/hyperion.db");Assert.Equal(old,ProfileSpoolPaths.Resolve(archive,old));
    }
    private sealed class Fixture:IDisposable
    {
        public string Root{get;}=Path.Combine(Path.GetTempPath(),"hyperion-spool-alias-"+Guid.NewGuid().ToString("N"));
        public string Legacy=>Path.Combine(Root,"Neptune");public string Canonical=>Path.Combine(Root,"Hyperion");
        public void Dispose(){SqliteConnection.ClearAllPools();if(Directory.Exists(Root))Directory.Delete(Root,true);}
    }
}
