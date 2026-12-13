using Xunit;

namespace Hyperion.Core.Tests;

public sealed partial class WindowsReadOnlyJournalRecoveryTests
{
    [Theory,InlineData(false),InlineData(true),Trait("Lane","Live"),Trait("Qualification","ReadOnlyExternalHardlinks")]
    public async Task LinkCountChangesBetweenRealNativeReadsRetryWithoutAcknowledgingAnInsideAlias(bool inside)
    {
        if(!OperatingSystem.IsWindows()){Assert.Skip("Actual NTFS required");return;}
        await using var f=new Fixture();var outside=Path.Combine(f.Directory,"outside.md");
        await File.WriteAllTextAsync(outside,"outside",Ct);await using var reader=await f.Open();
        Link(outside+".first",outside);var calls=0;
        Coordinator(reader).ExternalHardlinkCountRead=()=>
        {
            if(++calls==1)Link(inside?Path.Combine(f.Source,"new-alias.md"):outside+".second",outside);
        };
        await File.WriteAllTextAsync(Path.Combine(f.Source,"one.md"),"real inside change",Ct);
        var paths=new List<string>();var status=await Drain(reader,paths);
        Assert.True(calls>=2,"A real link-count change between the two native reads must cause a second proof.");
        Assert.True(await Scalar(f,"SELECT COUNT(*) FROM local_coherence_unresolved")>0);
        Assert.Equal(0,await Scalar(f,"SELECT COUNT(*) FROM local_coherence_dispositions d JOIN local_coherence_unresolved u ON u.coherence_id=d.coherence_id AND u.usn=d.usn WHERE d.kind<>2 OR d.sha256<>u.sha256"));
        Assert.Equal(1,(await Session(reader).ReadStateAsync(Ct)).Binding.SubscriptionGeneration);
        if(inside)
        {
            Assert.Equal(ReadOnlyNativeStatus.RequiresAudit,status);Assert.Empty(paths);
            Assert.Equal("InsideHardlinkMembership",reader.Diagnostic!.Reason);
        }
        else
        {
            Assert.Equal(ReadOnlyNativeStatus.Ready,status);Assert.Contains("one.md",paths);
            Assert.True((await Session(reader).ReadStateAsync(Ct)).Cursor.Valid);
        }
    }

    [Fact,Trait("Lane","Live"),Trait("Qualification","ReadOnlyExternalHardlinks")]
    public async Task RepeatedCountRacesRetainAccumulatedQueueAndResumeAfterRestartAndRejectedHandoff()
    {
        if(!OperatingSystem.IsWindows()){Assert.Skip("Actual NTFS required");return;}
        await using var f=new Fixture();var outside=Path.Combine(f.Directory,"outside.md");
        await File.WriteAllTextAsync(outside,"outside",Ct);
        await using(var reader=await f.Open())
        {
            Link(outside+".first",outside);
            for(var i=0;i<1200;i++)await File.WriteAllTextAsync(Path.Combine(f.Directory,"traffic-"+i),"foreign",Ct);
            await File.WriteAllTextAsync(Path.Combine(f.Source,"one.md"),"must reach durable queue",Ct);
            var changes=0;Coordinator(reader).ExternalHardlinkCountRead=()=>Link(outside+".race-"+(++changes),outside);
            var handoff=false;
            Assert.Equal(ReadOnlyNativeStatus.Verifying,await reader.TransferStatusAsync((_,_)=>{handoff=true;return Task.FromResult(true);},Ct));
            Assert.False(handoff);Assert.Equal(8,changes);
            Assert.Equal("HardlinkChangedDuringProof",reader.Diagnostic!.Reason);
            Assert.True(reader.Diagnostic.PendingObservations>0);
            Assert.True((await Session(reader).ReadStateAsync(Ct)).Cursor.Valid);
        }
        await using var resumed=await f.Open();Assert.True(resumed.Resumed);
        var refused=new List<string>();
        Assert.Equal(ReadOnlyNativeStatus.Verifying,await resumed.TransferStatusAsync((paths,_)=>{refused.AddRange(paths);return Task.FromResult(false);},Ct));
        Assert.Contains("one.md",refused);Assert.Equal("DirtyPathQueueRejected",resumed.Diagnostic!.Reason);
        var saved=new List<string>();Assert.Equal(ReadOnlyNativeStatus.Ready,await Drain(resumed,saved));Assert.Contains("one.md",saved);
        Assert.Equal(1,(await Session(resumed).ReadStateAsync(Ct)).Binding.SubscriptionGeneration);
        Assert.Equal("must reach durable queue",await File.ReadAllTextAsync(Path.Combine(f.Source,"one.md"),Ct));
        Assert.Equal("{\"preserve\":true}",await File.ReadAllTextAsync(Path.Combine(f.Directory,"settings.json"),Ct));
    }
}
