using System.Text.Json;
using Hyperion.Windows;
using Hyperion.Windows.Desktop;
using Xunit;

namespace Hyperion.Windows.Tests;

public sealed partial class DesktopTests
{
    [Fact]
    public Task BackgroundNativeProgressIsVisibleAndPersistedWhileForegroundIsIdle()=>Sta.Run(async()=>
    {
        var profile=Profile();
        await using(var controller=await DesktopSyncController.OpenAsync(profile))
        {
            controller.Service.PublishNativeTracking(new("fixture","Folder","catching up; 270000 observations pending", "InstallQualifiedPrefix; qualified USN 1000; 270000 journal observations pending",false));
            Assert.Contains("270000",controller.Notice);Assert.False(controller.Active);
            Assert.Contains(controller.State.Log,e=>e.Action=="Native tracking · Folder"&&e.Detail.Contains("InstallQualifiedPrefix"));
            var stored=new DesktopViewStore(profile.StateDirectory).Read()!;Assert.Contains(stored.Log,e=>e.Detail.Contains("270000"));
            controller.Service.PublishNativeTracking(new("fixture","Folder",null,"Native change tracking active; pending 0",false));
            Assert.Null(controller.Notice);Assert.Contains(controller.State.Log,e=>e.Detail.Contains("active; pending 0"));
            Assert.True(controller.State.Log.Count<=100);
        }
        await using var reopened=await DesktopSyncController.OpenAsync(profile);
        Assert.Contains(reopened.State.Log,e=>e.Detail.Contains("270000"));Assert.Null(reopened.Notice);
    });
}
