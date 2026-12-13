using System.Text.Json;
using System.IO;
using Hyperion.Windows;
using Hyperion.Windows.Desktop;
using Xunit;

namespace Hyperion.Windows.Tests;

public sealed partial class DesktopTests
{
    [Fact]
    public Task CompletedSynchronizationAndNativeHealthRemainDistinctAndDiagnosticIsPersisted()=>Sta.Run(async()=>
    {
        var profile=Profile();
        await using var controller=await DesktopSyncController.OpenAsync(profile);
        typeof(DesktopSyncController).GetProperty("Status",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.SetValue(controller,Outcome.Completed);
        controller.State.Enabled=true;controller.State.Connected=true;
        using var window=new DesktopWindow(controller,withTray:false,startAutomatically:false);
        static System.Windows.Controls.Border? Marker(System.Windows.DependencyObject node)
        {
            if(node is System.Windows.Controls.Border border&&System.Windows.Automation.AutomationProperties.GetAutomationId(border)=="NativeTrackingStatus")return border;
            return System.Windows.LogicalTreeHelper.GetChildren(node).OfType<System.Windows.DependencyObject>().Select(Marker).FirstOrDefault(value=>value is not null);
        }
        var mark=Assert.IsType<System.Windows.Controls.Border>(Marker(window.Surface));
        Assert.Same(System.Windows.Application.Current.FindResource("Success"),mark.Background);
        var failure=NativeTrackingFailure.Describe(new InvalidDataException("Original hardlink observation hash changed."),"ReadRetainedClaims");
        controller.Service.PublishNativeTracking(failure.Notice("fixture","Folder"));
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
        Assert.Contains("Changes processed",controller.Headline);Assert.Contains("native tracking unavailable",controller.Headline);
        Assert.True(controller.NativeTrackingPending);Assert.True(controller.NativeTrackingNeedsAttention);
        Assert.Same(System.Windows.Application.Current.FindResource("Warning"),mark.Background);
        var saved=new DesktopViewStore(profile.StateDirectory).Read()!;
        Assert.Contains(saved.Log,e=>e.Detail.Contains("Original hardlink observation hash changed.")&&e.Detail.Contains("ReadRetainedClaims"));
        controller.Service.PublishNativeTracking(new("fixture","Folder","native recovery scheduled","Full verification completed; retry scheduled",false,true));
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
        Assert.Contains("native tracking recovering",controller.Headline);Assert.False(controller.NativeTrackingNeedsAttention);
        controller.Service.PublishNativeTracking(new("fixture","Folder",null,"Native tracking active",false));
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
        Assert.Equal("Changes processed",controller.Headline);Assert.False(controller.NativeTrackingPending);
        Assert.Same(mark,Marker(window.Surface)); // the existing view updates without a rebuild or lost input focus
        Assert.Same(System.Windows.Application.Current.FindResource("Success"),mark.Background);
    });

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
