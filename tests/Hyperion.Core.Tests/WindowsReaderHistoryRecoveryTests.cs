using Xunit;

namespace Hyperion.Core.Tests;

public sealed partial class WindowsReadOnlyJournalRecoveryTests
{
    [Fact]
    public async Task TwentyActualNativeReplacementsRetainOldGapsAndContinueTransferringEdits()
    {
        if(!OperatingSystem.IsWindows()){Assert.Skip("Windows native journal fixture required");return;}
        await using var f=new Fixture();object?[]? original=null;
        for(var generation=1;generation<=21;generation++)
        {
            await using var reader=await f.Open();var session=Session(reader);
            var state=await session.ReadStateAsync(Ct);Assert.Equal(generation,state.Binding.SubscriptionGeneration);
            Assert.True(await reader.TransferAsync((_,_)=>Task.FromResult(true),Ct));
            if(generation>1)Assert.Equal(original,await f.Original());
            if(generation<=20)
            {
                await session.MarkGapAsync("JournalGap",Ct);
                original??=await f.Original();
            }
            else
            {
                File.WriteAllText(Path.Combine(f.Source,"one.md"),"changed after twenty recoveries");
                var paths=new List<string>();Assert.True(await reader.TransferAsync((p,_)=>{paths.AddRange(p);return Task.FromResult(true);},Ct));
                Assert.Contains("one.md",paths);
            }
        }
    }
}
