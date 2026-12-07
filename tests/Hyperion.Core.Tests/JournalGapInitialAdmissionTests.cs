using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Data.Sqlite;
using Hyperion.Core;
using Xunit;

namespace Hyperion.Core.Tests;
public sealed partial class JournalGapReplacementTests
{
    private const string InitialOutsideWitnessWait = "BootstrapCaptureDeferredException: External hardlink membership proof is unstable or unavailable; retained evidence requires a later native retry.";

    private static bool IsInitialOutsideWitnessWait(WindowsCycleResult result) =>
        result.Error == InitialOutsideWitnessWait && result.RetryState == "SOURCE_BUSY" &&
        result.Decision == "PendingOrUncertain" && result.NamespaceCoverage == "Unknown" &&
        result.HistoricalByteAgreement == "Unknown" && result.Conflicts == 0 && result.Deferred == 0;

    // Establish a prerequisite for the supersession test on the shared host
    // volume. The product explicitly defers a moving/inaccessible outside
    // hardlink witness. Honor its durable due time and continue the same scope;
    // never replace/reset work, clear a schedule or retry unrelated failures.
    private static async Task<WindowsCycleResult> CompleteGapInitialAsync(
        WindowsFreshCycleTests.Fixture fixture, WindowsFreshSyncEngine engine, WindowsCycleResult result)
    {
        var scope=engine.ScopeId;
        for(var retry=0;retry<3 && IsInitialOutsideWitnessWait(result);retry++)
        {
            Assert.Equal(scope,result.ScopeId);
            var originals=await GapInitialOriginals(fixture);
            await fixture.Evidence("gap-initial-outside-wait-"+retry,new{retry,scope,result,originals,ordinaryNativeRetry=true,scheduleCleared=false});
            await fixture.WaitDueAsync();
            result=await engine.FreshSyncAsync(Ct);
            Assert.Equal(scope,result.ScopeId);
            var after=await GapInitialOriginals(fixture);
            foreach(var pair in originals){Assert.True(after.TryGetValue(pair.Key,out var actual));Assert.Equal(pair.Value,actual);}
        }
        await fixture.Evidence("gap-initial-completed",new{scope,result,maximumOrdinaryRetries=3});
        return result;
    }

    private static async Task<Dictionary<string,string>> GapInitialOriginals(WindowsFreshCycleTests.Fixture fixture)
    {
        var values=new Dictionary<string,string>(StringComparer.Ordinal);
        await using var db=new SqliteConnection("Data Source="+fixture.Database+";Cache=Private;Pooling=False");await db.OpenAsync(Ct);
        await using var q=db.CreateCommand();q.CommandText="SELECT operation_id,input_json,intent_hash FROM local_cycle_work WHERE input_json IS NOT NULL ORDER BY work_no";
        await using var rows=await q.ExecuteReaderAsync(Ct);
        while(await rows.ReadAsync(Ct))values.Add(rows.GetString(0),rows.GetString(1)+"\n"+(rows.IsDBNull(2)?"":rows.GetString(2)));
        return values;
    }

