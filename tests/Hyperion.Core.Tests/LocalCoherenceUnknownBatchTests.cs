using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Hyperion.Core;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed partial class LocalCoherenceTests
{
    private static (byte[] Payload,List<(long Usn,byte[] Raw,string Code)> Rows) UnknownBatchPage(long start,int count)
    {
        var rows=new List<(long Usn,byte[] Raw,string Code)>();var next=start;
        for(var index=0;index<count;index++)
        {
            var major=(ushort)(index%2==0?2:3);var shift=major==3?16:0;
            var raw=new byte[96+8*(index%3)];
            BinaryPrimitives.WriteUInt32LittleEndian(raw,(uint)raw.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(4),major);
            Convert.FromHexString(new string('f',major==2?16:32)).CopyTo(raw,8);
            Convert.FromHexString(new string('e',major==2?16:32)).CopyTo(raw,major==2?16:24);
            BinaryPrimitives.WriteInt64LittleEndian(raw.AsSpan(24+shift),next);
            var hardlink=index%17==0;
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(40+shift),hardlink?0x10000u:1u);
            BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(56+shift),16);
            BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(58+shift),(ushort)(60+shift));
            Encoding.Unicode.GetBytes(index.ToString("x8")).CopyTo(raw,60+shift);
            rows.Add((next,raw,hardlink?"HardlinkMembershipUnresolved":"PriorMembershipUncertainty"));next+=raw.Length;
        }
        var payload=new byte[8+rows.Sum(x=>x.Raw.Length)];BinaryPrimitives.WriteInt64LittleEndian(payload,next);
        var offset=8;foreach(var row in rows){row.Raw.CopyTo(payload,offset);offset+=row.Raw.Length;}
        return(payload,rows);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(64)]
    [InlineData(128)]
    public async Task UnknownPageKeepsEveryMixedRawCodeCounterAndReplayThroughRetirement(int count)
    {
        if(!OperatingSystem.IsWindows()){Assert.Skip("Requires Windows native filesystem fixture");return;}
        await using var f=await Fixture.Create();
        await using var coordinator=await WindowsLocalCoherenceCoordinator.OpenAsync(f.Source,Ct);
        await using var session=await f.Open(coordinator);
        var anchor=await coordinator.BuildAnchorAsync(session,cancellationToken:Ct);
        anchor=await coordinator.ObserveChangesAsync(session,anchor.CoherenceId,Ct);
        while((await session.RetireCoherenceInboxBatchAsync(anchor.CoherenceId,Ct)).Rows>0){}
        var cursor=(await session.ReadStateAsync(Ct)).Cursor;var page=UnknownBatchPage(cursor.NextReadUsn,count);
        await session.CapturePageAsync(cursor,UsnRecordParser.Parse(cursor.JournalIdHex,cursor.NextReadUsn,page.Payload),Ct);
        var applied=await session.ApplyNextCoherenceAsync(anchor.CoherenceId,cursor.NextReadUsn,Ct);
        Assert.Equal(count,applied.Records);Assert.Equal(count,applied.Unresolved);Assert.Equal(0,applied.Outside);
        var replay=await session.ApplyNextCoherenceAsync(anchor.CoherenceId,cursor.NextReadUsn,Ct);
        Assert.True(replay.Replayed);Assert.Equal(applied.AppliedUsn,replay.AppliedUsn);Assert.Equal(applied.Unresolved,replay.Unresolved);
        async Task<string> Snapshot()
        {
            await using var db=await f.Connection();await using var q=db.CreateCommand();
            q.CommandText="SELECT usn,payload,sha256,code,bytes FROM local_coherence_unresolved WHERE coherence_id=$id AND usn>=$start ORDER BY usn";
            q.Parameters.AddWithValue("$id",anchor.CoherenceId);q.Parameters.AddWithValue("$start",cursor.NextReadUsn);
            await using var reader=await q.ExecuteReaderAsync(Ct);var index=0;var digest=new StringBuilder();
            while(await reader.ReadAsync(Ct))
            {
                var expected=page.Rows[index++];Assert.Equal(expected.Usn,reader.GetInt64(0));Assert.Equal(expected.Raw,(byte[])reader.GetValue(1));
                var hash=Convert.ToHexStringLower(SHA256.HashData(expected.Raw));Assert.Equal(hash,reader.GetString(2));Assert.Equal(expected.Code,reader.GetString(3));Assert.Equal(expected.Raw.Length+256L,reader.GetInt64(4));
                digest.Append(expected.Usn).Append(':').Append(hash).Append(':').Append(reader.GetString(3)).Append(';');
            }
            Assert.Equal(count,index);return digest.ToString();
        }
        var before=await Snapshot();var retired=0;
        while(true){var batch=await session.RetireCoherenceInboxBatchAsync(anchor.CoherenceId,Ct);retired+=batch.Rows;Assert.InRange(batch.ChangedRows,0,260);if(batch.Rows==0)break;}
        Assert.Equal(count,retired);Assert.Equal(before,await Snapshot());
        Assert.InRange(f.Store.GetLocalCoherenceMetrics().MaximumChangedRows,1,260);
        await f.Evidence("unknown-page-exact-"+count,new{count,mixedV2V3=true,rawLengths=new[]{96,104,112},perRecordCodesExact=true,replayExact=true,retired,unknownRawRetained=true,metrics=f.Store.GetLocalCoherenceMetrics()});
    }

    [Theory]
    [InlineData(2)]
    [InlineData(128)]
    public async Task LateUnknownCollisionRollsBackTheWholeOriginalPrefix(int count)
    {
        if(!OperatingSystem.IsWindows()){Assert.Skip("Requires Windows native filesystem fixture");return;}
        await using var f=await Fixture.Create();
        await using var coordinator=await WindowsLocalCoherenceCoordinator.OpenAsync(f.Source,Ct);
        await using var session=await f.Open(coordinator);
        var anchor=await coordinator.BuildAnchorAsync(session,cancellationToken:Ct);
        anchor=await coordinator.ObserveChangesAsync(session,anchor.CoherenceId,Ct);
        while((await session.RetireCoherenceInboxBatchAsync(anchor.CoherenceId,Ct)).Rows>0){}
        var cursor=(await session.ReadStateAsync(Ct)).Cursor;var page=UnknownBatchPage(cursor.NextReadUsn,count);var collision=page.Rows[^1];
        await session.CapturePageAsync(cursor,UsnRecordParser.Parse(cursor.JournalIdHex,cursor.NextReadUsn,page.Payload),Ct);
        var hash=Convert.ToHexStringLower(SHA256.HashData(collision.Raw));
        await using(var db=await f.Connection())
        {
            await using var q=db.CreateCommand();q.CommandText="INSERT INTO local_coherence_unresolved VALUES($id,$usn,$raw,$hash,$code,$bytes)";
            q.Parameters.AddWithValue("$id",anchor.CoherenceId);q.Parameters.AddWithValue("$usn",collision.Usn);q.Parameters.AddWithValue("$raw",collision.Raw);q.Parameters.AddWithValue("$hash",hash);q.Parameters.AddWithValue("$code",collision.Code);q.Parameters.AddWithValue("$bytes",collision.Raw.Length+256L);await q.ExecuteNonQueryAsync(Ct);
        }
        var where=" WHERE coherence_id='"+anchor.CoherenceId+"'";
        var before=await f.Scalar("SELECT applied_usn||':'||unresolved_count||':'||record_count||':'||bytes||':'||status||':'||coalesce(last_hash,'') FROM local_coherence_roots"+where);
        await Assert.ThrowsAsync<SqliteException>(()=>session.ApplyNextCoherenceAsync(anchor.CoherenceId,cursor.NextReadUsn,Ct));
        Assert.Equal(before,await f.Scalar("SELECT applied_usn||':'||unresolved_count||':'||record_count||':'||bytes||':'||status||':'||coalesce(last_hash,'') FROM local_coherence_roots"+where));
        Assert.Equal(1L,await f.Scalar("SELECT COUNT(*) FROM local_coherence_unresolved"+where+" AND usn>="+cursor.NextReadUsn));
        Assert.Equal(hash,await f.Scalar("SELECT sha256 FROM local_coherence_unresolved"+where+" AND usn="+collision.Usn));
        Assert.Equal(0L,await f.Scalar("SELECT COUNT(*) FROM local_coherence_dispositions"+where+" AND usn>="+cursor.NextReadUsn));
        Assert.Equal((long)count,await f.Scalar("SELECT COUNT(*) FROM local_source_inbox WHERE usn>="+cursor.NextReadUsn));
        await f.Evidence("unknown-page-atomic-collision-"+count,new{count,lastMemberCollision=true,originalPrefixAndRawPreserved=true,noPartialUnknownOrDisposition=true,coherenceReceiptUnchanged=true});
    }
}
