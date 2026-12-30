using System.Runtime.InteropServices;
using Hyperion.Core;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed partial class WindowsFreshCycleTests
{
    [DllImport("kernel32.dll", EntryPoint="CreateHardLinkW", CharSet=CharSet.Unicode, SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool LinkForSeedTest(string name,string original,nint security);

    [Fact]
    public async Task TwoNamesForOneNtfsFileRetainTheirEdgesAndDoNotAbortOtherUploads()
    {
        if(!OperatingSystem.IsWindows()) { Assert.Skip("Requires Windows native filesystem fixture"); return; }
        await using var f=await Fixture.Create(new Stage3Clock());
        var original=Path.Combine(f.Source,"one.json");
        File.WriteAllText(original,"same identity");
        Assert.True(LinkForSeedTest(Path.Combine(f.Source,"one.log"),original,nint.Zero));
        File.WriteAllText(Path.Combine(f.Source,"independent.txt"),"independent");
        await using var engine=await f.Open();
        var result=await f.InitialWhenDueAsync(engine,Ct);
        Assert.Null(result.Error);
        Assert.Equal(1,result.PublishedFiles);
        Assert.Equal(2,result.Deferred);
        Assert.Equal("PendingOrUncertain",result.Decision);
        Assert.Equal(3L,await f.Scalar("SELECT count(*) FROM local_namespace_entries"));
        Assert.Equal(1L,await f.Scalar("SELECT count(*) FROM local_cycle_files WHERE name='independent.txt'"));
        Assert.Equal(0L,await f.Scalar("SELECT count(*) FROM local_cycle_files WHERE name IN ('one.json','one.log')"));
    }
}
