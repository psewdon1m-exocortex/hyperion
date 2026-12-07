using Hyperion.Windows;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed class HyperionStartupMigrationTests
{
    [Fact]
    public void CompletedStartupMigrationDoesNotReplayOrBlockALaterInstallerLocation()
    {
        var original=Path.Combine(Path.GetTempPath(),"original-hyperion-install");
        var current=Path.Combine(Path.GetTempPath(),"new-hyperion-install");
        var plan=new WindowsLegacyIntegrationMigration.Plan("exocortex.hyperion.legacy-startup-migration.v1","owned-migration",original,"committed",[]);
        Assert.False(WindowsLegacyIntegrationMigration.RequiresResume(plan,"owned-migration",current));
        Assert.Throws<InvalidDataException>(()=>WindowsLegacyIntegrationMigration.RequiresResume(plan with{Migration="another"},"owned-migration",current));
        Assert.Throws<InvalidDataException>(()=>WindowsLegacyIntegrationMigration.RequiresResume(plan with{Phase="unknown"},"owned-migration",current));
    }
    [Fact]
    public void IncompleteStartupMigrationStillRefusesAnotherInstallerLocation()
    {
        var original=Path.GetFullPath(Path.Combine(Path.GetTempPath(),"original-hyperion-install"));
        var current=Path.Combine(Path.GetTempPath(),"new-hyperion-install");
        var plan=new WindowsLegacyIntegrationMigration.Plan("exocortex.hyperion.legacy-startup-migration.v1","owned-migration",original,"prepared",[]);
        Assert.True(WindowsLegacyIntegrationMigration.RequiresResume(plan,"owned-migration",original));
        Assert.Throws<InvalidDataException>(()=>WindowsLegacyIntegrationMigration.RequiresResume(plan,"owned-migration",current));
    }
    [Fact]
    public void OwnedEnabledProfilesPreserveTheirExactIdentityAndDisabledOrForeignEntriesAreNotRewritten()
    {
        var install=Path.Combine(Path.GetTempPath(),"owned-hyperion-install");
        string Old(string profile)=>$"\"{Path.Combine(install,"Neptune.Windows.exe")}\" --profile \"{profile}\" --minimized";
        var entries=new Dictionary<string,string>{["Neptune"]=Old("default"),["Neptune-other"]=Old("other"),["Neptune-off"]="",["Neptune-dev"]="foreign development command",["Unrelated"]="keep"};
        var changes=WindowsLegacyIntegrationMigration.Prepare(install,entries,["default","other","off","dev"]);
        Assert.Equal(2,changes.Length);
        Assert.Equal("Hyperion",changes[0].NewName);Assert.Equal("Hyperion-other",changes[1].NewName);
        Assert.EndsWith("--profile \"other\" --minimized",changes[1].NewValue);
        Assert.Contains("Hyperion.Windows.exe",changes[1].NewValue);
        Assert.Equal("foreign development command",entries["Neptune-dev"]);Assert.Equal(5,entries.Count);
    }
    [Fact]
    public void ConflictingCanonicalActivationRefusesTheWholePlanBeforeAnyRegistryMutation()
    {
        var install=Path.Combine(Path.GetTempPath(),"owned-hyperion-install");
        var entries=new Dictionary<string,string>{["Neptune"]=$"\"{Path.Combine(install,"Neptune.Windows.exe")}\" --profile \"default\" --minimized",["Hyperion"]="different user choice"};
        Assert.Throws<IOException>(()=>WindowsLegacyIntegrationMigration.Prepare(install,entries,["default"]));
        Assert.Equal("different user choice",entries["Hyperion"]);Assert.Equal(2,entries.Count);
    }
}
