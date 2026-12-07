using Hyperion.Core;
using Xunit;
namespace Hyperion.Core.Tests;
public sealed partial class LocalCoherenceTests
{
    [Theory]
    [InlineData("local_source","version")]
    [InlineData("local_source","extra")]
    [InlineData("local_source","unchanged-cookie")]
    [InlineData("local_namespace","version")]
    [InlineData("local_namespace","extra")]
    [InlineData("local_namespace","unchanged-cookie")]
    public async Task WarmOwnedSourceAndNamespaceStillRejectFutureLayoutsBeforeInitializationWrites(string module,string corruption)
    {
        if(!OperatingSystem.IsWindows()){Assert.Skip("Requires Windows native filesystem fixture");return;}
        await using var f=await Fixture.Create();
        await using var coordinator=await WindowsLocalCoherenceCoordinator.OpenAsync(f.Source,Ct);
        await using var session=await f.Open(coordinator);
        var anchor=await coordinator.BuildAnchorAsync(session,cancellationToken:Ct);
        for(var n=0;n<3;n++){await session.ReadStateAsync(Ct);await session.ReadCoherenceAsync(anchor.CoherenceId,Ct);await f.Store.InitializeAsync(Ct);}
        Assert.Equal(1L,await f.Scalar($"SELECT count(*) FROM sqlite_master WHERE name='{module}_format'"));
        var cookie=await f.Scalar("PRAGMA schema_version");
        await f.Sql(corruption switch{
            "version"=>$"UPDATE {module}_format SET version=900",
            "extra"=>$"CREATE TABLE {module}_future(x)",
            _=>$"PRAGMA writable_schema=ON;UPDATE sqlite_master SET sql=sql||' /*unrecognized-layout*/' WHERE name='{module}_format';PRAGMA writable_schema=OFF"
        });
        if(corruption is "version" or "unchanged-cookie")Assert.Equal(cookie,await f.Scalar("PRAGMA schema_version"));
        var bytes=f.Hashes();
        await Assert.ThrowsAsync<InvalidDataException>(()=>f.Store.InitializeAsync(Ct));
        Assert.Equal(bytes,f.Hashes());
    }
}
