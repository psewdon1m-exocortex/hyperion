using Hyperion.Core;

namespace Hyperion.Windows;

internal sealed record NativeTrackingNotice(string MappingId,string MappingName,string? Footer,string Detail,bool Warning,bool RecoveryPending=false);

// Per-root bounded progress reporting; native observations are not user files.
// Native work is independent of the foreground sync/ETA and remains observable
// while that foreground session is idle. Activity stores transitions and samples.
internal sealed class NativeTrackingMonitor(TimeProvider? clock=null)
{
    private readonly TimeProvider _clock=clock??TimeProvider.System;
    private long? _advanceAt,_publishedAt;
    private long _cut=-1;
    private string? _key;
    internal void Reset(){_advanceAt=null;_publishedAt=null;_cut=-1;_key=null;}
    internal (NativeTrackingNotice Notice,bool Publish) Update(string id,string name,ReadOnlyNativeDiagnostic value)
    {
        var now=_clock.GetTimestamp();
        if(_advanceAt is null||value.QualifiedUsn>_cut){_advanceAt=now;_cut=value.QualifiedUsn;}
        var seconds=(long)_clock.GetElapsedTime(_advanceAt.Value,now).TotalSeconds;
        var ready=value.Status==ReadOnlyNativeStatus.Ready;
        var warning=value.Status==ReadOnlyNativeStatus.RequiresAudit||!ready&&seconds>=30&&value.Status!=ReadOnlyNativeStatus.Advancing;
        var state=ready?"native change tracking active":value.Status switch
        {
            ReadOnlyNativeStatus.Advancing=>"catching up native change tracking",
            ReadOnlyNativeStatus.RequiresAudit=>"native change tracking requires full verification",
            _=>"native change tracking waiting"
        };
        var reason=value.Reason is null?"":" Reason: "+value.Reason+(value.Win32Error is { } code?" (Win32 "+code+")":"")+".";
        var detail=name+": "+state+". Pending journal observations: "+value.PendingObservations+
            "; phase: "+value.Phase+"; qualified USN: "+value.QualifiedUsn+"; captured USN: "+value.CapturedUsn+
            "; last native progress "+seconds+"s ago."+reason+(ready?"":" Folder events remain enabled.");
        var footer=ready?null:name+": "+state+"; "+value.PendingObservations+" journal observations pending."+reason+" Folder events remain enabled.";
        var key=value.Status+"|"+value.Phase+"|"+value.Reason+"|"+value.Win32Error+"|"+warning;
        var publish=key!=_key||!ready&&_publishedAt is { } last&&_clock.GetElapsedTime(last,now)>=TimeSpan.FromSeconds(30);
        if(publish){_key=key;_publishedAt=now;}
        return(new(id,name,footer,detail,warning,!ready),publish);
    }
}
