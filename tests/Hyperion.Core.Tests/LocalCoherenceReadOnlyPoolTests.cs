using Microsoft.Data.Sqlite;
using Hyperion.Core;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed partial class LocalCoherenceTests
{
    [Theory]
    [InlineData("version")]
    [InlineData("drop")]
    [InlineData("extra")]
    [InlineData("unchanged-cookie")]
    public async Task WarmReadOnlyPreflightStillRefusesUnsupportedSchemaBeforeWrites(string corruption)
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Requires Windows native filesystem fixture"); return; }
        await using var f=await Fixture.Create();
        await using var coordinator=await WindowsLocalCoherenceCoordinator.OpenAsync(f.Source,Ct);
        await using var session=await f.Open(coordinator);
        var anchor=await coordinator.BuildAnchorAsync(session,cancellationToken:Ct);
        for(var n=0;n<3;n++)Assert.Equal(anchor.CoherenceId,(await session.ReadCoherenceAsync(anchor.CoherenceId,Ct)).CoherenceId);
        var cookie=await f.Scalar("PRAGMA schema_version");
        await f.Sql(corruption switch {
            "version"=>"UPDATE local_coherence_format SET version=900",
            "drop"=>"DROP TABLE local_coherence_dirty",
            "extra"=>"CREATE TABLE local_coherence_future(x)",
            _=>"PRAGMA writable_schema=ON;UPDATE sqlite_master SET sql=sql||' /*unrecognized-layout*/' WHERE name='local_coherence_dirty';PRAGMA writable_schema=OFF"
        });
        if(corruption is "version" or "unchanged-cookie")Assert.Equal(cookie,await f.Scalar("PRAGMA schema_version"));
        var bytes=f.Hashes();
        await Assert.ThrowsAsync<InvalidDataException>(()=>session.ReadCoherenceAsync(anchor.CoherenceId,Ct));
        Assert.Equal(bytes,f.Hashes());
    }

    [Fact]
    public async Task OwnedReadOnlyAndWriterPoolsReleaseAllHandlesBeforeTheNextEpoch()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Requires Windows native filesystem fixture"); return; }
        await using var f=await Fixture.Create();
        await using var coordinator=await WindowsLocalCoherenceCoordinator.OpenAsync(f.Source,Ct);
        var session=await f.Open(coordinator);
        long epoch;
        try
        {
            // Exclude the unrelated ordinary initialization pool before the
            // owned read-only/writer pools are warmed. No global clear follows
            // the disposal whose handle-release contract is being asserted.
            SqliteConnection.ClearAllPools();
            var anchor=await coordinator.BuildAnchorAsync(session,cancellationToken:Ct);
            epoch=(await session.ReadStateAsync(Ct)).Cursor.OwnerEpoch;
            for(var n=0;n<3;n++)await session.ReadCoherenceAsync(anchor.CoherenceId,Ct);
        }
        finally{await session.DisposeAsync();}
        foreach(var file in new[]{f.Database,f.Database+"-wal",f.Database+"-shm"})
            if(File.Exists(file)){using var exclusive=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.None);}
        await using var next=await f.Open(coordinator);
        Assert.True((await next.ReadStateAsync(Ct)).Cursor.OwnerEpoch>epoch);
    }
}
