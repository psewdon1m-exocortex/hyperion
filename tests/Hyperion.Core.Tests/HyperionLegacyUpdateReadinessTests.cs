using System.Text.Json;
using Hyperion.Windows;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed class HyperionLegacyUpdateReadinessTests
{
    [Theory]
    [InlineData("healthy",true)]
    [InlineData("rolled-back",true)]
    [InlineData("prepared",false)]
    [InlineData("previous-retained",false)]
    [InlineData("installed",false)]
    [InlineData("rollback-pending",false)]
    [InlineData("unknown",false)]
    public void AnUnfinishedLegacyBinaryTransactionCannotCrossTheProfileWriterBoundary(string phase,bool ready)
    {
        using var f=new Fixture();
        File.WriteAllText(f.Journal,JsonSerializer.Serialize(new{Schema="neptune.windows-update.v1",Target=f.Installation,Phase=phase}));
        var before=File.ReadAllBytes(f.Journal);
        if(ready)WindowsBridgeHealth.RequireReadyInstallationForMigrationAt(f.Installation);
        else Assert.Throws<InvalidOperationException>(()=>WindowsBridgeHealth.RequireReadyInstallationForMigrationAt(f.Installation));
        Assert.Equal(before,File.ReadAllBytes(f.Journal));
        Assert.False(Directory.Exists(Path.Combine(f.Root,"Hyperion")));
    }
    [Fact]
    public void UnknownJournalIdentityAndRetainedHelperCannotBeUsedToStartMigration()
    {
        using var f=new Fixture();
        WindowsBridgeHealth.RequireReadyInstallationForMigrationAt(f.Installation);
        File.WriteAllText(f.Journal,JsonSerializer.Serialize(new{Schema="neptune.windows-update.v1",Target=f.Root,Phase="healthy"}));
        Assert.Throws<InvalidDataException>(()=>WindowsBridgeHealth.RequireReadyInstallationForMigrationAt(f.Installation));
        File.WriteAllText(Path.Combine(f.Installation,"update-recovery-target.json"),"retained recovery input");
        Assert.Throws<InvalidOperationException>(()=>WindowsBridgeHealth.RequireReadyInstallationForMigrationAt(f.Installation));
    }
    private sealed class Fixture:IDisposable
    {
        public string Root{get;}=Path.Combine(Path.GetTempPath(),"hyperion-legacy-update-ready-"+Guid.NewGuid().ToString("N"));
        public string Installation=>Path.Combine(Root,"installed");public string Journal=>Installation+".neptune-update.json";
        public Fixture()=>Directory.CreateDirectory(Installation);
        public void Dispose()=>Directory.Delete(Root,true);
    }
}
