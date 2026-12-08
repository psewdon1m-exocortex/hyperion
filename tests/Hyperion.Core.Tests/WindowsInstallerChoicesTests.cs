using Hyperion.Windows;
using System.Text.Json;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed class WindowsInstallerChoicesTests
{
    [Theory]
    [InlineData(false,false)][InlineData(false,true)][InlineData(true,false)][InlineData(true,true)]
    public void DurableChoicesArePassedExplicitlyToTheRestoredMsi(bool startup,bool desktop)
    {
        var root=Path.GetFullPath(Path.Combine(Path.GetTempPath(),"installer choices"));
        var command=startup?$"\"{Path.Combine(root,"Hyperion.Windows.exe")}\" --profile \"default\" --minimized":"";
        var choices=WindowsUpdateTransaction.QualifyInstallerChoices(root,command,desktop?"1":"0");
        Assert.Equal(new WindowsInstallerChoices(startup,desktop),choices);
        var restored=JsonSerializer.Deserialize<WindowsInstallerChoices>(JsonSerializer.Serialize(choices));
        var process=WindowsUpdateTransaction.CreateInstallerStartInfo(Path.Combine(root,"previous.msi"),false,root,restored);
        Assert.Contains("HYPERION_UI_CHOICES=1",process.Arguments);
        Assert.Contains("HYPERION_AUTOSTART="+(startup?"1":"0"),process.Arguments);
        Assert.Contains("HYPERION_DESKTOP_SHORTCUT="+(desktop?"1":"0"),process.Arguments);
        Assert.Throws<InvalidDataException>(()=>WindowsUpdateTransaction.CreateInstallerStartInfo(Path.Combine(root,"previous.msi"),true,root,restored));
    }

    [Fact]
    public void ArbitraryStartupCommandsAndUnrecognizedRegistryTypesAreNotReplayed()
    {
        var root=Path.GetFullPath(Path.GetTempPath());
        Assert.Throws<InvalidDataException>(()=>WindowsUpdateTransaction.QualifyInstallerChoices(root,"unrelated.exe", "1"));
        Assert.Throws<InvalidDataException>(()=>WindowsUpdateTransaction.QualifyInstallerChoices(root,1,"1"));
        Assert.Throws<InvalidDataException>(()=>WindowsUpdateTransaction.QualifyInstallerChoices(root,"", "unexpected"));
        Assert.Equal(new(false,false),WindowsUpdateTransaction.QualifyInstallerChoices(root,null,null));
    }
}
