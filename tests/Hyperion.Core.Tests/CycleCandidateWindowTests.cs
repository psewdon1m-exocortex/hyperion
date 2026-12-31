using Hyperion.Core;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed class CycleCandidateWindowTests
{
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
