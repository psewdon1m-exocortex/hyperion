using System.Security.Cryptography;
using Hyperion.Windows;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed class HyperionMigrationFenceTests
{
    [Fact]
    public void ReadOnlyHealthCoordinationDoesNotCreateProfilesOrInventData()
    {
        using var f = new Fixture();
        using (WindowsHyperionMigrationFence.EnterLegacyAccessAt(f.Root))
        {
            Assert.False(Directory.Exists(Path.Combine(f.Root, "profiles")));
            Assert.Equal(0, new FileInfo(Path.Combine(f.Root, WindowsHyperionMigrationFence.LockName)).Length);
        }
    }

    [Fact]
    public void AllLegacyInstancesShareReadersAndAnExclusiveMigratorWaitsForTheirExit()
    {
        using var f = new Fixture();
        using (var first = WindowsHyperionMigrationFence.EnterLegacyAccessAt(f.Root))
        using (var second = WindowsHyperionMigrationFence.EnterLegacyAccessAt(f.Root))
            Assert.Throws<IOException>(() => { using var lease = new FileStream(Path.Combine(f.Root, WindowsHyperionMigrationFence.LockName), FileMode.Open, FileAccess.ReadWrite, FileShare.None); });
        using var migrator = new FileStream(Path.Combine(f.Root, WindowsHyperionMigrationFence.LockName), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Throws<IOException>(() => { using var lease = WindowsHyperionMigrationFence.EnterLegacyAccessAt(f.Root); });
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-json")]
    [InlineData("{\"phase\":\"committed\"}")]
    public void AnyDurableMarkerBlocksOldAccessWithoutChangingDataOrClearingTheFence(string marker)
    {
        using var f = new Fixture(); var profiles = Path.Combine(f.Root, "profiles"); Directory.CreateDirectory(profiles);
        var data = Path.Combine(profiles, "retained-profile.bin"); File.WriteAllBytes(data, [1, 2, 3, 4]);
        var path = Path.Combine(profiles, WindowsHyperionMigrationFence.MarkerName); File.WriteAllText(path, marker);
        var before = SHA256.HashData(File.ReadAllBytes(data));
        Assert.Throws<InvalidOperationException>(() => { using var lease = WindowsHyperionMigrationFence.EnterLegacyAccessAt(f.Root); });
        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(data))); Assert.Equal(marker, File.ReadAllText(path));
        Assert.False(File.Exists(Path.Combine(f.Root, WindowsHyperionMigrationFence.LockName)));
    }

    [Fact]
    public void DirectoryAtTheMarkerIsAlsoUnknownAndCannotEnableAnOldWriter()
    {
        using var f = new Fixture(); Directory.CreateDirectory(Path.Combine(f.Root, "profiles", WindowsHyperionMigrationFence.MarkerName));
        Assert.Throws<InvalidOperationException>(() => { using var lease = WindowsHyperionMigrationFence.EnterLegacyAccessAt(f.Root); });
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "neptune025-fence-" + Guid.NewGuid().ToString("N"));
        public void Dispose()
        {
            var full = Path.GetFullPath(Root);
            if (!full.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(full).StartsWith("neptune025-fence-", StringComparison.Ordinal)) throw new IOException("Unexpected fixture path.");
            if (Directory.Exists(full)) Directory.Delete(full, recursive: true);
        }
    }
}
