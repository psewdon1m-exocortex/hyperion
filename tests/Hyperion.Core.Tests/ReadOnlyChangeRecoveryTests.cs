using Microsoft.Data.Sqlite;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed partial class ReadOnlyChangeRecoveryTests
{
    [Theory]
    [InlineData(1,2)][InlineData(2,4)][InlineData(3,300)][InlineData(10,300)]
    public void NativeRetriesEnterBoundedCooldownInsteadOfPermanentFallback(int failures,int seconds)
        =>Assert.Equal(TimeSpan.FromSeconds(seconds),Hyperion.Windows.WindowsIncrementalSyncScheduler.NativeRetryDelay(failures));
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly LocalJournalBounds Bounds = new(IdentityOnlyJournalTests.Journal, 100, 0, 1000, 2, 4, false);
    private sealed class Fixture : IAsyncDisposable
    {
        internal readonly string Directory = Path.Combine(Path.GetTempPath(), "neptune-reader-recovery-" + Guid.NewGuid().ToString("N"));
        internal string Database => Path.Combine(Directory, "reader.db");
        internal HyperionStateStore Store = null!;
        internal LocalSourceBinding Binding = null!;
        internal static async Task<Fixture> Create()
        {
            var f = new Fixture(); System.IO.Directory.CreateDirectory(f.Directory);
            f.Store = new(f.Database); await f.Store.InitializeAsync(Ct);
            await f.Store.AddMappingAsync(new("mapping", "client", f.Directory, true, DateTimeOffset.UtcNow), Ct);
            f.Binding = new("profile", "client", "mapping", f.Directory, "11111111-1111-1111-1111-111111111111", "12345678", "NTFS", new('a',32), 100, 1, "legacy-change-reader-v1", "windows-raw-nfc-v1");
            return f;
        }
        internal Task<LocalSourceJournalSession> Open(LocalSourceBinding? binding = null, LocalJournalBounds? bounds = null)
            => Store.OpenLocalJournalSessionAsync(binding ?? Binding, bounds ?? Bounds, (bounds ?? Bounds).FirstUsn, new(MinimumFreeDiskBytes:0), LocalJournalReadMode.IdentityOnly, Ct);
        internal async Task<object?[]> Original()
        {
            await using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource=Database, Pooling=false }.ToString());
            await c.OpenAsync(Ct); using var q=c.CreateCommand();
            q.CommandText="SELECT cursor,valid,gap_epoch,gap_code,inbox_records,inbox_bytes FROM local_source_roots ORDER BY rowid LIMIT 1";
            await using var r=await q.ExecuteReaderAsync(Ct); Assert.True(await r.ReadAsync(Ct));
            return Enumerable.Range(0,r.FieldCount).Select(r.GetValue).Cast<object?>().ToArray();
        }
        public ValueTask DisposeAsync()
        {
            var property=typeof(HyperionStateStore).GetProperty("ConnectionString",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!;
            using var ownPool=new SqliteConnection((string)property.GetValue(Store)!);
            SqliteConnection.ClearPool(ownPool);
            var path=Path.GetFullPath(Directory);
            if (!path.StartsWith(Path.GetFullPath(Path.GetTempPath())+"neptune-reader-recovery-",StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Owned fixture escaped temp root.");
            System.IO.Directory.Delete(path,true);return ValueTask.CompletedTask;
        }
    }

    [Theory]
    [InlineData(false)][InlineData(true)]
    public async Task GappedReaderGetsFreshGenerationButRetainsOriginalCursorInboxAndGap(bool journalReplaced)
    {
        await using var f=await Fixture.Create();
        await using(var session=await f.Open())
        {
            var state=await session.ReadStateAsync(Ct);
            var page=UsnRecordParser.ParseIdentityOnly(Bounds.JournalIdHex,100,IdentityOnlyJournalTests.Frame(100));
            await session.CapturePageAsync(state.Cursor,page,Ct); await session.MarkGapAsync("JournalGap",Ct);
            var original=await f.Original(); Assert.Equal(3L,original[4]);
            var freshBounds=Bounds with { FirstUsn=500,NextUsn=2000,JournalIdHex=journalReplaced?"2222222222222222":Bounds.JournalIdHex };
            await session.RecoverReadOnlyChangeSubscriptionAsync(f.Binding,freshBounds,Ct);
            var fresh=await session.ReadStateAsync(Ct);
            Assert.True(fresh.Cursor.Valid);Assert.Equal(2,fresh.Binding.SubscriptionGeneration);Assert.Equal(2000,fresh.Cursor.NextReadUsn);
            Assert.Equal(freshBounds.JournalIdHex,fresh.Cursor.JournalIdHex);
            Assert.Equal("Unknown",fresh.SourceCycle);Assert.Equal("Unknown",fresh.LocalCompleteness);Assert.Empty(await session.ReadInboxAsync(cancellationToken:Ct));
            Assert.Equal(original,await f.Original());
            var other=new HyperionStateStore(f.Database);
            var binding=await other.ResolveReadOnlyChangeBindingAsync(f.Binding,Ct);Assert.Equal(2,binding.SubscriptionGeneration);
            await Assert.ThrowsAnyAsync<IOException>(()=>other.OpenLocalJournalSessionAsync(binding,Bounds with { NextUsn=2000 },2000,new(MinimumFreeDiskBytes:0),LocalJournalReadMode.IdentityOnly,Ct));
        }
        var resumed=await f.Store.ResolveReadOnlyChangeBindingAsync(f.Binding,Ct);
        await using var reopened=await f.Open(resumed,Bounds with { NextUsn=2000,JournalIdHex=journalReplaced?"2222222222222222":Bounds.JournalIdHex });
        var reopenedState=await reopened.ReadStateAsync(Ct);
        Assert.Equal(2,reopenedState.Binding.SubscriptionGeneration);Assert.True(reopenedState.Cursor.Valid);
    }

    [Theory]
    [InlineData("LegacyWrite")][InlineData("Rebound")][InlineData("InvalidCursor")]
    public async Task OtherGapReasonsRemainBlockedAndUnmodified(string reason)
    {
        await using var f=await Fixture.Create();await using var session=await f.Open();
        await session.MarkGapAsync(reason,Ct);var before=await f.Original();
        var error=await Assert.ThrowsAsync<LocalSourceGapException>(()=>session.RecoverReadOnlyChangeSubscriptionAsync(f.Binding,Bounds,Ct));
        Assert.Equal(reason,error.Code);Assert.Equal(before,await f.Original());
    }

    [Theory]
    [InlineData("profile")][InlineData("client")][InlineData("mapping")][InlineData("volume")][InlineData("incarnation")][InlineData("rules")]
    public async Task ForeignIdentityCannotBeReboundByAutomaticRecovery(string field)
    {
        await using var f=await Fixture.Create();await using var session=await f.Open();await session.MarkGapAsync("JournalGap",Ct);
        var before=await f.Original();var binding=field switch
        {
            "profile"=>f.Binding with { ProfileId="other" },"client"=>f.Binding with { ClientId="other" },
            "mapping"=>f.Binding with { MappingId="other" },"volume"=>f.Binding with { VolumeGuid="22222222-2222-2222-2222-222222222222" },
            "incarnation"=>f.Binding with { RootIncarnation=200 },_=>f.Binding with { RulesVersion="protected-writer" }
        };
        await Assert.ThrowsAsync<InvalidDataException>(()=>session.RecoverReadOnlyChangeSubscriptionAsync(binding,Bounds,Ct));
        Assert.Equal(before,await f.Original());
    }

    [Fact]
    public async Task RecoveryHistoryIsBoundedWithoutDeletingOldEvidence()
    {
        await using var f=await Fixture.Create();await using var session=await f.Open();
        for(var generation=1;generation<SubscriptionRetention.MaximumSubscriptions;generation++)
        {
            Assert.Equal(generation >= SubscriptionRetention.CleanupTrigger - 1, await session.ReadOnlyRetentionDueAsync(Ct));
            await session.MarkGapAsync("JournalGap",Ct);
            await session.RecoverReadOnlyChangeSubscriptionAsync(f.Binding,Bounds,Ct);
        }
        await session.MarkGapAsync("JournalGap",Ct);var before=await f.Original();
        var error=await Assert.ThrowsAsync<LocalSourceGapException>(()=>session.RecoverReadOnlyChangeSubscriptionAsync(f.Binding,Bounds,Ct));
        Assert.Equal("SubscriptionCapacity",error.Code);Assert.Equal(before,await f.Original());
        Assert.Equal(1024,(await session.ReadStateAsync(Ct)).Binding.SubscriptionGeneration);
    }

    [Fact]
    public async Task CancelledRecoveryDoesNotSwitchTheOwnedRoot()
    {
        await using var f=await Fixture.Create();await using var session=await f.Open();await session.MarkGapAsync("JournalGap",Ct);
        var before=await session.ReadStateAsync(Ct);using var cancel=new CancellationTokenSource();cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>session.RecoverReadOnlyChangeSubscriptionAsync(f.Binding,Bounds,cancel.Token));
        Assert.Equal(before,await session.ReadStateAsync(Ct));
    }

    [Fact]
    public async Task NamedReaderCannotUseAutomaticReadOnlyRecovery()
    {
        await using var f=await Fixture.Create();
        await using var session=await f.Store.OpenLocalJournalSessionAsync(f.Binding,Bounds,100,new(MinimumFreeDiskBytes:0),Ct);
        await session.MarkGapAsync("JournalGap",Ct);var before=await f.Original();
        await Assert.ThrowsAsync<InvalidOperationException>(()=>session.RecoverReadOnlyChangeSubscriptionAsync(f.Binding,Bounds,Ct));
        Assert.Equal(before,await f.Original());
    }
}
