using Hyperion.Core;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed class CycleCandidateWindowTests
{
    [Fact]
    public void NewlyEligibleJobsCanRunBeforeTheSerialTailWithoutDroppingOriginalWork()
    {
        var window = new CycleCandidateWindow();
        var dirs = Enumerable.Range(0,16).Select(i=>new CycleCandidateWindow.Hint($"dir{i}","root",true,0));
        var first = Enumerable.Range(0,64).Select(i=>new CycleCandidateWindow.Hint($"first{i}","root",false,16));
        var tail = Enumerable.Range(0,32).Select(i=>new CycleCandidateWindow.Hint($"large{i}","root",false,8000000)).ToArray();
        window.Fill([..dirs,..first,..tail]);
        for(int i=0;i<80;i++)
        {
            Assert.False(window.CanRefresh);
            window.Take(i>=16);
        }
        Assert.True(window.CanRefresh);
        var children=Enumerable.Range(0,32).Select(i=>new CycleCandidateWindow.Hint($"c{i}","dir0",false,1024)).ToArray();
        window.Refresh([..children,..children,tail[0] with { Size=1024 },
            new("existing","dir0",false,10,true),new("empty","dir0",false,0),new("dir","dir0",true,0)]);
        Assert.Equal(64,window.Count);
        foreach(var child in children)Assert.Equal(child.Node,window.Take(true));
        Assert.False(window.CanRefresh);
        Assert.Throws<InvalidOperationException>(()=>window.Refresh(children));
        foreach(var original in tail)Assert.Equal(original.Node,window.Take(true));
        Assert.Equal(0,window.Count);
    }

    [Theory]
    [InlineData(8192,80)]
    [InlineData(256,2048)]
    [InlineData(127,0)]
    public void ParentRefreshStaysBoundedAndEvenAnEmptyResultCannotLoop(int total,int added)
    {
        var window = new CycleCandidateWindow();
        var dirs = Enumerable.Range(0,total).Select(i=>new CycleCandidateWindow.Hint($"dir{i}","root",true,0)).ToArray();
        window.Fill(dirs);
        for(int i=0;i<80;i++)window.Take(false);
        Assert.True(window.CanRefresh);
        window.Refresh(Enumerable.Range(0,added==0?0:8192).Select(i=>new CycleCandidateWindow.Hint($"c{i}","dir0",false,10)).ToArray());
        Assert.Equal(total-80+added,window.Count);
        for(int i=0;i<added;i++)window.Take(true);
        Assert.False(window.CanRefresh);
        foreach(var dir in dirs.Skip(80))Assert.Equal(dir.Node,window.Take(false));
        Assert.Equal(0,window.Count);
    }

    [Fact]
    public void KnownRemoteNamesDoNotSplitPairsButStillDrainInThisWindow()
    {
        var hints=Enumerable.Range(0,80)
            .Select(i=>new CycleCandidateWindow.Hint($"file{i}","p",false,8192,i%5==0)).ToArray();
        var w=new CycleCandidateWindow();
        w.Fill([new("new-dir","root",true,0),.. hints,new("old-dir","root",true,0,true)]);
        Assert.Equal("old-dir",w.Take(false));
        var ordered=Enumerable.Range(0,80).Select(_=>w.Take(true)).ToArray();
        Assert.Equal(hints.Where(h=>!h.RemoteName).Select(h=>h.Node),ordered.Take(64));
        Assert.Equal(hints.Where(h=>h.RemoteName).Select(h=>h.Node),ordered.Skip(64));
        Assert.Equal("new-dir",w.Take(false));
        Assert.Equal(0,w.Count);
    }

    [Theory]
    [InlineData(false,16)]
    [InlineData(true,64)]
    public void BoundedTurnsAllowFilesAndParentsToProgress(bool seeded,int files)
    {
        int offset=0;
        for(int i=0;i<(files+16)*3;i++)
        {
            var lane=CycleCandidateWindow.Lane(offset,seeded);
            Assert.Equal(i%(files+16)>=16,lane.Files);
            offset=lane.Next;
        }
        Assert.Equal(0,offset);
    }

    [Fact]
    public void InterleavedParentsProduceAdjacentFullPairsWithoutStarvingOtherWork()
    {
        var hints = Enumerable.Range(0, 8192)
            .Select(i => new CycleCandidateWindow.Hint(i.ToString(), (i % 128).ToString(), false, 512))
            .ToArray();
        var window = new CycleCandidateWindow();
        window.Fill(hints);
        Assert.Throws<InvalidOperationException>(() => window.Fill(hints));
        var drained = Enumerable.Range(0,hints.Length).Select(_ => int.Parse(window.Take(true))).ToArray();
        Assert.Equal(0,window.Count);
        Assert.Equal(Enumerable.Range(0,hints.Length),drained.Order());
        foreach (var pair in drained.Chunk(32)) Assert.Single(pair.Select(i=>hints[i].Parent).Distinct());
    }

    [Fact]
    public void UnevenParentTailsDoNotSplitTheNextFullJobs()
    {
        int[] sizes = [49, 37, 33, 32, 20, 17, 16, 16, 15, 5, 1];
        var hints = sizes.SelectMany((n, p) => Enumerable.Range(0, n)
            .Select(i => new CycleCandidateWindow.Hint($"{p}/{i}", p.ToString(), false, 4096))).ToArray();
        var window = new CycleCandidateWindow();
        window.Fill(hints);
        var files = Enumerable.Range(0, hints.Length).Select(_ => window.Take(true)).ToArray();
        Assert.Equal(hints.Select(h => h.Node).Order(), files.Order());
        var full = sizes.Sum(n => n / SmallFileBatchScheduler.BulkItems);
        foreach (var job in files.Chunk(SmallFileBatchScheduler.BulkItems).Take(full))
            Assert.Single(job.Select(f => f.Split('/')[0]).Distinct());
        Assert.Equal(0, window.Count);
    }

    [Fact]
    public void ComplementaryTailsShareWindowsWithoutSplittingAParent()
    {
        // The page includes 15/1, 14/2, ... pairs and a mixture of whole jobs.
        int[] sizes = [47, 46, 45, 44, 43, 42, 41, 40, 24, 7, 6, 5, 4, 3, 2, 1];
        var hints = sizes.SelectMany((n,p) => Enumerable.Range(0,n)
            .Select(i => new CycleCandidateWindow.Hint($"{p}/{i}",p.ToString(),false,100))).ToArray();
        var window = new CycleCandidateWindow();
        window.Fill(hints);
        var files = Enumerable.Range(0,hints.Length).Select(_ => window.Take(true)).ToArray();
        Assert.Equal(hints.Select(x => x.Node).Order(),files.Order());
        var jobs = files.Chunk(16).Sum(group => group.Select(id => id.Split('/')[0]).Distinct().Count());
        Assert.Equal(sizes.Sum(n => (n + 15) / 16),jobs);
        Assert.Equal(0,window.Count);
    }

    [Fact]
    public void DirectoryAndFileLanesDrainPartialGroupsEmptyAndLargeFiles()
    {
        var window = new CycleCandidateWindow();
        window.Fill([new("zero","a",false,0),new("large","a",false,262145),
            new("a","a",false,2),new("dir","root",true,0),new("b","b",false,262144),new("c","b",false,7)]);
        Assert.Equal("b",window.Take(true));
        Assert.Equal("dir",window.Take(false));
        Assert.Equal("c",window.Take(true));
        Assert.Equal("a",window.Take(false));
        Assert.Equal("zero",window.Take(true));
        Assert.Equal("large",window.Take(true));
        Assert.Equal(0,window.Count);
        Assert.Throws<InvalidOperationException>(()=>window.Fill(new CycleCandidateWindow.Hint[8193]));
    }
}
