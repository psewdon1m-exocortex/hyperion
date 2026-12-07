using System.Security.Cryptography;
using Hyperion.Windows;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed class HyperionProfileMigrationTests
{
    [Fact]
    public async Task AllProfilesCredentialsUnknownDataAndEmptyDirectoriesPreservedWithCanonicalDatabaseNames()
    {
        using var f = new Fixture(); f.Seed();
        var before = f.Hashes(); var calls = 0;
        await WindowsProfileMigration.EnsureAtAsync(f.Local, root =>
        {
            calls++; Assert.True(File.Exists(Path.Combine(root,"profiles/default/hyperion.db")));
            Assert.False(File.Exists(Path.Combine(root,"profiles/default/neptune.db")));
            Assert.Equal(new byte[]{9,8,7},File.ReadAllBytes(Path.Combine(root,"profiles/other/connection.json")));
            // A readonly SQLite probe may modify only its own derived clone.
            File.WriteAllText(Path.Combine(root,"profiles/default/hyperion.db-shm"),"probe");
            return Task.CompletedTask;
        });
        Assert.Equal(1,calls); Assert.Equal(before,f.Hashes());
        foreach(var (name,hash) in before)
            Assert.Equal(hash,Hash(Path.Combine(f.Canonical,WindowsProfileMigration.TargetRelative(name))));
        Assert.True(Directory.Exists(Path.Combine(f.Canonical,"profiles/other/empty")));
        Assert.Throws<InvalidOperationException>(()=>{using var lease=WindowsHyperionMigrationFence.EnterLegacyAccessAt(f.Legacy);});
        using var first=WindowsProfileMigration.EnterCanonicalAccessAt(f.Local);
        using var second=WindowsProfileMigration.EnterCanonicalAccessAt(f.Local);
        await WindowsProfileMigration.EnsureAtAsync(f.Local,_=>throw new Exception("Committed migration must not reread/rewrite profiles"));
    }

    [Theory]
    [InlineData("prepared")]
    [InlineData("fenced")]
    [InlineData("backed-up")]
    [InlineData("staged")]
    [InlineData("directory-moved")]
    [InlineData("committed")]
    public async Task CrashAfterEachDurableBoundaryResumesWithoutDuplicateProfilesOrClearingOldWriterFence(string boundary)
    {
        using var f=new Fixture(); f.Seed(); var before=f.Hashes();
        await Assert.ThrowsAsync<InjectedCrash>(()=>WindowsProfileMigration.EnsureAtAsync(f.Local,_=>Task.CompletedTask,p=>{if(p==boundary)throw new InjectedCrash();}));
        Assert.Equal(before,f.Hashes());
        await WindowsProfileMigration.EnsureAtAsync(f.Local,_=>Task.CompletedTask);
        Assert.Equal(before,f.Hashes());
        Assert.Equal(2,Directory.GetDirectories(Path.Combine(f.Canonical,"profiles")).Length);
        Assert.Throws<InvalidOperationException>(()=>{using var lease=WindowsHyperionMigrationFence.EnterLegacyAccessAt(f.Legacy);});
    }

    [Fact]
    public async Task ActiveBridgeReaderPreventsAnyMigrationOrMarker()
    {
        using var f=new Fixture(); f.Seed(); var before=f.Hashes();
        using var reader=WindowsHyperionMigrationFence.EnterLegacyAccessAt(f.Legacy);
        await Assert.ThrowsAsync<IOException>(()=>WindowsProfileMigration.EnsureAtAsync(f.Local,_=>Task.CompletedTask));
        Assert.False(Directory.Exists(f.Canonical)); Assert.Equal(before,f.Hashes());
        Assert.False(File.Exists(Path.Combine(f.Legacy,"profiles",WindowsHyperionMigrationFence.MarkerName)));
    }

    [Fact]
    public async Task FailedHealthCannotActivateOrModifyOriginalsAndCanResumeAfterTheCauseIsFixed()
    {
        using var f=new Fixture(); f.Seed(); var before=f.Hashes();
        await Assert.ThrowsAsync<InvalidDataException>(()=>WindowsProfileMigration.EnsureAtAsync(f.Local,_=>throw new InvalidDataException("actual validation failure")));
        Assert.False(Directory.Exists(f.Canonical)); Assert.Equal(before,f.Hashes());
        Assert.Throws<IOException>(()=>{using var lease=WindowsProfileMigration.EnterCanonicalAccessAt(f.Local);});
        Assert.Throws<InvalidOperationException>(()=>{using var lease=WindowsHyperionMigrationFence.EnterLegacyAccessAt(f.Legacy);});
        await WindowsProfileMigration.EnsureAtAsync(f.Local,_=>Task.CompletedTask);
        Assert.Equal(before,f.Hashes());
    }

    [Fact]
    public async Task SourceMutationAfterInterruptedFenceIsNeverSilentlyCopiedOrOverwritten()
    {
        using var f=new Fixture(); f.Seed();
        await Assert.ThrowsAsync<InjectedCrash>(()=>WindowsProfileMigration.EnsureAtAsync(f.Local,_=>Task.CompletedTask,p=>{if(p=="fenced")throw new InjectedCrash();}));
        File.WriteAllText(Path.Combine(f.Legacy,"profiles/default/neptune.db"),"later legacy write");
        await Assert.ThrowsAsync<InvalidDataException>(()=>WindowsProfileMigration.EnsureAtAsync(f.Local,_=>Task.CompletedTask));
        Assert.Equal("later legacy write",File.ReadAllText(Path.Combine(f.Legacy,"profiles/default/neptune.db")));
        Assert.False(Directory.Exists(f.Canonical));
    }

    [Fact]
    public async Task ExistingIndependentHyperionTreeIsNotMergedAndUnknownMarkerIsNotRemoved()
    {
        using var f=new Fixture();f.Seed();Directory.CreateDirectory(f.Canonical);
        File.WriteAllText(Path.Combine(f.Canonical,"keep"),"independent");
        await Assert.ThrowsAsync<IOException>(()=>WindowsProfileMigration.EnsureAtAsync(f.Local,_=>Task.CompletedTask));
        Assert.Equal("independent",File.ReadAllText(Path.Combine(f.Canonical,"keep")));
        Directory.Delete(f.Canonical,true);
        var marker=Path.Combine(f.Legacy,"profiles",WindowsHyperionMigrationFence.MarkerName);File.WriteAllText(marker,"UNKNOWN");
        await Assert.ThrowsAsync<InvalidOperationException>(()=>WindowsProfileMigration.EnsureAtAsync(f.Local,_=>Task.CompletedTask));
        Assert.Equal("UNKNOWN",File.ReadAllText(marker));
    }

    [Fact]
    public async Task LaterUnsupportedLegacyWritesAreDetectedWithoutOverwritingEitherTree()
    {
        using var f=new Fixture();f.Seed();
        await WindowsProfileMigration.EnsureAtAsync(f.Local,_=>Task.CompletedTask);
        var canonical=Hash(Path.Combine(f.Canonical,"profiles/default/hyperion.db"));
        File.WriteAllText(Path.Combine(f.Legacy,"profiles/default/neptune.db"),"unsupported later legacy write");
        await Assert.ThrowsAsync<InvalidDataException>(()=>WindowsProfileMigration.EnsureAtAsync(f.Local,_=>Task.CompletedTask));
        Assert.Equal(canonical,Hash(Path.Combine(f.Canonical,"profiles/default/hyperion.db")));
        Assert.Equal("unsupported later legacy write",File.ReadAllText(Path.Combine(f.Legacy,"profiles/default/neptune.db")));
    }

    private static string Hash(string path)=>Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
    private sealed class InjectedCrash:Exception;
    private sealed class Fixture:IDisposable
    {
        public string Local{get;}=Path.Combine(Path.GetTempPath(),"hyperion030-migration-"+Guid.NewGuid().ToString("N"));
        public string Legacy=>Path.Combine(Local,"Neptune");
        public string Canonical=>Path.Combine(Local,"Hyperion");
        public void Seed()
        {
            Directory.CreateDirectory(Path.Combine(Legacy,"profiles/default"));Directory.CreateDirectory(Path.Combine(Legacy,"profiles/other/empty"));
            File.WriteAllBytes(Path.Combine(Legacy,"profiles/default/neptune.db"),[1,2,3]);
            File.WriteAllBytes(Path.Combine(Legacy,"profiles/default/neptune.db-wal"),[4,5,6]);
            File.WriteAllBytes(Path.Combine(Legacy,"profiles/default/neptune.db-shm"),[7,8,9]);
            File.WriteAllBytes(Path.Combine(Legacy,"profiles/other/connection.json"),[9,8,7]);
            File.WriteAllText(Path.Combine(Legacy,"profiles/other/UNKNOWN.json"),"retained original");
            File.WriteAllText(Path.Combine(Legacy,"profiles/default/client-instance-id"),"unchanged-source-identity");
        }
        public KeyValuePair<string,string>[] Hashes()=>Directory.GetFiles(Legacy,"*",SearchOption.AllDirectories)
            .Where(p=>!p.EndsWith(WindowsHyperionMigrationFence.MarkerName,StringComparison.Ordinal)&&!p.EndsWith(WindowsHyperionMigrationFence.LockName,StringComparison.Ordinal))
            .Select(p=>new KeyValuePair<string,string>(Path.GetRelativePath(Legacy,p).Replace('\\','/'),Hash(p))).OrderBy(p=>p.Key,StringComparer.Ordinal).ToArray();
        public void Dispose(){if(Directory.Exists(Local))Directory.Delete(Local,true);}
    }
}
