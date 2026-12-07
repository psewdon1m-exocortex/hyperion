using Hyperion.Windows;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed class WindowsPackagingPolicyTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InstallerTransactionKeepsOriginalDirectoryWithoutShellParsing(bool remove)
    {
        var target=Path.Combine(Path.GetTempPath(),"Hyperion custom & path","application");
        var package=Path.Combine(Path.GetTempPath(),"retained package.msi");
        var start=WindowsUpdateTransaction.CreateInstallerStartInfo(package,remove,target);
        Assert.False(start.UseShellExecute);
        Assert.Empty(start.ArgumentList);
        var expected=(remove?"/x ":"/i ")+"\""+Path.GetFullPath(package)+"\" /qn /norestart";
        if(!remove)expected+=" INSTALLDIR=\""+Path.GetFullPath(target)+"\"";
        Assert.Equal(expected,start.Arguments);
    }
    [Theory]
    [InlineData("bad\"path")]
    [InlineData("bad\rpath")]
    [InlineData("bad\npath")]
    public void InvalidInstallerPathsCannotBecomeAdditionalProperties(string path)
    {
        Assert.Throws<InvalidDataException>(()=>WindowsUpdateTransaction.CreateInstallerStartInfo(path,false,Application));
        Assert.Throws<InvalidDataException>(()=>WindowsUpdateTransaction.CreateInstallerStartInfo("package.msi",false,path));
    }
    private static string Application => Path.Combine(Path.GetTempPath(), "neptune-packaging-policy", "installed");

    [Fact]
    public void InstallerManagedDirectoryRejectsPortableUpdateBeforeReplacement()
    {
        var error = Assert.Throws<InvalidOperationException>(() => WindowsPackagingPolicy.RequirePortableDirectory(Application, Application));
        Assert.Contains("Windows Installer", error.Message);
    }

    [Fact]
    public void InstalledIdentityNormalizesTrailingSeparatorAndCase()
    {
        Assert.Throws<InvalidOperationException>(() => WindowsPackagingPolicy.RequirePortableDirectory(
            Application.ToUpperInvariant() + Path.DirectorySeparatorChar, Application));
    }

    [Fact]
    public void PortableDirectoryAndUnregisteredProfileRemainEligible()
    {
        WindowsPackagingPolicy.RequirePortableDirectory(Path.Combine(Path.GetTempPath(), "portable"), Application);
        WindowsPackagingPolicy.RequirePortableDirectory(Application, null);
        WindowsPackagingPolicy.RequirePortableDirectory(Application, "");
    }
}
