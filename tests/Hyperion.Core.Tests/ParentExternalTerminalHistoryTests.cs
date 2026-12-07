using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Hyperion.Core.Tests;

// Synthetic unit history exercises the SQL/native-envelope boundary. Actual
// Windows membership/witness tests remain separate and mandatory.
public sealed class ParentExternalTerminalHistoryTests
{
    private static CancellationToken Ct=>TestContext.Current.CancellationToken;
    private const string Journal="0123456789abcdef";
    private static string Wire(ushort major,int index)=>major.ToString("x2")+index.ToString("x6")+new string('0',major==3?24:8);

    private static async Task<SqliteConnection> Database()
    {
        var c=new SqliteConnection("Data Source=:memory:");await c.OpenAsync(Ct);
        await using var q=c.CreateCommand();q.CommandText="CREATE TABLE local_coherence_unresolved(coherence_id TEXT,usn INTEGER,payload BLOB,sha256 TEXT,PRIMARY KEY(coherence_id,usn)) WITHOUT ROWID";await q.ExecuteNonQueryAsync(Ct);return c;
    }

    private static async Task History(SqliteConnection c,SqliteTransaction t,ushort major,string wire,long usn,uint reason,
        string coherence="coherence",bool corruptHash=false,bool corruptEnvelope=false)
    {
        var shift=major==3?16:0;var width=major==3?16:8;var raw=new byte[72+shift];"NUSN"u8.CopyTo(raw);raw[4]=1;raw[5]=1;var native=raw.AsSpan(8);
        BinaryPrimitives.WriteUInt32LittleEndian(native,(uint)(64+shift));BinaryPrimitives.WriteUInt16LittleEndian(native[4..],major);
        Convert.FromHexString(wire).CopyTo(native[8..]);new byte[width].CopyTo(native[(8+width)..]);BinaryPrimitives.WriteInt64LittleEndian(native[(24+shift)..],usn);BinaryPrimitives.WriteUInt32LittleEndian(native[(40+shift)..],reason);BinaryPrimitives.WriteUInt32LittleEndian(native[(52+shift)..],0x20);BinaryPrimitives.WriteUInt16LittleEndian(native[(58+shift)..],(ushort)(60+shift));
        if(corruptEnvelope)raw[4]=2;
        await using var q=c.CreateCommand();q.Transaction=t;q.CommandText="INSERT INTO local_coherence_unresolved VALUES($coherence,$usn,$raw,$hash)";q.Parameters.AddWithValue("$coherence",coherence);q.Parameters.AddWithValue("$usn",usn);q.Parameters.AddWithValue("$raw",raw);q.Parameters.AddWithValue("$hash",corruptHash?new string('0',64):Convert.ToHexStringLower(SHA256.HashData(raw)));await q.ExecuteNonQueryAsync(Ct);
    }

    [Fact]
    public async Task Mixed128ClaimsUseLastEventBeforeCutWithinTheirOwnCoherence()
    {
        await using var c=await Database();using var t=c.BeginTransaction();
        var claims=new Dictionary<(ushort Major,string Wire),WindowsOutsideHardlinkProof.Claim>();
        for(var i=0;i<128;i++)
        {
            ushort major=i%2==0?(ushort)2:(ushort)3;var wire=Wire(major,i);var first=100+i*4;
            claims.Add((major,wire),new(major,wire,first));
            await History(c,t,major,wire,first,0x10000);
            await History(c,t,major,wire,first+1,0x80000001); // Later ordinary data/CLOSE, not only hardlink events.
            await History(c,t,major,wire,first+2,i%3==0?0x80000200u:0x80000001u);
            await History(c,t,major,wire,1000+i,0x80000200); // After the selected cut.
            await History(c,t,major,wire,900+i,0x80000200,"other-coherence");
        }
        Assert.True(await HyperionStateStore.RefreshParentExternalTerminals(c,t,"coherence",Journal,700,claims,Ct));
        for(var i=0;i<128;i++){ushort major=i%2==0?(ushort)2:(ushort)3;var claim=claims[(major,Wire(major,i))];Assert.Equal(102+i*4,claim.LastEventUsn);Assert.Equal(i%3==0,claim.ClosedDeleted);}
        await using var count=c.CreateCommand();count.Transaction=t;count.CommandText="SELECT count(*) FROM local_coherence_unresolved";Assert.Equal(640L,await count.ExecuteScalarAsync(Ct)); // Reader preserves every historical event.
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task ChangedDigestOrUnsupportedEnvelopeCannotQualifyTerminal(bool envelope)
    {
        await using var c=await Database();using var t=c.BeginTransaction();var wire=Wire(3,1);
        await History(c,t,3,wire,10,0x10000);await History(c,t,3,wire,20,0x80000001,corruptHash:!envelope,corruptEnvelope:envelope);
        var claims=new Dictionary<(ushort,string),WindowsOutsideHardlinkProof.Claim>{{(3,wire),new(3,wire,10)}};
        if(envelope)await Assert.ThrowsAsync<LocalSourceGapException>(()=>HyperionStateStore.RefreshParentExternalTerminals(c,t,"coherence",Journal,30,claims,Ct));
        else await Assert.ThrowsAsync<InvalidDataException>(()=>HyperionStateStore.RefreshParentExternalTerminals(c,t,"coherence",Journal,30,claims,Ct));
    }

    [Fact]
    public async Task V3EnvelopeMatchingV2PrefixKeepsStrictIdentityRefusal()
    {
        await using var c=await Database();using var t=c.BeginTransaction();var wide=Wire(3,1);var narrow=wide[..16];
        await History(c,t,2,narrow,10,0x10000);await History(c,t,3,wide,20,0x10000);
        var claims=new Dictionary<(ushort,string),WindowsOutsideHardlinkProof.Claim>{{(2,narrow),new(2,narrow,10)},{(3,wide),new(3,wide,20)}};
        Assert.False(await HyperionStateStore.RefreshParentExternalTerminals(c,t,"coherence",Journal,30,claims,Ct));
    }

    [Fact]
    public async Task MissingOriginalCandidateCannotGrantCut()
    {
        await using var c=await Database();using var t=c.BeginTransaction();var wire=Wire(3,1);var claims=new Dictionary<(ushort,string),WindowsOutsideHardlinkProof.Claim>{{(3,wire),new(3,wire,10)}};
        Assert.False(await HyperionStateStore.RefreshParentExternalTerminals(c,t,"coherence",Journal,30,claims,Ct));
    }

    [Theory][InlineData(0)][InlineData(129)]
    public async Task ClaimAdmissionBoundRemainsExplicit(int count)
    {
        await using var c=await Database();using var t=c.BeginTransaction();var claims=Enumerable.Range(0,count).ToDictionary(i=>((ushort)3,Wire(3,i)),i=>new WindowsOutsideHardlinkProof.Claim(3,Wire(3,i),10));
        await Assert.ThrowsAsync<InvalidDataException>(()=>HyperionStateStore.RefreshParentExternalTerminals(c,t,"coherence",Journal,30,claims,Ct));
    }
}
