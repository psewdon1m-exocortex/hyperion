using Hyperion.Core;

namespace Hyperion.Windows.Desktop;

// Lifecycle and phase events, not a per-file trace. The controller owns UI
// dispatch, redaction and atomic persistence; transfer samples stay transient.
internal sealed class DesktopActivityJournal(Action<string,string,LogLevel> append, TimeProvider? clock=null)
{
    private sealed class Folder(string name)
    {
        internal readonly string Name=name;
        internal readonly HashSet<SyncProgressStage> Phases=[];
        internal SyncProgressStage? Last;
        internal long? DiagnosticAt;
        internal string? Diagnostic;
    }
    private readonly TimeProvider _clock=clock??TimeProvider.System;
    private readonly Dictionary<(string Id,string Activity),Folder> _folders=[];
    private readonly HashSet<(string Id,string Activity)> _retrying=[];
    private long? _sessionDiagnosticAt;
    private string? _sessionDiagnostic;
    internal void Observe(WindowsSyncProgress value)
    {
        if (value.MappingId is not { } id)
        {
            if(value.Message is { } message && AdmitDiagnostic(ref _sessionDiagnosticAt,ref _sessionDiagnostic,message))
                append("Service",message,LogLevel.Info);
            return;
        }
        var activity=value.Activity??"sync";var key=(id,activity);
        if(activity=="protected")
            foreach(var prior in _folders.Keys.Where(k=>k.Id==id&&k.Activity!="protected").ToArray())
            { append("Folder mode changed",_folders[prior].Name+" · Protected synchronization",LogLevel.Info);_folders.Remove(prior); }
        if(!_folders.TryGetValue(key,out var folder))
        {
            // At most three contexts for each of the supported 256 mappings.
            if(_folders.Count>=768)_folders.Remove(_folders.Keys.First());
            _folders[key]=folder=new(value.MappingName??"Folder");
            append(_retrying.Remove(key)?"Folder retry started":"Folder started",$"{folder.Name} · {Label(activity)}",LogLevel.Info);
        }
        else if(value.Event==WindowsSyncEvent.FolderStarted)
        {
            folder.Phases.Clear();
            append("Verification restarted",$"{folder.Name} · {Label(activity)}",LogLevel.Info);
        }
        if(value.Event==WindowsSyncEvent.Diagnostic)
        {
            if(value.Message is { } message)
            {
                var level=message.Contains("failed:",StringComparison.OrdinalIgnoreCase)||message.Contains("access denied",StringComparison.OrdinalIgnoreCase)
                    ?LogLevel.Error:message.Contains("deferred",StringComparison.OrdinalIgnoreCase)?LogLevel.Warning:LogLevel.Info;
                if(AdmitDiagnostic(ref folder.DiagnosticAt,ref folder.Diagnostic,message,level!=LogLevel.Info))
                    append("Service · "+folder.Name,message,level);
            }
            return;
        }
        var stage=value.Work.Stage;
        if(value.Event==WindowsSyncEvent.FolderCompleted)
        {
            var pending=stage!=SyncProgressStage.Completed;
            append(pending?"Folder deferred":"Folder completed",
                $"{folder.Name} · {Label(activity)} · {value.UploadedFiles??0} files uploaded · {value.DeferredFiles??0} deferred",
                pending?LogLevel.Warning:LogLevel.Info);
            _folders.Remove(key);return;
        }
        if(folder.Last==SyncProgressStage.Waiting && stage!=SyncProgressStage.Waiting)
            append("Retry resumed",folder.Name,LogLevel.Info);
        if(stage==SyncProgressStage.Waiting && folder.Last!=stage)
            append("Waiting to retry",folder.Name+" · "+(value.Work.CurrentPath??"Pending work retained; retry scheduled."),LogLevel.Warning);
        else if(stage is not (SyncProgressStage.Completed or SyncProgressStage.Cancelled or SyncProgressStage.Failed)
                && folder.Phases.Add(stage))
            append("Folder phase",folder.Name+" · "+Phase(stage),LogLevel.Info);
        folder.Last=stage;
    }
    internal void End(string? mapping,Outcome outcome,string? message=null)
    {
        if(outcome!=Outcome.Waiting)_retrying.RemoveWhere(key=>mapping is null||key.Id==mapping);
        foreach(var (key,folder) in _folders.ToArray())
        {
            if(mapping is not null && key.Id!=mapping)continue;
            append(outcome==Outcome.Failed?"Folder failed":outcome==Outcome.Stopped?"Folder stopped":"Folder deferred",
                folder.Name+" · "+(message??"Pending work retained."),outcome==Outcome.Failed?LogLevel.Error:LogLevel.Warning);
            _folders.Remove(key);
            if(outcome==Outcome.Waiting){if(_retrying.Count>=768)_retrying.Remove(_retrying.First());_retrying.Add(key);}
        }
    }
    private bool AdmitDiagnostic(ref long? at,ref string? previous,string message,bool critical=false)
    {
        var now=_clock.GetTimestamp();
        if(message==previous || !critical && at is { } last && _clock.GetElapsedTime(last,now)<TimeSpan.FromSeconds(1))return false;
        at=now;previous=message;return true;
    }
    private static string Label(string activity)=>activity switch
    {"audit"=>"Background verification","initial"=>"Initial synchronization","changes"=>"Changes","protected"=>"Protected synchronization",_=>"Synchronization"};
    private static string Phase(SyncProgressStage stage)=>stage switch
    {SyncProgressStage.Scanning=>"Scanning local files",SyncProgressStage.Verifying=>"Verifying files",
     SyncProgressStage.Syncing=>"Processing files",SyncProgressStage.CheckingRemoteFolders=>"Checking remote folder structure · total unknown",
     _=>"Preparing"};
}