    [Fact]
    public void GapInitialWaitGateRefusesEveryOtherFailureAndIncompleteClassification()
    {
        var accepted=new WindowsCycleResult("scope","coherence","Unknown","Unknown","PendingOrUncertain",1,0,1,1,19,19,1,0,0,0,InitialOutsideWitnessWait){RetryState="SOURCE_BUSY"};
        Assert.True(IsInitialOutsideWitnessWait(accepted));
        var refused=new[]{
            accepted with{Error=null},accepted with{Error="BootstrapCaptureDeferredException: File exceeds explicit capture quota."},
            accepted with{Error="LocalSourceGapException: JournalGap"},accepted with{Error="IOException: storage failed"},
            accepted with{Error="Cancelled; original dirty generations retained."},accepted with{RetryState=null},
            accepted with{RetryState="AUTH_REQUIRED"},accepted with{RetryState="WAIT_CONNECTIVITY"},accepted with{RetryState="RETRY_WAIT"},
            accepted with{Decision="NoWorkAtAppliedEventBoundary"},accepted with{NamespaceCoverage="QualifiedAtAppliedBoundary"},
            accepted with{HistoricalByteAgreement="HistoricalAtAppliedEventBoundary"},accepted with{Conflicts=1},accepted with{Deferred=1},
            accepted with{Error=InitialOutsideWitnessWait+" unexpected suffix"}
        };
        foreach(var result in refused)Assert.False(IsInitialOutsideWitnessWait(result));
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task GapInitialNativeOutsideWitnessUsesSameOriginalAndScheduledRetry(bool moving)
    {
        if(!OperatingSystem.IsWindows()){Assert.Skip("Requires Windows native filesystem fixture");return;}
        await GapInitialNativeChallenge(moving,false);
    }

    [Fact]
    public async Task GapInitialNativePersistentOutsideWitnessRemainsFailureAfterBoundedRetries()
    {
        if(!OperatingSystem.IsWindows()){Assert.Skip("Requires Windows native filesystem fixture");return;}
        await GapInitialNativeChallenge(true,true);
    }

    private static async Task GapInitialNativeChallenge(bool moving,bool persistent)
    {
        // Fault-injection counts require an owned journal: unrelated inaccessible
        // host hardlinks correctly select the full-root fallback before this hook.
        // Hosted CI supplies the actual private NTFS/USN fixture to Create().
        await using var fixture=await WindowsFreshCycleTests.Fixture.Create(new Stage3Clock());
        File.WriteAllText(Path.Combine(fixture.Source,"original"),"old immutable bytes");
        var outside=Path.Combine(fixture.Directory,"owned-outside");File.WriteAllText(outside,"owned outside bytes");
        var remoteBefore=fixture.Remote.Count;
        await Medium(async()=>
        {
            var injected=false;var changes=0;
            await using var engine=await WindowsFreshSyncEngine.OpenAsync(Options,fixture.Store,fixture.Source,Path.Combine(fixture.Directory,"spool"),Config(fixture),fixture.Remote,new(MinimumFreeDiskBytes:10L<<30),observer:(o,ct)=>
            {
                if(!injected&&o.Stage==WindowsCycleStage.FileCaptured)
                {
                    injected=true;Assert.True(GapInitialCreateHardLinkW(Path.Combine(fixture.Directory,"first-alias"),outside,nint.Zero));
                }
                return Task.CompletedTask;
            },cancellationToken:Ct);
            var coordinator=(WindowsLocalCoherenceCoordinator)typeof(WindowsFreshSyncEngine).GetField("_coordinator",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(engine)!;
            var hook=typeof(WindowsLocalCoherenceCoordinator).GetProperty("ExternalHardlinkProofOpened",BindingFlags.Instance|BindingFlags.NonPublic)!;
            if(moving)hook.SetValue(coordinator,(Func<CancellationToken,Task>)(ct=>
            {
                changes++;
                if(persistent||changes<=3)Assert.True(GapInitialCreateHardLinkW(Path.Combine(fixture.Directory,"racing-alias-"+changes),outside,nint.Zero));
                return Task.CompletedTask;
            }));
            var initial=await engine.InitialSyncAsync(Ct);Assert.True(injected);
            var originals=await GapInitialOriginals(fixture);Assert.Single(originals);
            var unknownBefore=Convert.ToInt64(await fixture.Scalar("SELECT count(*) FROM local_coherence_unresolved WHERE code='HardlinkMembershipUnresolved'"));
            await fixture.Evidence("gap-initial-native-observation",new{moving,persistent,initial,changes,unknownBefore,ownedFixture=fixture.Directory});
            if(moving){Assert.True(IsInitialOutsideWitnessWait(initial),System.Text.Json.JsonSerializer.Serialize(new{initial,changes,unknownBefore}));Assert.Equal(3,changes);}
            else Assert.Null(initial.Error);
            var after=await CompleteGapInitialAsync(fixture,engine,initial);
            var retained=await GapInitialOriginals(fixture);Assert.Equal(originals,retained);
            var unknownAfter=Convert.ToInt64(await fixture.Scalar("SELECT count(*) FROM local_coherence_unresolved WHERE code='HardlinkMembershipUnresolved'"));
            Assert.True(unknownAfter>=unknownBefore);Assert.Equal(remoteBefore+1,fixture.Remote.Count);Assert.Equal(1,fixture.Remote.Prepares);Assert.Equal(1,fixture.Remote.Completes);
            if(persistent){Assert.True(IsInitialOutsideWitnessWait(after));Assert.Equal(12,changes);}
            else {Assert.Null(after.Error);Assert.Equal("NoWorkAtAppliedEventBoundary",after.Decision);if(moving){Assert.Equal(0,after.CapturedFiles);Assert.Equal(0,after.PublishedFiles);}}
            Assert.Equal("old immutable bytes",File.ReadAllText(Path.Combine(fixture.Source,"original")));
            await fixture.Evidence("gap-initial-host-proof-"+moving+"-"+persistent,new{initial,after,changes,originals,retained,unknownBefore,unknownAfter,remoteBefore,remoteAfter=fixture.Remote.Count,nativeProductCodeUnchanged=true});
            return true;
        });
    }

    [Fact]
    public async Task GapInitialUnreadableHostWitnessUsesFullRootProofBeforeTheShortWitnessHook()
    {
        if(!OperatingSystem.IsWindows()){Assert.Skip("Requires Windows native owned ACL fixture");return;}
        await using var fixture=await WindowsFreshCycleTests.Fixture.CreateOnHostVolume(new Stage3Clock());
        File.WriteAllText(Path.Combine(fixture.Source,"original"),"old immutable bytes");
        var outside=Path.Combine(fixture.Directory,"owned-unreadable-outside");File.WriteAllText(outside,"owned private bytes");
        var file=new FileInfo(outside);var originalAcl=file.GetAccessControl();
        var denied=new FileSecurity();denied.SetSecurityDescriptorBinaryForm(originalAcl.GetSecurityDescriptorBinaryForm(),AccessControlSections.Access);
        denied.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!,FileSystemRights.ReadAttributes,AccessControlType.Deny));
        try
        {
            await Medium(async()=>
            {
                var injected=false;var shortWitnessCalls=0;
                await using var engine=await WindowsFreshSyncEngine.OpenAsync(Options,fixture.Store,fixture.Source,Path.Combine(fixture.Directory,"spool"),Config(fixture),fixture.Remote,new(MinimumFreeDiskBytes:10L<<30),observer:(o,ct)=>
                {
                    if(!injected&&o.Stage==WindowsCycleStage.FileCaptured)
                    {
                        injected=true;Assert.True(GapInitialCreateHardLinkW(Path.Combine(fixture.Directory,"owned-unreadable-alias"),outside,nint.Zero));
                        if(!OperatingSystem.IsWindows())throw new PlatformNotSupportedException();
                        file.SetAccessControl(denied);
                    }
                    return Task.CompletedTask;
                },cancellationToken:Ct);
                var coordinator=(WindowsLocalCoherenceCoordinator)typeof(WindowsFreshSyncEngine).GetField("_coordinator",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(engine)!;
                typeof(WindowsLocalCoherenceCoordinator).GetProperty("ExternalHardlinkProofOpened",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(coordinator,(Func<CancellationToken,Task>)(_=>{shortWitnessCalls++;return Task.CompletedTask;}));
                var initial=await engine.InitialSyncAsync(Ct);Assert.True(injected);
                var originals=await GapInitialOriginals(fixture);Assert.Single(originals);
                var plans=Convert.ToInt64(await fixture.Scalar("SELECT count(*) FROM local_parent_reconcile_plans WHERE status=3 AND full_membership=1 AND hardlink_verified=1"));
                var unknown=Convert.ToInt64(await fixture.Scalar("SELECT count(*) FROM local_coherence_unresolved WHERE code='HardlinkMembershipUnresolved'"));
                await fixture.Evidence("gap-initial-unreadable-host-fallback",new{initial,shortWitnessCalls,plans,unknown,originals,ownedFixture=fixture.Directory});
                Assert.Null(initial.Error);Assert.Equal(0,shortWitnessCalls);Assert.True(plans>0);Assert.True(unknown>0);
                await fixture.WaitDueAsync();var after=await engine.FreshSyncAsync(Ct);
                Assert.Null(after.Error);Assert.Equal("NoWorkAtAppliedEventBoundary",after.Decision);Assert.Equal(0,after.CapturedFiles);Assert.Equal(0,after.PublishedFiles);
                Assert.Equal(originals,await GapInitialOriginals(fixture));Assert.Equal(1,fixture.Remote.Prepares);Assert.Equal(1,fixture.Remote.Completes);
                Assert.Equal("old immutable bytes",File.ReadAllText(Path.Combine(fixture.Source,"original")));
                return true;
            });
        }
        finally{var restored=new FileSecurity();restored.SetSecurityDescriptorBinaryForm(originalAcl.GetSecurityDescriptorBinaryForm(),AccessControlSections.Access);file.SetAccessControl(restored);}
    }

    [DllImport("kernel32.dll",EntryPoint="CreateHardLinkW",CharSet=CharSet.Unicode,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]private static extern bool GapInitialCreateHardLinkW(string file,string existing,nint security);
}
