using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;
using Hyperion.Core;
using Hyperion.Windows;
using Hyperion.Windows.Desktop;
using Controls = System.Windows.Controls;
using Xunit;

namespace Hyperion.Windows.Tests;

public sealed partial class DesktopTests
{
    [Theory]
    [InlineData(@"drafts\note.txt", "drafts/note.txt")]
    [InlineData(@"C:\Work\Notes\drafts\note.txt", "drafts/note.txt")]
    [InlineData(@"c:\work\notes\Архив\заметка.txt", "Архив/заметка.txt")]
    [InlineData(@"C:\Work\Notes\cache\", "cache")]
    [InlineData(@"C:\Work\Notes", null)]
    [InlineData(@"C:\Work\Notes-other\secret.txt", null)]
    [InlineData(@"C:\Work\outside.txt", null)]
    [InlineData(@"D:\Work\Notes\secret.txt", null)]
    [InlineData(@"C:relative.txt", null)]
    [InlineData(@"..\outside.txt", null)]
    [InlineData(@"cache\..\outside.txt", null)]
    public void ExclusionsAcceptFilesAndAbsoluteDescendantsButRejectOtherRoots(string input, string? expected)
        => Assert.Equal(expected, DesktopSyncController.ExclusionPath(@"C:\Work\Notes", input));

    [Fact]
    public Task ChangingDelayAndExclusionsDuringAnActiveSessionPreservesFolderAndFiles() => Sta.Run(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var profile = Profile();
        var source = Path.Combine(Path.GetDirectoryName(profile.StateDirectory)!, "source");
        Directory.CreateDirectory(source);
        var file = Path.Combine(source, "work.txt");
        await File.WriteAllTextAsync(file, "original", ct);
        var client = await new ClientIdentityStore(profile.StateDirectory).GetOrCreateAsync(ct);
        var store = new HyperionStateStore(Path.Combine(profile.StateDirectory, "hyperion.db"));
        await store.InitializeAsync(ct);
        await store.AddMappingAsync(new("source", client, source, true, DateTimeOffset.UtcNow), ct);
        new WindowsConnectionStore(profile.StateDirectory).Write(new(new("https://kernel.test"), new string('a',43), new string('b',43), "Assigned"));
        using var transport = new HeldTransport();
        using var http = new HttpClient(transport);
        await using var controller = await DesktopSyncController.OpenAsync(profile, () => new(profile, http));
        var mirror = Assert.Single(controller.State.Mirrors);
        var active = controller.StartAsync(false);
        try
        {
            await transport.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            var change = controller.SetSyncDelayAsync(mirror, 3600);
            Assert.False(change.IsCompleted);
            await controller.StopAsync().WaitAsync(TimeSpan.FromSeconds(15), ct);
            await change.WaitAsync(TimeSpan.FromSeconds(15), ct);
            await active;
            Assert.True(transport.Cancelled);
            Assert.Equal(3600, mirror.SyncDelaySeconds);
            Assert.True(mirror.Enabled);
            Assert.Equal("original", await File.ReadAllTextAsync(file, ct));
            controller.Resume();
            await controller.StartAsync(false).WaitAsync(TimeSpan.FromSeconds(15), ct);
            await controller.SaveExclusionsAsync(mirror, [], ["work.txt"]);
            Assert.Equal("work.txt", Assert.Single(mirror.Excluded));
            Assert.Equal(3600, mirror.SyncDelaySeconds);
            await controller.SaveExclusionsAsync(mirror, ["work.txt"], []);
            Assert.Empty(mirror.Excluded);
            Assert.Equal("original", await File.ReadAllTextAsync(file, ct));
            var waiting = controller.StartAsync(false);
            await controller.SetMappingEnabledAsync(mirror, false);
            await waiting.WaitAsync(TimeSpan.FromSeconds(15), ct);
            Assert.Equal(Outcome.Stopped, controller.Status);
            Assert.Null(mirror.Scheduled);
            Assert.DoesNotContain(controller.State.Log, entry => entry.Action == "Waiting to retry");
            Assert.Equal(0, transport.Mutations);
        }
        finally { await controller.StopAsync(); }
    });

    [Fact]
    public Task AddedFolderIsPersistedPausedWhileExclusionsAreConfiguredWithoutNetworkWork() => Sta.Run(async () =>
    {
        var profile = Profile();
        var source = Path.Combine(Path.GetDirectoryName(profile.StateDirectory)!, "source");
        Directory.CreateDirectory(Path.Combine(source, "cache"));
        await File.WriteAllTextAsync(Path.Combine(source, "private.txt"), "excluded file");
        await File.WriteAllTextAsync(Path.Combine(source, "cache", "private.txt"), "excluded directory");
        await File.WriteAllTextAsync(Path.Combine(source, "keep.txt"), "included file");
        new WindowsConnectionStore(profile.StateDirectory).Write(new(new("https://kernel.test"), new string('a',43), new string('b',43), "Assigned"));
        using var transport = new NoAutomaticFolderNetwork(); using var http = new HttpClient(transport);
        await using (var controller = await DesktopSyncController.OpenAsync(profile, () => new(profile, http)))
        {
            Assert.True(controller.State.Enabled); Assert.True(controller.State.Connected);
            await controller.AddMappingAsync(source);
            var mirror = Assert.Single(controller.State.Mirrors);
            Assert.False(mirror.Enabled); Assert.False(controller.Active);
            Assert.True(mirror.ExactMirrorEnabled);
            using var window = new DesktopWindow(controller, withTray: false, startAutomatically: false);
            window.Navigate(View.Mirrors);
            var viewport = Assert.Single(window.Surface.Children.OfType<Controls.ScrollViewer>());
            var page = Assert.IsType<Controls.StackPanel>(viewport.Content);
            var row = Assert.IsType<Controls.Grid>(page.Children[2]);
            var rail = Assert.Single(row.Children.OfType<CardRail>());
            var exactMirror = rail.Children.OfType<Controls.Viewbox>().Select(slot => slot.Child)
                .OfType<Controls.Primitives.ToggleButton>().Single(card => Equals(card.Content, "Exact mirror"));
            var peer = new System.Windows.Automation.Peers.ToggleButtonAutomationPeer(exactMirror);
            var toggle = Assert.IsAssignableFrom<System.Windows.Automation.Provider.IToggleProvider>(
                peer.GetPattern(System.Windows.Automation.Peers.PatternInterface.Toggle));
            toggle.Toggle();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (mirror.Configuring || mirror.ExactMirrorEnabled) await Task.Delay(10, deadline.Token);
            await controller.SaveExclusionsAsync(mirror, [], ["private.txt", "cache"]);
            var snapshot = WindowsLocalSnapshot.Read(source, CancellationToken.None, new("legacy", mirror.Excluded));
            Assert.Equal("keep.txt", Assert.Single(snapshot.Entries).RelativePath);
            Assert.Equal(0, transport.Requests); Assert.False(controller.Active);
        }
        await using var reopened = await DesktopSyncController.OpenAsync(profile);
        var retained = Assert.Single(reopened.State.Mirrors);
        Assert.False(retained.Enabled);
        Assert.False(retained.ExactMirrorEnabled);
        Assert.Equal(new[] { "cache", "private.txt" }, retained.Excluded);
        Assert.Equal("excluded file", await File.ReadAllTextAsync(Path.Combine(source, "private.txt")));
        Assert.Equal("excluded directory", await File.ReadAllTextAsync(Path.Combine(source, "cache", "private.txt")));
    });

    [Fact]
    public Task ExclusionEditorNormalizesFileSelectionAndHighlightsOnlySavedNonemptyLists() => Sta.Run(async () =>
    {
        var profile = Profile();
        var source = Path.Combine(Path.GetDirectoryName(profile.StateDirectory)!, "source"); Directory.CreateDirectory(source);
        var file = Path.Combine(source, "draft.txt"); await File.WriteAllTextAsync(file, "unchanged");
        await using var controller = await DesktopSyncController.OpenAsync(profile);
        await controller.AddMappingAsync(source); var mirror = Assert.Single(controller.State.Mirrors);
        using var owner = new DesktopWindow(controller, withTray:false, startAutomatically:false);
        _ = new System.Windows.Interop.WindowInteropHelper(owner).EnsureHandle();
        var dialog = owner.ExclusionsDialog(mirror);
        try
        {
            var field = ExclusionElements<Controls.TextBox>(dialog).Single();
            var add = ExclusionElements<Controls.Button>(dialog).Single(button => Equals(button.Content,"Add exclusion"));
            var list = ExclusionElements<Controls.ListBox>(dialog).Single();
            Assert.Contains(ExclusionElements<Controls.Button>(dialog), button => Equals(button.Content,"Choose file…"));
            Assert.Contains(ExclusionElements<Controls.Button>(dialog), button => Equals(button.Content,"Choose folder…"));
            field.Text = file; add.RaiseEvent(new RoutedEventArgs(Controls.Button.ClickEvent));
            Assert.Equal("draft.txt", Assert.Single(list.Items.Cast<string>()));
            field.Text = Path.Combine(Path.GetDirectoryName(source)!, "outside.txt"); add.RaiseEvent(new RoutedEventArgs(Controls.Button.ClickEvent));
            Assert.Equal("draft.txt", Assert.Single(list.Items.Cast<string>()));
            await controller.SaveExclusionsAsync(mirror, [], list.Items.Cast<string>().ToArray());
        }
        finally { dialog.Close(); }
        foreach (var look in new[] { Look.Dark, Look.Light })
        {
            controller.State.Theme = look; owner.Navigate(View.Mirrors);
            Palette.Apply(Application.Current.Resources, look, linked:false);
            owner.Surface.Measure(new Size(900,675)); owner.Surface.Arrange(new Rect(0,0,900,675)); owner.Surface.UpdateLayout();
            var button = ExclusionElements<Controls.Button>(owner.Surface).Single(value => Equals(value.Content,"Exclusions"));
            Assert.Same(Application.Current.Resources["Accent"], button.Background);
            Assert.Same(Application.Current.Resources["OnAccent"], button.Foreground);
        }
        await controller.SaveExclusionsAsync(mirror, mirror.Excluded.ToArray(), []);
        owner.Navigate(View.Mirrors); owner.Surface.UpdateLayout();
        var neutral = ExclusionElements<Controls.Button>(owner.Surface).Single(value => Equals(value.Content,"Exclusions"));
        Assert.NotSame(Application.Current.Resources["Accent"], neutral.Background);
        Assert.Equal("unchanged", await File.ReadAllTextAsync(file));
    });

    private static IEnumerable<T> ExclusionElements<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T value) yield return value;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach (var match in ExclusionElements<T>(child)) yield return match;
    }
    private sealed class NoAutomaticFolderNetwork : HttpMessageHandler
    {
        internal int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        { Interlocked.Increment(ref Requests); throw new InvalidOperationException("A newly added paused folder must not start network work."); }
    }
}
