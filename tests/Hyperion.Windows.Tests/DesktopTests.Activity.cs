using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Threading;
using Hyperion.Core;
using Hyperion.Windows;
using Hyperion.Windows.Desktop;
using Xunit;

namespace Hyperion.Windows.Tests;

public sealed partial class DesktopTests
{
    [Theory]
    [InlineData("complete", 1)]
    [InlineData("stop", 1)]
    [InlineData("network", 1)]
    [InlineData("complete", 2)]
    public Task AutomaticUnchangedFoldersPersistLiveRemotePhaseAndCompletionAcrossRestart(string ending, int folderCount) => Sta.Run(async () =>
    {
        var ct=TestContext.Current.CancellationToken;var profile=Profile();
        var id=await new ClientIdentityStore(profile.StateDirectory).GetOrCreateAsync(ct);
        var store=new HyperionStateStore(Path.Combine(profile.StateDirectory,"hyperion.db"));await store.InitializeAsync(ct);
        var bytes="unchanged"u8.ToArray();var hash=Convert.ToHexStringLower(SHA256.HashData(bytes));
        foreach(var name in new[]{"notes","documents"}.Take(folderCount))
        {
            var source=Path.Combine(Path.GetDirectoryName(profile.StateDirectory)!,name);Directory.CreateDirectory(source);
            var file=Path.Combine(source,"keep.txt");await File.WriteAllBytesAsync(file,bytes,ct);
            await store.AddMappingAsync(new(name,id,source,true,DateTimeOffset.UtcNow),ct);
            await store.UpsertSyncFileAsync(new(name,"keep.txt",bytes.Length,new(File.GetLastWriteTimeUtc(file)),hash,
                $"\"sha256-{hash}\"","synced",DateTimeOffset.UtcNow,null),ct);
            await store.UpsertSyncMappingStatsAsync(new(name,bytes.Length,1,DateTimeOffset.UtcNow.AddHours(-1)),ct);
        }
        new WindowsConnectionStore(profile.StateDirectory).Write(new(new("https://kernel.test"),new string('a',43),new string('b',43),"Assigned"));
        using var transport=new ActivityTransport(hash,ending=="network");using var http=new HttpClient(transport);
        await using(var controller=await DesktopSyncController.OpenAsync(profile,()=>new(profile,http)))
        {
            using var window=new DesktopWindow(controller,withTray:false,startAutomatically:false);
            window.Navigate(View.Activity);
            var running=controller.StartAsync(false); // automatic, no force/no upload
            try
            {
                await transport.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20),ct);
                await Dispatcher.Yield(DispatcherPriority.Background);
                var display=controller.Display;
                // A second independent root may still report its file audit.
                // Assert the global remote-stage display with one active root;
                // the two-root case separately retains per-folder history and
                // completion coverage below, without assuming event order.
                if(folderCount==1)
                {
                    Assert.Contains("Checking remote folders",display.Title);Assert.True(display.Indeterminate);
                    Assert.Contains("unavailable",display.Eta);Assert.DoesNotContain("1 / 1",display.Detail);
                }
                var saved=new DesktopViewStore(profile.StateDirectory).Read()!;
                Assert.Contains(saved.Log,e=>e.Action=="Folder started"&&e.Detail.Contains("Background verification"));
                Assert.Contains(saved.Log,e=>e.Action=="Folder phase"&&e.Detail.Contains("Checking remote folder structure"));
                Assert.DoesNotContain(saved.Log,e=>e.Action=="Folder completed");
                var terminal=FindTerminal(window.Surface)!;
                Assert.Contains("Checking remote folder structure",new TextRange(terminal.Document.ContentStart,terminal.Document.ContentEnd).Text);
                if(ending=="stop")await controller.StopAsync().WaitAsync(TimeSpan.FromSeconds(15),ct);
            }
            finally { transport.Release.TrySetResult();await running.WaitAsync(TimeSpan.FromSeconds(30),ct); }
            Assert.Equal(ending=="stop"?Outcome.Stopped:ending=="network"?Outcome.Waiting:Outcome.Completed,controller.Status);Assert.Equal(0,transport.Puts);Assert.Equal(0,transport.Deletes);
            var completions=controller.State.Log.Where(e=>e.Action=="Folder completed").ToArray();
            Assert.Equal(ending=="complete"?folderCount:0,completions.Length);
            Assert.All(completions,e=>{Assert.Contains("0 files uploaded",e.Detail);Assert.Contains("0 deferred",e.Detail);});
            Assert.Contains(controller.State.Log,e=>e.Action==(ending=="stop"?"Folder stopped":ending=="network"?"Folder deferred":"Verification completed"));
            if(ending=="network")Assert.Contains(controller.State.Log,e=>e.Action=="Waiting to retry"&&e.Level==LogLevel.Warning);
            Assert.DoesNotContain(new string('b',43),JsonSerializer.Serialize(controller.State.Log));
        }
        await using var reopened=await DesktopSyncController.OpenAsync(profile);
        Assert.Equal(ending=="complete"?folderCount:0,reopened.State.Log.Count(e=>e.Action=="Folder completed"));
        if(ending=="complete")Assert.NotNull(reopened.State.LastRun);
    });

    [Fact]
    public void ActivityCoalescesFileSamplesButKeepsWaitResumeAndNoUploadCompletion()
    {
        var state=new DesktopState();var journal=new DesktopActivityJournal((a,d,l)=>state.AddLog(a,d,level:l));
        WindowsSyncProgress P(SyncProgressStage stage)=>new("notes",1,1,new(stage)){MappingId="notes",Activity="audit"};
        for(var n=0;n<10000;n++)journal.Observe(P(SyncProgressStage.Syncing) with { Work=new(SyncProgressStage.Syncing,n,10000) });
        Assert.Equal(2,state.Log.Count);
        journal.Observe(P(SyncProgressStage.Waiting));journal.Observe(P(SyncProgressStage.Waiting));journal.Observe(P(SyncProgressStage.Syncing));
        journal.Observe(P(SyncProgressStage.Completed) with { Event=WindowsSyncEvent.FolderCompleted,UploadedFiles=0,DeferredFiles=0 });
        Assert.Single(state.Log,e=>e.Action=="Waiting to retry");Assert.Single(state.Log,e=>e.Action=="Retry resumed");
        Assert.Single(state.Log,e=>e.Action=="Folder completed");
        journal.Observe(P(SyncProgressStage.Waiting));journal.End(null,Outcome.Waiting);
        journal.Observe(P(SyncProgressStage.Syncing));Assert.Single(state.Log,e=>e.Action=="Folder retry started");
        for(var n=0;n<200;n++){journal.Observe(P(SyncProgressStage.Scanning) with { Event=WindowsSyncEvent.FolderStarted });journal.End("notes",Outcome.Failed,"source unavailable");}
        Assert.Equal(100,state.Log.Count);Assert.Contains(state.Log,e=>e.Action=="Folder failed");
    }

    [Fact]
    public Task SavedFailureRedactsCredentialsUrlsAndControlCharacters() => Sta.Run(async () =>
    {
        var profile=Profile();new WindowsConnectionStore(profile.StateDirectory).Write(new(new("https://kernel.test"),new string('a',43),new string('b',43),"Assigned"));
        await using var controller=await DesktopSyncController.OpenAsync(profile);
        controller.RecordFailure(new IOException("failed "+new string('a',43)+" https://name:password@host/path?key=private Bearer independent-secret\r\nforged"));
        await controller.StopAsync();
        var saved=JsonSerializer.Serialize(new DesktopViewStore(profile.StateDirectory).Read()!.Log);
        foreach(var secret in new[]{new string('a',43),"password","private","independent-secret"})Assert.DoesNotContain(secret,saved);
        Assert.DoesNotContain("\\r\\n",saved);Assert.Contains("[redacted]",saved);
    });

    [Fact]
    public void ProtectedCompletionRetiresDiscoveryContextWithoutFalseDeferredFolder()
    {
        var state=new DesktopState();var journal=new DesktopActivityJournal((a,d,l)=>state.AddLog(a,d,level:l));
        journal.Observe(new("notes",1,1,new(SyncProgressStage.Syncing)){MappingId="notes",Activity="initial"});
        journal.Observe(new("notes",1,1,new(SyncProgressStage.Completed)){MappingId="notes",Activity="protected",
            Event=WindowsSyncEvent.FolderCompleted,UploadedFiles=0,DeferredFiles=0});
        journal.End(null,Outcome.Completed);
        Assert.Single(state.Log,e=>e.Action=="Folder completed");Assert.DoesNotContain(state.Log,e=>e.Action=="Folder deferred");
        Assert.Contains(state.Log,e=>e.Action=="Folder mode changed");
    }

    private static RichTextBox? FindTerminal(DependencyObject node)
    {
        if(node is RichTextBox terminal)return terminal;
        foreach(var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())if(FindTerminal(child) is{} found)return found;
        return null;
    }
    private sealed class ActivityTransport(string hash,bool failTraversal):HttpMessageHandler
    {
        internal readonly TaskCompletionSource Entered=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Puts,Deletes;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            HttpResponseMessage Json(object body)=>new(HttpStatusCode.OK){Content=JsonContent.Create(body),RequestMessage=request};
            var route=request.RequestUri!.AbsolutePath;
            if(route=="/api/v1/register/snapshot")
            {
                using var values=JsonDocument.Parse("""{"services":{"saturn":{"sni":"volt://3518462b-bb66-459a-a1ab-c38a837740ab/1","port":"volt://3518462b-bb66-459a-a1ab-c38a837740ab/2","paths":{"sync":"volt://3518462b-bb66-459a-a1ab-c38a837740ab/3","sync_preferences":"volt://3518462b-bb66-459a-a1ab-c38a837740ab/4"}}}}""");
                return Json(new{schema="exocortex.register.snapshot.v1",revision=1,checksum=CanonicalJson.ComputeRegisterChecksum(values.RootElement),values=values.RootElement.Clone()});
            }
            if(route=="/api/v1/register/resolve")return Json(new{schema="exocortex.register.resolution.v1",values=new Dictionary<string,object>{
                ["services.saturn.sni"]=new{value="saturn.test"},["services.saturn.port"]=new{value="443"},
                ["services.saturn.paths.sync"]=new{value="/webdav/sync/"},["services.saturn.paths.sync_preferences"]=new{value="/preferences"}}});
            if(route=="/api/v1/device-session/heartbeat")return Json(new{id="82b44ad9-6360-45cc-9a0c-a36cce13b559",syncRootId="d3eeae64-79d8-492b-b4b7-3b535ebd2a48",syncFolderName="Assigned"});
            if(route.EndsWith("/capabilities",StringComparison.Ordinal))return new(HttpStatusCode.NotFound){RequestMessage=request};
            if(route=="/preferences")return Json(new{accentColor="#00A8FF"});
            if(route.StartsWith("/webdav/",StringComparison.Ordinal))
            {
                if(request.Method==HttpMethod.Put)Interlocked.Increment(ref Puts);
                if(request.Method==HttpMethod.Delete)Interlocked.Increment(ref Deletes);
                if(request.Method==HttpMethod.Head){var r=new HttpResponseMessage(HttpStatusCode.OK);r.Headers.ETag=new($"\"sha256-{hash}\"");return r;}
                if(request.Method.Method=="PROPFIND")
                {
                    if(request.Headers.GetValues("Depth").Single()=="0")return new((HttpStatusCode)207)
                    {Content=new StringContent($"<d:multistatus xmlns:d=\"DAV:\"><d:response><d:href>{route}</d:href><d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response></d:multistatus>")};
                    Entered.TrySetResult();await Release.Task.WaitAsync(ct);
                    if(failTraversal){var r=new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);r.Headers.RetryAfter=new(TimeSpan.FromMinutes(1));return r;}
                    return new((HttpStatusCode)207){Content=new StringContent("<d:multistatus xmlns:d=\"DAV:\" />")};
                }
                if(request.Method.Method=="MKCOL")return new(HttpStatusCode.MethodNotAllowed); // pre-existing remote folders
                return new(HttpStatusCode.Created);
            }
            throw new InvalidOperationException("Unexpected fixture route "+route);
        }
    }
}
