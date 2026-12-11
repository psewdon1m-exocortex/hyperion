using System.ComponentModel;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed partial class WindowsReadOnlyJournalRecoveryTests
{
    [Fact,Trait("Lane","Live"),Trait("Qualification","ReadOnlyExternalHardlinks")]
    public async Task AccumulatedQueueUsesParentIdentityProofAndResumesWithoutLosingInsideEdit()
    {
        if(!OperatingSystem.IsWindows()){Assert.Skip("Actual private NTFS required");return;}
        await using var f=new Fixture();
        await File.WriteAllTextAsync(Path.Combine(f.Source,"two.md"),"before anchor",Ct);
        var foreign=Path.Combine(f.Directory,"foreign");Directory.CreateDirectory(foreign);
        var originals=new List<string>();
        for(var i=0;i<140;i++){var p=Path.Combine(foreign,"hardlink-"+i);await File.WriteAllTextAsync(p,"outside",Ct);originals.Add(p);}
        var longParent=foreign;for(var i=0;i<5;i++)longParent=Path.Combine(longParent,new string('p',50));Directory.CreateDirectory(longParent);
        long initialCut;
        await using(var reader=await f.Open())
        {
            foreach(var p in originals)Link(p+".link",p);
            Link(Path.Combine(longParent,"long-alias.md"),originals[0]);
            for(var i=0;i<12000;i++)File.WriteAllText(Path.Combine(foreign,"queued-"+i),"accumulated");
            await File.WriteAllTextAsync(Path.Combine(f.Source,"one.md"),"edit queued behind foreign events",Ct);
            await Coordinator(reader).ObserveAndRetireReadOnlyChangesAsync(Session(reader),Coherence(reader),Ct);
            var before=await Session(reader).ReadOnlyReaderProgressAsync(Coherence(reader),Ct);
            Assert.True(before.Pending>8192,"The fixture must retain multiple bounded qualification polls.");initialCut=before.Qualified;
            var proofs=0;long? frozen=null;Coordinator(reader).ExternalHardlinkProofOpened=async token=>
            {
                if(++proofs==1)
                {
                    frozen=(await Session(reader).ReadStateAsync(token)).Cursor.NextReadUsn;
                    await File.WriteAllTextAsync(Path.Combine(f.Source,"two.md"),"real edit arriving during retained catch-up",token);
                }
                else if(proofs==2)throw new OperationCanceledException("Interrupt accumulated qualification after a committed prefix");
            };
            await Assert.ThrowsAsync<OperationCanceledException>(()=>reader.TransferStatusAsync((_,_)=>Task.FromResult(true),Ct));
            Assert.True((await Session(reader).ReadOnlyReaderProgressAsync(Coherence(reader),Ct)).Qualified>initialCut);
            Assert.True((await Session(reader).ReadStateAsync(Ct)).Cursor.Valid);
            Assert.Equal(frozen,(await Session(reader).ReadStateAsync(Ct)).Cursor.NextReadUsn);
        }
        await using var resumed=await f.Open();Assert.True(resumed.Resumed);
        var paths=new List<string>();Assert.Equal(ReadOnlyNativeStatus.Ready,await Drain(resumed,paths));
        Assert.Contains("one.md",paths);Assert.Equal(1,(await Session(resumed).ReadStateAsync(Ct)).Binding.SubscriptionGeneration);
        Assert.Contains("two.md",paths);
        await File.WriteAllTextAsync(Path.Combine(f.Source,"two.md"),"another edit after catch-up",Ct);
        var later=new List<string>();Assert.Equal(ReadOnlyNativeStatus.Ready,await Drain(resumed,later));Assert.Contains("two.md",later);
        Assert.Equal(0,resumed.Diagnostic!.PendingObservations);
        Assert.Equal(1,await Scalar(f,"SELECT COUNT(*) FROM local_source_roots"));
        Assert.Equal(0,await Scalar(f,"SELECT COUNT(*) FROM local_coherence_dispositions d JOIN local_coherence_unresolved u ON u.coherence_id=d.coherence_id AND u.usn=d.usn WHERE d.kind<>2 OR d.sha256<>u.sha256"));
    }

    [Fact,Trait("Lane","Live"),Trait("Qualification","ReadOnlyExternalHardlinks")]
    public async Task UnsupportedMembershipRequestsAuditWithExactReasonAndRetainsUnknown()
    {
        if(!OperatingSystem.IsWindows()){Assert.Skip("Actual private NTFS required");return;}
        await using var f=new Fixture();var p=Path.Combine(f.Directory,"outside.md");await File.WriteAllTextAsync(p,"outside",Ct);
        await using var reader=await f.Open();Link(p+".link",p);
        Coordinator(reader).ExternalHardlinkProofOpened=_=>throw new Win32Exception(50,"Injected unsupported membership query");
        var paths=new List<string>();Assert.Equal(ReadOnlyNativeStatus.RequiresAudit,await reader.TransferStatusAsync((ps,_)=>{paths.AddRange(ps);return Task.FromResult(true);},Ct));
        Assert.Empty(paths);Assert.Equal("NativeMembershipUnavailable",reader.Diagnostic!.Reason);Assert.Equal(50,reader.Diagnostic.Win32Error);
        Assert.Equal("OpenCurrentMembership",reader.Diagnostic.Phase);
        Assert.True(await Scalar(f,"SELECT COUNT(*) FROM local_coherence_unresolved")>0);
        Assert.Equal(0,await Scalar(f,"SELECT COUNT(*) FROM local_coherence_dispositions d JOIN local_coherence_unresolved u ON u.coherence_id=d.coherence_id AND u.usn=d.usn WHERE d.kind<>2 OR d.sha256<>u.sha256"));
        Assert.False((await Session(reader).ReadStateAsync(Ct)).Cursor.Valid);
    }

    [Fact,Trait("Lane","Live"),Trait("Qualification","ReadOnlyExternalHardlinks")]
    public async Task ManyAliasesShrinkTheProofPrefixWithoutResettingSubscription()
    {
        if(!OperatingSystem.IsWindows()){Assert.Skip("Actual private NTFS required");return;}
        await using var f=new Fixture();var parents=Path.Combine(f.Directory,"many-aliases");Directory.CreateDirectory(parents);
        var files=new List<string>();
        for(var i=0;i<5;i++){var p=Path.Combine(parents,"file-"+i);await File.WriteAllTextAsync(p,"outside",Ct);files.Add(p);}
        foreach(var p in files)for(var alias=0;alias<1022;alias++)Link(p+"-"+alias,p);
        await using var reader=await f.Open();
        foreach(var p in files)Link(p+"-new",p);
        await File.WriteAllTextAsync(Path.Combine(f.Source,"one.md"),"real edit during high-alias traffic",Ct);
        await Coordinator(reader).ObserveAndRetireReadOnlyChangesAsync(Session(reader),Coherence(reader),Ct);
        var claims=await Session(reader).ReadOnlyExternalClaimsAsync(Coherence(reader),long.MaxValue,Ct);Assert.NotNull(claims);
        // The expanded hint budget must not loosen the guarded writer's
        // pre-existing full-current-membership requirement above256 aliases.
        Assert.Throws<WindowsOutsideHardlinkProof.CapacityException>(()=>WindowsOutsideHardlinkProof.Open(Coordinator(reader).RootProof,claims.Files,Ct));
        var paths=new List<string>();Assert.Equal(ReadOnlyNativeStatus.Ready,await Drain(reader,paths));
        Assert.Contains("one.md",paths);Assert.True((await Session(reader).ReadStateAsync(Ct)).Cursor.Valid);
        Assert.Equal(1,(await Session(reader).ReadStateAsync(Ct)).Binding.SubscriptionGeneration);
        Assert.Equal(1,await Scalar(f,"SELECT COUNT(*) FROM local_source_roots"));
        Assert.Equal(0,reader.Diagnostic!.PendingObservations);
    }
}
