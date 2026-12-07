using System.Collections.Concurrent;
using System.Text.Json;
using Hyperion.Windows;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed class WindowsJsonJournalContextTests
{
    [Fact]
    public void DurableJournalCanBeWrittenByASynchronousCallerWithoutPumpingItsUiContext()
    {
        var root=Path.Combine(Path.GetTempPath(),"hyperion-json-context-"+Guid.NewGuid().ToString("N"));
        var path=Path.Combine(root,"journal.json");var text=new string('x',256*1024);
        var context=new DeferredContext();Exception? failure=null;
        using var finished=new ManualResetEventSlim();
        var thread=new Thread(()=>
        {
            SynchronizationContext.SetSynchronizationContext(context);
            try{WindowsProfileCommands.WriteJsonAsync(path,new{Phase="prepared",Rows=DelayedRows(text)}).GetAwaiter().GetResult();}
            catch(Exception e){failure=e;}
            finally{finished.Set();}
        }){IsBackground=true};
        thread.Start();var completedWithoutPumping=thread.Join(TimeSpan.FromSeconds(5));
        // The original failure must not leak a background actor. Drain only
        // this test's captured continuations to release it after recording RED.
        if(!completedWithoutPumping)
        {
            var previous=SynchronizationContext.Current;SynchronizationContext.SetSynchronizationContext(null);
            try
            {
                var stop=DateTime.UtcNow.AddSeconds(5);
                while(!finished.IsSet&&DateTime.UtcNow<stop)
                {
                    if(context.Pending.TryDequeue(out var work))work.Callback(work.State);
                    else Thread.Sleep(10);
                }
            }
            finally{SynchronizationContext.SetSynchronizationContext(previous);}
        }
        Assert.True(thread.Join(TimeSpan.FromSeconds(5)),"Owned journal probe did not join; retain fixture");
        try
        {
            Assert.Null(failure);
            using var json=JsonDocument.Parse(File.ReadAllBytes(path));
            Assert.Equal(text,json.RootElement.GetProperty("Rows")[0].GetString());
            Assert.Empty(Directory.GetFiles(root,"*.partial"));
            Assert.True(completedWithoutPumping,"Durable journal captured a blocked single-thread UI context");
        }
        finally{Directory.Delete(root,true);}
    }
    private static async IAsyncEnumerable<string> DelayedRows(string text)
    {
        // Force a genuine asynchronous serializer boundary rather than relying
        // on a particular disk/cache speed to expose context capture.
        await Task.Delay(50).ConfigureAwait(false);
        yield return text;
    }
    private sealed class DeferredContext:SynchronizationContext
    {
        internal ConcurrentQueue<(SendOrPostCallback Callback,object? State)> Pending{get;}=new();
        public override void Post(SendOrPostCallback callback,object? state)=>Pending.Enqueue((callback,state));
    }
}
