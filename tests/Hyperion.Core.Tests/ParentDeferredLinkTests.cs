using System.Reflection;
using Hyperion.Core;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed partial class ParentReconciliationTests
{
    [Fact]
    public async Task DeferredLinksSurviveParentRescanAndLeaveUnrelatedUploadsEnabled()
    {
        if(!OperatingSystem.IsWindows()){Assert.Skip("Requires native NTFS fixture");return;}
        await using var f=await WindowsFreshCycleTests.Fixture.Create();
        var file=Path.Combine(f.Source,"one");
        File.WriteAllText(file,"retained");
        Assert.True(CreateHardLinkW(Path.Combine(f.Source,"two"),file,nint.Zero));
        File.WriteAllText(Path.Combine(f.Source,"independent"),"live");
        await Medium(async()=>
        {
            await using var e=await Open(f);
            var initial=await e.InitialSyncAsync(Ct);
            Assert.Null(initial.Error);
            Assert.Equal(2,initial.Deferred);
            var session=(LocalSourceJournalSession)typeof(WindowsFreshSyncEngine)
                .GetField("_session",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(e)!;
            Assert.True(await session.RequestFullParentProofAsync(e.ScopeId,Ct));
            var result=await e.FreshSyncAsync(Ct);
            Assert.Null(result.Error);
            Assert.Equal(2,result.Deferred);
            Assert.Equal(2L,await f.Scalar("SELECT count(*) FROM local_namespace_entries WHERE name IN ('one','two')"));
            Assert.Equal(0L,await f.Scalar("SELECT count(*) FROM local_cycle_files WHERE name IN ('one','two')"));
            Assert.Equal(1L,await f.Scalar("SELECT count(*) FROM local_parent_reconcile_plans WHERE status=3"));
            Assert.Equal(1L,await f.Scalar("SELECT count(*) FROM local_cycle_files WHERE name='independent' AND baseline IS NOT NULL"));
            return true;
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DeferredLinksNeverSelectAnotherNameOrAcceptChangedIdentity(bool seeded)
    {
        var links=new DeferredLinks();
        var first=new LocalNamespaceEntry("a",new('1',32),1,2,3,4,32,0);
        var second=first with{Name="b"};
        var wire=new string('1',16);
        links.Add("p",first,wire,seeded);
        links.Add("q",second,wire,false);
        var left=links.Expected("p");
        Assert.Equal(seeded?null:wire,links.Match("p",first,ref left));
        Assert.Equal(0,left);
        left=links.Expected("q");
        Assert.Throws<LocalSourceGapException>(()=>links.Match("q",second with{ChangeTime=77},ref left));
        Assert.Throws<LocalSourceGapException>(()=>links.Match("q",second with{FileId128=new('2',32)},ref left));
        Assert.Throws<LocalSourceGapException>(()=>links.Match("elsewhere",second,ref left));
        Assert.Equal(1,left);
        Assert.Equal(wire,links.Match("q",second,ref left));
        Assert.Equal(0,left);
    }
}
