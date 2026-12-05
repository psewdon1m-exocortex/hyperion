using System.Diagnostics;
using Neptune.Core;

namespace Neptune.Windows;

public sealed record WindowsSyncProgress(string? MappingName,int MappingIndex,int MappingCount,SyncWorkProgressSnapshot Work)
{
    public string? MappingId { get; init; }
    public long MappingGeneration { get; init; }
    public string? Activity { get; init; }
}

internal sealed class WindowsSyncProgressReporter(IProgress<string>? text,IProgress<WindowsSyncProgress> target,
    string? mapping=null,int index=0,int count=0,string? mappingId=null,long generation=0):IProgress<string>,IProgress<SyncWorkProgressSnapshot>
{
    private readonly IProgress<string>? _text=text;
    private readonly IProgress<WindowsSyncProgress> _target=target;
    private readonly object _gate=new();
    private long _lastWork,_lastText;private SyncProgressStage? _stage;
    public void Report(string value) => ReportText(value, false);
    private void ReportText(string value, bool phaseChanged)
    {
        lock(_gate){var now=Stopwatch.GetTimestamp();if(!phaseChanged&&_lastText!=0&&Stopwatch.GetElapsedTime(_lastText,now)<TimeSpan.FromMilliseconds(250))return;_lastText=now;}
        try{_text?.Report(value);}catch{}
    }
    // Phase transitions must replace the previous footer even when they occur
    // inside the per-file display throttle (for example empty-spool preflight).
    internal static void Status(IProgress<string>? progress, string value)
    {
        if (progress is WindowsSyncProgressReporter reporter) reporter.ReportText(value, true);
        else if (progress is not null) try { progress.Report(value); } catch { }
    }
    public void Report(SyncWorkProgressSnapshot value)
    {
        lock(_gate){var now=Stopwatch.GetTimestamp();if(_stage==value.Stage&&_lastWork!=0&&Stopwatch.GetElapsedTime(_lastWork,now)<TimeSpan.FromMilliseconds(250))return;_lastWork=now;_stage=value.Stage;}
        try{_target.Report(new(mapping,index,count,value){MappingId=mappingId,MappingGeneration=generation});}catch{}
    }
    internal static IProgress<string>? ForMapping(IProgress<string>? progress,string name,int index,int count,string? mappingId=null,long generation=0)
        =>progress is WindowsSyncProgressReporter p?new WindowsSyncProgressReporter(p._text,p._target,name,index,count,mappingId,generation):progress;
    internal static void Send(IProgress<string>? progress,SyncWorkProgressSnapshot value)
    {if(progress is IProgress<SyncWorkProgressSnapshot> detailed)try{detailed.Report(value);}catch{}}
}

internal sealed class SyncProgressCallback<T>(Action<T> callback):IProgress<T>
{ public void Report(T value)=>callback(value); }
