using Hyperion.Core;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed partial class JournalGapReplacementTests
{
    [Fact]
    public async Task BufferedReplacementPreservesAttemptAndObservesChangesAfterNativeCut()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Native NTFS required"); return; }
        await using var f = await WindowsFreshCycleTests.Fixture.Create();
        File.WriteAllText(Path.Combine(f.Source,"original"),"immutable");
        await Medium(async () =>
        {
            string old;
            await using (var engine = await Open(f))
            {
                old = engine.ScopeId;
                Assert.Null((await engine.InitialSyncAsync(Ct)).Error);
                await Session(engine).MarkGapAsync("JournalGap",Ct);
            }
            var before = await Snapshot(f,old);
            var request = new JournalGapReplacementRequest(Guid.NewGuid().ToString("N"), old);
            for (int i=0;i<4100;i++) File.WriteAllText(Path.Combine(f.Source,$"file-{i}"),"");
            for (int i=0;i<72;i++) Directory.CreateDirectory(Path.Combine(f.Source,$"dir-{i}","inner"));
            int calls = 0;
            string scope;
            await using (var first = await Replace(f,request,observer:(o,t) =>
            {
                if (o.Stage == WindowsCycleStage.BranchEnumerated && ++calls == 66)
                    throw new IOException("controlled stop after partial seed");
                return Task.CompletedTask;
            }))
            {
                scope = first.ScopeId;
                await Assert.ThrowsAsync<IOException>(()=>first.QualifyJournalReplacementAsync(Ct));
                Assert.True((long)(await f.Scalar($"SELECT files FROM local_cycle_scopes WHERE scope_id='{scope}'"))! >= 4096);
            }
            var staged=false;
            await using (var second = await Replace(f,request,observer:(o,t) =>
            {
                if (o.Stage == WindowsCycleStage.BranchEnumerated && !staged)
                {
                    staged=true;
                    File.WriteAllText(Path.Combine(f.Source,"late-arrival"),"after-cut");
                }
                return Task.CompletedTask;
            }))
            {
                await second.QualifyJournalReplacementAsync(Ct);
                Assert.True(staged);
                Assert.Equal(scope,second.ScopeId);
                Assert.Equal(LocalJournalReplacementStatus.Installed,second.JournalReplacement!.Status);
                Assert.Equal(2,second.JournalReplacement.CandidateAttempts);
            }
            Assert.Equal(1L,await f.Scalar($"SELECT count(*) FROM local_cycle_files WHERE scope_id='{scope}' AND path='late-arrival'"));
            Assert.Equal(0L,await f.Scalar($"SELECT count(*) FROM local_cycle_work WHERE scope_id='{scope}'"));
            Assert.Equal(2L,await f.Scalar("SELECT state FROM local_cycle_replacement_attempts WHERE attempt=1"));
            Assert.Equal(1L,await f.Scalar("SELECT state FROM local_cycle_replacement_attempts WHERE attempt=2"));
            Assert.Equal(before,await Snapshot(f,old));
            return true;
        });
    }
}
