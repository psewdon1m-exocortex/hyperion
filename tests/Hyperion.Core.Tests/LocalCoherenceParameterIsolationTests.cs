using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Hyperion.Core;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed partial class LocalCoherenceTests
{
    [Fact]
    public async Task MixedV2V3PagesKeepEveryRawHashDispositionAndReplayIndependent()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Requires Windows native filesystem fixture"); return; }
        await using var f=await Fixture.Create();
        await using var coordinator=await WindowsLocalCoherenceCoordinator.OpenAsync(f.Source,Ct);
        await using var session=await f.Open(coordinator);
        var anchor=await coordinator.BuildAnchorAsync(session,cancellationToken:Ct);
        anchor=await coordinator.ObserveChangesAsync(session,anchor.CoherenceId,Ct);
        while((await session.RetireCoherenceInboxBatchAsync(anchor.CoherenceId,Ct)).Rows>0){}
        var original=(await session.ReadStateAsync(Ct)).Cursor;
        var native=NativeFileIds(f.File);
        var expected=new SortedDictionary<long,(byte[] Raw,int Kind)>();
        for(var pageNumber=0;pageNumber<2;pageNumber++)
        {
            var cursor=(await session.ReadStateAsync(Ct)).Cursor;
            var next=cursor.NextReadUsn;
            var records=new List<byte[]>();
            var count=pageNumber==0?128:4;
            for(var index=0;index<count;index++)
            {
                var ordinal=pageNumber*128+index;
                var major=(ushort)(ordinal%3==0?2:3);
                var shift=major==3?16:0;
                var known=ordinal%4==1;
                var raw=new byte[96+8*(ordinal%3)];
                BinaryPrimitives.WriteUInt32LittleEndian(raw,(uint)raw.Length);
                BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(4),major);
                var node=known?(major==2?native.Wire:native.Id):new string('f',major==2?16:32);
                Convert.FromHexString(node).CopyTo(raw,8);
                Convert.FromHexString(new string('e',major==2?16:32)).CopyTo(raw,major==2?16:24);
                BinaryPrimitives.WriteInt64LittleEndian(raw.AsSpan(24+shift),next);
                BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(40+shift),ordinal==64?0x10000u:ordinal%2==0?1u:2u);
                BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(56+shift),16);
                BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(58+shift),(ushort)(60+shift));
                Encoding.Unicode.GetBytes(ordinal.ToString("x8")).CopyTo(raw,60+shift);
                expected.Add(next,(raw,ordinal>=64?2:known?1:0));
                records.Add(raw);next+=raw.Length;
            }
            var payload=new byte[8+records.Sum(x=>x.Length)];
            BinaryPrimitives.WriteInt64LittleEndian(payload,next);
            var offset=8;foreach(var raw in records){raw.CopyTo(payload,offset);offset+=raw.Length;}
            var captured=await session.CapturePageAsync(cursor,UsnRecordParser.Parse(cursor.JournalIdHex,cursor.NextReadUsn,payload),Ct);
            Assert.False(captured.Duplicate);
            var applied=await session.ApplyNextCoherenceAsync(anchor.CoherenceId,cursor.NextReadUsn,Ct);
            Assert.Equal(count,applied.Records);
            Assert.Equal(pageNumber==0?48:0,applied.Outside);
            Assert.Equal(pageNumber==0?64:4,applied.Unresolved);
            var replay=await session.ApplyNextCoherenceAsync(anchor.CoherenceId,cursor.NextReadUsn,Ct);
            Assert.True(replay.Replayed);Assert.Equal(applied.AppliedUsn,replay.AppliedUsn);
            Assert.Equal(applied.Records,replay.Records);Assert.Equal(applied.Outside,replay.Outside);Assert.Equal(applied.Unresolved,replay.Unresolved);
        }
        await using(var connection=await f.Connection())
        {
            await using var query=connection.CreateCommand();
            query.CommandText="SELECT i.usn,i.payload,i.byte_count,d.sha256,d.kind FROM local_source_inbox i JOIN local_coherence_dispositions d ON d.coherence_id=$id AND d.usn=i.usn WHERE i.usn>=$start ORDER BY i.usn";
            query.Parameters.AddWithValue("$id",anchor.CoherenceId);query.Parameters.AddWithValue("$start",original.NextReadUsn);
            await using var reader=await query.ExecuteReaderAsync(Ct);var seen=0;
            while(await reader.ReadAsync(Ct))
            {
                var row=expected[reader.GetInt64(0)];
                Assert.Equal(row.Raw,(byte[])reader.GetValue(1));Assert.Equal(row.Raw.Length+64,reader.GetInt64(2));
                Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(row.Raw)),reader.GetString(3));Assert.Equal(row.Kind,reader.GetInt32(4));seen++;
            }
            Assert.Equal(132,seen);
        }
        var rawUnknown=await f.Scalar("SELECT group_concat(usn||':'||hex(payload)||':'||sha256,';') FROM (SELECT usn,payload,sha256 FROM local_coherence_unresolved WHERE usn>="+original.NextReadUsn+" ORDER BY usn)");
        var retired=0;while(true){var batch=await session.RetireCoherenceInboxBatchAsync(anchor.CoherenceId,Ct);retired+=batch.Rows;if(batch.Rows==0)break;}
        Assert.Equal(132,retired);
        Assert.Equal(68L,await f.Scalar("SELECT COUNT(*) FROM local_coherence_unresolved WHERE usn>="+original.NextReadUsn));
        Assert.Equal(rawUnknown,await f.Scalar("SELECT group_concat(usn||':'||hex(payload)||':'||sha256,';') FROM (SELECT usn,payload,sha256 FROM local_coherence_unresolved WHERE usn>="+original.NextReadUsn+" ORDER BY usn)"));
        await f.Evidence("n11-mixed-parameter-isolation",new{records=132,v2AndV3=true,rawLengths=new[]{96,104,112},outside=48,known=16,unknown=68,rawHashKindExact=true,replayExact=true,retired,unknownRawRetained=true});
    }
}
