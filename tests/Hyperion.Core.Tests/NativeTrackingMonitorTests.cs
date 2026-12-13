using Hyperion.Windows;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed class NativeTrackingMonitorTests
{
    private sealed class Clock:TimeProvider
    {internal long Seconds;public override long TimestampFrequency=>1;public override long GetTimestamp()=>Seconds;}
    [Fact]
    public void ANewAttemptDoesNotInheritThePriorStallAndPublishesRecovery()
    {
        var clock=new Clock();var monitor=new NativeTrackingMonitor(clock);
        var d=new ReadOnlyNativeDiagnostic(ReadOnlyNativeStatus.Verifying,"OpenCurrentMembership","HardlinkChangedDuringProof",null,100,10,4);
        monitor.Update("root","Folder",d);clock.Seconds=60;Assert.True(monitor.Update("root","Folder",d).Notice.Warning);
        monitor.Reset();var retry=monitor.Update("root","Folder",d);Assert.True(retry.Publish);Assert.False(retry.Notice.Warning);Assert.True(retry.Notice.RecoveryPending);
        var ready=monitor.Update("root","Folder",d with{Status=ReadOnlyNativeStatus.Ready,PendingObservations=0,QualifiedUsn=100});Assert.Null(ready.Notice.Footer);Assert.False(ready.Notice.RecoveryPending);
    }
    [Fact]
    public void BacklogProgressWaitCauseAndRecoveryAreDistinctAndBounded()
    {
        var clock=new Clock();var monitor=new NativeTrackingMonitor(clock);
        var d=new ReadOnlyNativeDiagnostic(ReadOnlyNativeStatus.Advancing,"InstallQualifiedPrefix",null,null,300000,1000,270000);
        var first=monitor.Update("root","Folder",d);Assert.True(first.Publish);Assert.Contains("catching up",first.Notice.Footer);Assert.Contains("270000 journal observations",first.Notice.Footer);
        clock.Seconds=1;Assert.False(monitor.Update("root","Folder",d with{QualifiedUsn=2000,PendingObservations=269000}).Publish);
        clock.Seconds=31;var progress=monitor.Update("root","Folder",d with{QualifiedUsn=3000,PendingObservations=268000});Assert.True(progress.Publish);Assert.False(progress.Notice.Warning);Assert.Contains("0s ago",progress.Notice.Detail);
        var wait=d with{Status=ReadOnlyNativeStatus.Verifying,QualifiedUsn=3000,Reason="NativeMembershipUnavailable",Win32Error=32};
        clock.Seconds=32;var waiting=monitor.Update("root","Folder",wait);Assert.True(waiting.Publish);Assert.Contains("Win32 32",waiting.Notice.Detail);
        clock.Seconds=65;var stalled=monitor.Update("root","Folder",wait);Assert.True(stalled.Publish);Assert.True(stalled.Notice.Warning);Assert.Contains("34s ago",stalled.Notice.Detail);
        var ready=monitor.Update("root","Folder",d with{Status=ReadOnlyNativeStatus.Ready,PendingObservations=0,QualifiedUsn=300000});Assert.True(ready.Publish);Assert.Null(ready.Notice.Footer);Assert.Contains("active",ready.Notice.Detail);
        clock.Seconds=600;Assert.False(monitor.Update("root","Folder",d with{Status=ReadOnlyNativeStatus.Ready,PendingObservations=0,QualifiedUsn=300000}).Publish);
    }
}
