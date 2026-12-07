using System.Buffers.Binary;
using Hyperion.Core;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed partial class LocalCoherenceTests
{
    [Theory]
    [InlineData("missing")]
    [InlineData("sha256")]
    [InlineData("unknown-payload")]
    [InlineData("unknown-sha256")]
    public async Task BoundedInboxRetirementRefusesCorruptLastMemberBeforeDeletingAnyRecord(string corruption)
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Requires Windows native filesystem fixture"); return; }
        await using var f=await Fixture.Create();
        await using var c=await WindowsLocalCoherenceCoordinator.OpenAsync(f.Source,Ct);
        await using var s=await f.Open(c);
        var anchor=await c.BuildAnchorAsync(s,cancellationToken:Ct);
        anchor=await c.ObserveChangesAsync(s,anchor.CoherenceId,Ct);
        while((await s.RetireCoherenceInboxBatchAsync(anchor.CoherenceId,Ct)).Rows>0){}
        var cursor=(await s.ReadStateAsync(Ct)).Cursor;
        var unknown=corruption.StartsWith("unknown-",StringComparison.Ordinal);
        await s.CapturePageAsync(cursor,UsnRecordParser.Parse(cursor.JournalIdHex,cursor.NextReadUsn,
            SyntheticV3(cursor.NextReadUsn,256,"ffffffffffffffffffffffffffffffff","eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee",unknown?0x10000u:1u)),Ct);
        await s.ApplyNextCoherenceAsync(anchor.CoherenceId,cursor.NextReadUsn,Ct);
        var last=cursor.NextReadUsn+(f.Store.NamespaceStageCapacity-1)*96;
        var predicate="coherence_id='"+anchor.CoherenceId+"' AND usn="+last;
        await f.Sql(corruption switch {
            "missing"=>"DELETE FROM local_coherence_dispositions WHERE "+predicate,
            "sha256"=>"UPDATE local_coherence_dispositions SET sha256='corrupt' WHERE "+predicate,
            "unknown-payload"=>"UPDATE local_coherence_unresolved SET payload=X'00' WHERE "+predicate,
            _=>"UPDATE local_coherence_unresolved SET sha256='corrupt' WHERE "+predicate
        });
        var before=await s.ReadStateAsync(Ct);var membership=await s.ReadCoherenceAsync(anchor.CoherenceId,Ct);
        var raw=await f.Scalar("SELECT group_concat(usn||':'||hex(payload),';') FROM (SELECT usn,payload FROM local_source_inbox ORDER BY usn)");
        var dispositions=await f.Scalar("SELECT COUNT(*) FROM local_coherence_dispositions");
        await Assert.ThrowsAsync<InvalidDataException>(()=>s.RetireCoherenceInboxBatchAsync(anchor.CoherenceId,Ct));
        var after=await s.ReadStateAsync(Ct);
        Assert.Equal(before,after);Assert.Equal(membership,await s.ReadCoherenceAsync(anchor.CoherenceId,Ct));
        Assert.Equal(raw,await f.Scalar("SELECT group_concat(usn||':'||hex(payload),';') FROM (SELECT usn,payload FROM local_source_inbox ORDER BY usn)"));
        Assert.Equal(dispositions,await f.Scalar("SELECT COUNT(*) FROM local_coherence_dispositions"));
    }

    [Fact]
    public async Task MixedInboxRetirementPreservesUnknownAndUnappliedTailWithExactCountersAndReplay()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Requires Windows native filesystem fixture"); return; }
        await using var f=await Fixture.Create();
        await using var c=await WindowsLocalCoherenceCoordinator.OpenAsync(f.Source,Ct);
        await using var s=await f.Open(c);
        var anchor=await c.BuildAnchorAsync(s,cancellationToken:Ct);
        anchor=await c.ObserveChangesAsync(s,anchor.CoherenceId,Ct);
        while((await s.RetireCoherenceInboxBatchAsync(anchor.CoherenceId,Ct)).Rows>0){}
        Assert.Equal(128,f.Store.NamespaceStageCapacity);
        var initial=await s.ReadStateAsync(Ct);var cursor=initial.Cursor;
        // CaptureThrough may retain records before this anchor's start. They
        // belong to the source history, outside this retirement authority.
        var originalPrefix=await f.Scalar("SELECT group_concat(usn||':'||hex(payload),';') FROM (SELECT usn,payload FROM local_source_inbox WHERE usn<"+cursor.NextReadUsn+" ORDER BY usn)");
        var originalDispositions=(long)(await f.Scalar("SELECT COUNT(*) FROM local_coherence_dispositions"))!;
        var payload=SyntheticV3(cursor.NextReadUsn,128,"ffffffffffffffffffffffffffffffff","eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee",1);
        // One hardlink event fences Outside for itself and the following 63.
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(8+64*96+56),0x10000);
        await s.CapturePageAsync(cursor,UsnRecordParser.Parse(cursor.JournalIdHex,cursor.NextReadUsn,payload),Ct);
        var applied=await s.ApplyNextCoherenceAsync(anchor.CoherenceId,cursor.NextReadUsn,Ct);
        Assert.Equal(64,applied.Outside);Assert.Equal(64,applied.Unresolved);
        var next=(await s.ReadStateAsync(Ct)).Cursor;
        await s.CapturePageAsync(next,UsnRecordParser.Parse(next.JournalIdHex,next.NextReadUsn,
            SyntheticV3(next.NextReadUsn,3,"ffffffffffffffffffffffffffffffff","eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee",1)),Ct);
        var retained=await f.Scalar("SELECT group_concat(usn||':'||hex(payload)||':'||sha256,';') FROM (SELECT usn,payload,sha256 FROM local_coherence_unresolved ORDER BY usn)");
        var tail=await f.Scalar("SELECT group_concat(usn||':'||hex(payload),';') FROM (SELECT usn,payload FROM local_source_inbox WHERE usn>="+next.NextReadUsn+" ORDER BY usn)");
        var before=await s.ReadStateAsync(Ct);var membership=await s.ReadCoherenceAsync(anchor.CoherenceId,Ct);
        var retired=await s.RetireCoherenceInboxBatchAsync(anchor.CoherenceId,Ct);
        Assert.Equal(128,retired.Rows);Assert.InRange(retired.ChangedRows,128,260);
        var after=await s.ReadStateAsync(Ct);
        Assert.Equal(before.Cursor,after.Cursor);Assert.Equal(initial.InboxRecords+3,after.InboxRecords);
        Assert.Equal(before.InboxRecords-128,after.InboxRecords);
        Assert.Equal(initial.InboxRecords+3,await f.Scalar("SELECT COUNT(*) FROM local_source_inbox"));
        Assert.Equal(originalPrefix,await f.Scalar("SELECT group_concat(usn||':'||hex(payload),';') FROM (SELECT usn,payload FROM local_source_inbox WHERE usn<"+cursor.NextReadUsn+" ORDER BY usn)"));
        Assert.Equal(tail,await f.Scalar("SELECT group_concat(usn||':'||hex(payload),';') FROM (SELECT usn,payload FROM local_source_inbox WHERE usn>="+next.NextReadUsn+" ORDER BY usn)"));
        Assert.Equal(retained,await f.Scalar("SELECT group_concat(usn||':'||hex(payload)||':'||sha256,';') FROM (SELECT usn,payload,sha256 FROM local_coherence_unresolved ORDER BY usn)"));
        Assert.Equal(originalDispositions+64,await f.Scalar("SELECT COUNT(*) FROM local_coherence_dispositions"));
        var afterMembership=await s.ReadCoherenceAsync(anchor.CoherenceId,Ct);
        Assert.Equal(membership.Bytes-64*96,afterMembership.Bytes);
        Assert.Equal(membership.AppliedUsn,afterMembership.AppliedUsn);
        Assert.Equal(membership.Unresolved,afterMembership.Unresolved);
        Assert.Equal(0,(await s.RetireCoherenceInboxBatchAsync(anchor.CoherenceId,Ct)).Rows);
        var replay=await s.ApplyNextCoherenceAsync(anchor.CoherenceId,cursor.NextReadUsn,Ct);
        Assert.True(replay.Replayed);Assert.Equal(applied.AppliedUsn,replay.AppliedUsn);
        Assert.Equal(applied.Outside,replay.Outside);Assert.Equal(applied.Unresolved,replay.Unresolved);
        await f.Evidence("n10-mixed-retirement",new{initialRetainedRecords=initial.InboxRecords,before,after,retired,applied,replay,originalPrefixByteExact=true,unappliedTailByteExact=true,unknownRawAndHashesByteExact=true,originalDispositions,retainedUnknownDispositions=64});
    }
}
