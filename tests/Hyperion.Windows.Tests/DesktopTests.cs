using System.IO;
using System.Net;
using System.Net.Http;
using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Threading;
using Controls = System.Windows.Controls;
using Hyperion.Core;
using Hyperion.Windows;
using Hyperion.Windows.Desktop;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Hyperion.Windows.Tests;

// In-memory WPF and real profile/service contracts. These tests never show a
// window, send input, or claim interactive desktop/installer acceptance.
public sealed partial class DesktopTests
{
    [Fact]
    public Task ApprovedShellLoadsEveryPageAndEmbeddedFontsWithoutStartingSync() => Sta.Run(async () =>
    {
        var profile = Profile() with { ProfileId = "desktop-layout" };
        await using var controller = await DesktopSyncController.OpenAsync(profile);
        using var window = new DesktopWindow(controller, withTray: false, startAutomatically: false);
        Assert.Equal(900, window.Width); Assert.Equal(675, window.Height);
        var icon = Assert.IsAssignableFrom<System.Windows.Media.Imaging.BitmapSource>(window.Icon);
        Assert.Equal(1024, icon.PixelWidth); // taskbar source must not be a decoded 16px ICO frame
        Assert.False(controller.Active); Assert.Empty(controller.State.Mirrors);
        foreach (var font in new[] { Typography.Interface, Typography.Display, Typography.Editorial, Typography.Technical })
            Assert.Contains(font.GetTypefaces(), face => face.TryGetGlyphTypeface(out var glyph) && glyph.FontUri.Scheme == "pack");
        var viewport = Assert.Single(window.Surface.Children.OfType<Controls.ScrollViewer>());
        foreach (var page in Enum.GetValues<View>())
        {
            window.Navigate(page);
            window.Surface.Measure(new Size(900, 675)); window.Surface.Arrange(new Rect(0, 0, 900, 675)); window.Surface.UpdateLayout();
            Assert.True(double.IsFinite(window.Surface.ActualWidth));
            Assert.InRange(window.Surface.ActualHeight, 1, 675);
            if (page == View.Overview) continue;
            var content = Assert.IsType<Controls.StackPanel>(viewport.Content);
            var heading = Assert.IsType<Controls.DockPanel>(content.Children[0]);
            var back = Assert.Single(heading.Children.OfType<Controls.Button>());
            Assert.Equal("Back to Overview", AutomationProperties.GetName(back));
            Assert.Same(Application.Current.FindResource("OverviewBackButton"), back.Style);
            var arrow = Assert.IsType<System.Windows.Shapes.Path>(back.Content);
            Assert.Equal(2, arrow.StrokeThickness);
            Assert.Equal(22, arrow.Width);
            if (page == View.Settings)
            {
                var title = Assert.IsType<Controls.TextBlock>(Assert.Single(heading.Children.OfType<Controls.Viewbox>()).Child);
                Assert.Equal("SETTINGS", title.Text);
                Assert.Equal(Typography.Display, title.FontFamily);
                var firstSection = Assert.IsType<Controls.Border>(content.Children[1]);
                Assert.Equal(12, firstSection.TranslatePoint(new Point(), content).Y - heading.ActualHeight, precision: 1);
                var sections = content.Children.Cast<UIElement>().Skip(1).Select(element => Assert.IsType<Controls.Border>(element)).ToArray();
                Assert.Equal(7, sections.Length);
                var options = sections.Select(section => Assert.Single(
                    Assert.IsType<Controls.Grid>(section.Child).Children.OfType<Controls.StackPanel>())).ToArray();
                Assert.Equal(new[] { 2, 2, 2, 2, 2, 3, 2 }, options.Select(group => group.Children.Count));
                var interval = Assert.IsType<Controls.StackPanel>(options[1].Children[1]);
                Assert.Equal("Verification interval", Assert.IsType<Controls.TextBlock>(interval.Children[0]).Text);
                Assert.IsType<Controls.WrapPanel>(interval.Children[1]);
                Assert.All(options, group => Assert.All(group.Children.OfType<FrameworkElement>().Skip(1),
                    control => Assert.Equal(12, control.Margin.Top)));
                Assert.All(sections, section =>
                {
                    Assert.Equal(new Thickness(0), section.BorderThickness);
                    Assert.Same(Application.Current.FindResource("Surface"), section.Background);
                });
                foreach (var (upper, lower) in sections.Zip(sections.Skip(1)))
                {
                    var bottom = upper.TranslatePoint(new Point(0, upper.ActualHeight), content).Y;
                    Assert.Equal(12, lower.TranslatePoint(new Point(), content).Y - bottom, precision: 1);
                }
                VerifyScaleFeedback(back);
                Assert.Equal(Controls.ScrollBarVisibility.Hidden, viewport.VerticalScrollBarVisibility);
                Assert.True(viewport.ScrollableHeight > 0);
                viewport.ScrollToBottom();
                window.Surface.UpdateLayout();
                Assert.Equal(viewport.ScrollableHeight, viewport.VerticalOffset, precision: 1);
                var diagnosticsBottom = sections[^1].TranslatePoint(new Point(0, sections[^1].ActualHeight), viewport).Y;
                Assert.InRange(diagnosticsBottom, 1, viewport.ViewportHeight + 1);
            }
            back.RaiseEvent(new RoutedEventArgs(Controls.Button.ClickEvent));
            Assert.IsType<Controls.Grid>(viewport.Content);
        }
        var chrome = Assert.IsType<Controls.DockPanel>(Assert.IsType<Controls.Border>(window.Surface.Children[0]).Child);
        var controls = Assert.Single(chrome.Children.OfType<Controls.StackPanel>());
        var buttons = controls.Children.OfType<Controls.Button>().ToArray();
        Assert.Equal(new[] { "Minimize", "Close" }, buttons.Select(AutomationProperties.GetName));
        foreach (var button in buttons)
        {
            Assert.Equal(Colors.Transparent, Assert.IsType<SolidColorBrush>(button.Background).Color);
            VerifyScaleFeedback(button);
        }
        Assert.False(controller.Active);
    });

    [Theory]
    [InlineData("00:00:01", 1)]
    [InlineData("01:00:00", 3600)]
    [InlineData("23:59:59", 86399)]
    [InlineData("24:00:00", 86400)]
    public void SyncDelayAcceptsWholeSecondsWithinOneDay(string value, int seconds)
        => Assert.Equal(seconds, DesktopWindow.ParseSyncDelay(value));

    [Theory]
    [InlineData("00:00:00")]
    [InlineData("24:00:01")]
    [InlineData("01:60:00")]
    [InlineData("-1:00:00")]
    [InlineData("1:00")]
    public void SyncDelayRejectsInvalidDurations(string value)
        => Assert.Throws<ArgumentException>(() => DesktopWindow.ParseSyncDelay(value));

    [Fact]
    public Task SyncDelayEditorStartsAtOneHourAndPersistsPausedFolderSettings() => Sta.Run(async () =>
    {
        var profile = Profile();
        var source = Path.Combine(Path.GetDirectoryName(profile.StateDirectory)!, "source");
        Directory.CreateDirectory(source);
        await using (var controller = await DesktopSyncController.OpenAsync(profile))
        {
            await controller.AddMappingAsync(source);
            var mirror = Assert.Single(controller.State.Mirrors);
            Assert.False(mirror.Enabled);
            using var owner = new DesktopWindow(controller, withTray: false, startAutomatically: false);
            _ = new System.Windows.Interop.WindowInteropHelper(owner).EnsureHandle();
            var dialog = owner.SyncDelayDialog(mirror);
            var field = Assert.Single(ExclusionElements<Controls.TextBox>(dialog));
            var enabled = Assert.Single(ExclusionElements<Controls.CheckBox>(dialog));
            Assert.Equal("01:00:00", field.Text);
            Assert.False(field.IsEnabled);
            enabled.IsChecked = true;
            Assert.True(field.IsEnabled);
            dialog.Close();
            await controller.SetSyncDelayAsync(mirror, 3600);
            Assert.False(controller.Active);
            await controller.SetProtectedSynchronizationAsync(true);
            Assert.True(controller.State.ProtectedSynchronizationEnabled);
            Assert.Equal(3600, mirror.SyncDelaySeconds);
        }
        await using var reopened = await DesktopSyncController.OpenAsync(profile);
        var restored = Assert.Single(reopened.State.Mirrors);
        Assert.Equal(3600, restored.SyncDelaySeconds);
        Assert.True(reopened.State.ProtectedSynchronizationEnabled);
        Assert.False(restored.Enabled);
        await reopened.SetSyncDelayAsync(restored, 0);
        Assert.Equal(0, restored.SyncDelaySeconds);
    });

    [Fact]
    public Task FolderRowsKeepFiveCompactSquareActionsAndReturnToOverview() => Sta.Run(async () =>
    {
        await using var controller = await DesktopSyncController.OpenAsync(Profile());
        controller.State.Mirrors.Add(new Mirror
        {
            Id = "notes", Path = @"C:\Projects\Notes", Enabled = true,
            ConfirmedFiles = 120, ConfirmedBytes = 1_000_000, ConfirmedAt = DateTimeOffset.Now
        });
        controller.State.Mirrors.Add(new Mirror { Id = "archive", Path = @"C:\Projects\Archive", ExactMirrorEnabled = false });
        using var window = new DesktopWindow(controller, withTray: false, startAutomatically: false);
        window.Navigate(View.Mirrors);
        Layout(900, 675);

        var viewport = Assert.Single(window.Surface.Children.OfType<Controls.ScrollViewer>());
        var page = Assert.IsType<Controls.StackPanel>(viewport.Content);
        var heading = Assert.IsType<Controls.DockPanel>(page.Children[0]);
        var back = Assert.Single(heading.Children.OfType<Controls.Button>());
        Assert.Equal("Back to Overview", AutomationProperties.GetName(back));
        Assert.True(back.TranslatePoint(new Point(), page).X > page.ActualWidth / 2);
        var row = Assert.IsType<Controls.Grid>(page.Children[2]);
        var details = Assert.Single(row.Children.OfType<Controls.Border>());
        var summary = Assert.IsType<Controls.StackPanel>(details.Child);
        Assert.All(summary.Children.Cast<UIElement>(), child => Assert.IsType<Controls.TextBlock>(child));
        var review = Assert.IsType<Controls.MenuItem>(Assert.Single(details.ContextMenu.Items));
        Assert.Equal("Review", review.Header);
        var rail = Assert.Single(row.Children.OfType<CardRail>());
        var slots = rail.Children.Cast<Controls.Viewbox>().ToArray();
        var cards = slots.Select(slot => Assert.IsAssignableFrom<Controls.Primitives.ButtonBase>(slot.Child)).ToArray();
        Assert.Equal(new[] { "Exclusions", "Remove", "Sync delay", "Exact mirror", "Sync this folder" }, cards.Select(card => (string)card.Content));
        Assert.True(Assert.IsType<Controls.Primitives.ToggleButton>(cards[3]).IsChecked == true);
        Assert.Equal("Sync delay Off", AutomationProperties.GetName(cards[2]));
        Assert.InRange(row.ActualHeight, 1, 100);

        foreach (var card in cards)
        {
            var frame = Assert.IsType<Controls.Border>(card.Template.FindName("Card", card));
            Assert.Equal(new CornerRadius(9), frame.CornerRadius);
            Assert.Equal(details.CornerRadius, frame.CornerRadius);
            Assert.Equal(card.ActualWidth, card.ActualHeight);
        }
        Assert.Equal(details.ActualHeight, rail.ActualHeight, precision: 0);
        var nextRow = Assert.IsType<Controls.Grid>(page.Children[3]);
        Assert.Equal(2, nextRow.TranslatePoint(new Point(), page).Y - row.TranslatePoint(new Point(0, row.ActualHeight), page).Y, precision: 1);
        var nextRail = Assert.Single(nextRow.Children.OfType<CardRail>());
        var nextCard = Assert.IsAssignableFrom<Controls.Primitives.ButtonBase>(
            nextRail.Children.OfType<Controls.Viewbox>().ElementAt(3).Child);
        await CheckHoverClearance();
        foreach (var look in new[] { Look.Dark, Look.Light, Look.Dark })
        {
            var resources = Application.Current.Resources;
            Palette.Apply(resources, look, linked: false);
            bool dark = look == Look.Dark;
            if (dark) Assert.Equal(Color.FromRgb(237, 232, 222), Assert.IsType<SolidColorBrush>(details.Background).Color);
            else Assert.IsType<ImageBrush>(details.Background);
            Assert.Same(cards[0].Background, details.Background);
            Assert.Same(nextCard.Background, details.Background);
            Assert.Same(resources["Accent"], cards[3].Background);
            var folderPath = Assert.IsType<Controls.TextBlock>(summary.Children[0]);
            var ink = dark ? Color.FromRgb(24, 24, 22) : Color.FromRgb(237, 233, 223);
            Assert.Equal(ink, Assert.IsType<SolidColorBrush>(folderPath.Foreground).Color);
            var muted = dark ? Color.FromRgb(87, 83, 75) : Color.FromRgb(183, 179, 169);
            Assert.All(summary.Children.OfType<Controls.TextBlock>().Skip(1),
                text => Assert.Equal(muted, Assert.IsType<SolidColorBrush>(text.Foreground).Color));
        }
        CheckSpacing();
        Layout(600, 450);
        CheckSpacing();
        Assert.All(cards, card => Assert.Equal(card.ActualWidth, card.ActualHeight));
        back.RaiseEvent(new RoutedEventArgs(Controls.Button.ClickEvent));
        Layout(900, 675);
        Assert.IsType<Controls.Grid>(viewport.Content);
        Assert.False(controller.Active);

        async Task CheckHoverClearance()
        {
            var transitioning = new[] { cards[0], cards[3], nextCard };
            foreach (var card in transitioning)
                Assert.True(VisualStateManager.GoToState(card, "MouseOver", useTransitions: false));
            await Task.Delay(40, TestContext.Current.CancellationToken);
            rail.SpaceCards();
            nextRail.SpaceCards();
            window.Surface.UpdateLayout();

            var previousRight = details.TranslatePoint(new Point(details.ActualWidth, 0), page).X;
            foreach (var card in cards)
            {
                var visibleCard = SurfaceBounds(card);
                Assert.Equal(2, visibleCard.Left - previousRight, precision: 1);
                previousRight = visibleCard.Right;
            }
            Assert.False(rail.ClipToBounds);
            Assert.True(previousRight > rail.TranslatePoint(new Point(rail.ActualWidth, 0), page).X);
            var hovered = SurfaceBounds(cards[3]);
            Assert.True(hovered.Height > slots[^1].ActualHeight);
            Assert.InRange(SurfaceBounds(nextCard).Top - hovered.Bottom, .9, 2);

            foreach (var card in transitioning)
                Assert.True(VisualStateManager.GoToState(card, "Normal", useTransitions: false));

            Rect SurfaceBounds(Controls.Primitives.ButtonBase card)
            {
                var frame = Assert.IsType<Controls.Border>(card.Template.FindName("Card", card));
                return frame.TransformToAncestor(page).TransformBounds(new Rect(frame.RenderSize));
            }
        }

        void CheckSpacing()
        {
            FrameworkElement previous = details;
            foreach (var slot in slots)
            {
                var left = slot.TranslatePoint(new Point(), row).X;
                var previousRight = previous.TranslatePoint(new Point(previous.ActualWidth, 0), row).X;
                Assert.Equal(2, left - previousRight, precision: 1);
                Assert.Equal(slot.ActualWidth, slot.ActualHeight, precision: 0);
                previous = slot;
            }
            Assert.InRange(previous.TranslatePoint(new Point(previous.ActualWidth, 0), row).X, 1, row.ActualWidth + .1);
        }

        void Layout(double width, double height)
        {
            window.Surface.Measure(new Size(width, height));
            window.Surface.Arrange(new Rect(0, 0, width, height));
            window.Surface.UpdateLayout();
        }
    });

    [Fact]
    public Task OverlayWindowsHaveOneLightOutlineInBothThemes() => Sta.Run(async () =>
    {
        await using var controller = await DesktopSyncController.OpenAsync(Profile());
        using var owner = new DesktopWindow(controller, withTray: false, startAutomatically: false);
        _ = new System.Windows.Interop.WindowInteropHelper(owner).EnsureHandle();
        using var tray = new TrayPanel(owner, controller, () => { }, () => { }, () => { }, () => { });
        var clear = owner.ClearActivityDialog();
        var exclusions = owner.ExclusionsDialog(new Mirror { Id = "notes", Path = @"C:\Projects\Notes" });
        try
        {
            var overlays = new[] { tray, clear, exclusions };
            foreach (var (look, outline) in new[]
            {
                (Look.Dark, Color.FromRgb(173, 168, 157)), (Look.Light, Color.FromRgb(165, 158, 145))
            })
            {
                Palette.Apply(Application.Current.Resources, look, linked: false);
                Assert.All(overlays, window =>
                {
                    var frame = Assert.IsType<Controls.Border>(window.Content);
                    Assert.Equal(new Thickness(1), frame.BorderThickness);
                    Assert.True(frame.SnapsToDevicePixels);
                    Assert.Equal(outline, Assert.IsType<SolidColorBrush>(frame.BorderBrush).Color);
                });
            }
            Assert.Same(owner.Surface, owner.Content);
        }
        finally
        {
            clear.Close();
            exclusions.Close();
        }
    });

    [Fact]
    public Task FolderAndLogButtonsUseAnimatedFeedbackWithTheirOriginalColors() => Sta.Run(async () =>
    {
        await using var controller = await DesktopSyncController.OpenAsync(Profile());
        controller.State.AddLog("Ready", "Test activity");
        using var window = new DesktopWindow(controller, withTray: false, startAutomatically: false);
        var viewport = Assert.Single(window.Surface.Children.OfType<Controls.ScrollViewer>());

        window.Navigate(View.Mirrors);
        Layout();
        var folders = Assert.IsType<Controls.StackPanel>(viewport.Content);
        var addControl = Assert.IsType<Controls.StackPanel>(folders.Children[1]);
        var openRow = Assert.Single(addControl.Children.OfType<Controls.StackPanel>());
        var open = Assert.Single(openRow.Children.OfType<Controls.Button>());
        CheckButton(open, "OnAccent", "Accent");
        VerifyScaleFeedback(open);
        open.RaiseEvent(new RoutedEventArgs(Controls.Button.ClickEvent));
        Layout();
        var editor = Assert.Single(addControl.Children.OfType<Controls.Border>());
        var form = Assert.IsType<Controls.StackPanel>(editor.Child);
        var submit = Assert.Single(Assert.Single(form.Children.OfType<Controls.WrapPanel>())
            .Children.OfType<Controls.Button>(), button => Equals(button.Content, "Add folder"));
        CheckButton(submit, "OnAccent", "Accent");

        window.Navigate(View.Activity);
        Layout();
        var activity = Assert.IsType<Controls.StackPanel>(viewport.Content);
        var heading = Assert.IsType<Controls.DockPanel>(activity.Children[0]);
        var toolbar = Assert.Single(heading.Children.OfType<Controls.StackPanel>());
        var actions = Assert.Single(toolbar.Children.OfType<Controls.WrapPanel>());
        var copy = Assert.Single(actions.Children.OfType<Controls.Button>(), button => Equals(button.Content, "Copy logs"));
        var clear = Assert.Single(actions.Children.OfType<Controls.Button>(), button => Equals(button.Content, "Clear logs"));
        CheckButton(copy, "ButtonInk", "ButtonSurface");
        CheckButton(clear, "ButtonDanger", "ButtonSurface");
        Assert.Same(open.Template, clear.Template);
        VerifyScaleFeedback(copy);
        VerifyScaleFeedback(clear);

        void Layout()
        {
            window.Surface.Measure(new Size(900, 675));
            window.Surface.Arrange(new Rect(0, 0, 900, 675));
            window.Surface.UpdateLayout();
        }

        static void CheckButton(Controls.Button button, string foreground, string background)
        {
            button.ApplyTemplate();
            var frame = Assert.IsType<Controls.Border>(button.Template.FindName("Face", button));
            Assert.Equal(new Thickness(1), frame.BorderThickness);
            Assert.Same(Application.Current.FindResource(foreground), button.Foreground);
            Assert.Same(Application.Current.FindResource(background), frame.Background);
        }
    });

    [Fact]
    public Task SettingsButtonsSwapColorsAndAnimateInBothThemes() => Sta.Run(async () =>
    {
        await using var controller = await DesktopSyncController.OpenAsync(Profile());
        controller.State.Theme = Look.Dark;
        controller.State.Automatic = true;
        controller.State.IntervalMinutes = 15;
        using var window = new DesktopWindow(controller, withTray: false, startAutomatically: false);
        window.Navigate(View.Settings);
        var viewport = Assert.Single(window.Surface.Children.OfType<Controls.ScrollViewer>());

        var buttons = CheckTheme(Look.Dark, "Dark");
        buttons["Light"].RaiseEvent(new RoutedEventArgs(Controls.Button.ClickEvent));
        buttons = CheckTheme(Look.Light, "Light");
        buttons["Dark"].RaiseEvent(new RoutedEventArgs(Controls.Button.ClickEvent));
        CheckTheme(Look.Dark, "Dark");

        Dictionary<string, Controls.Button> CheckTheme(Look look, string selectedTheme)
        {
            Assert.Equal(look, controller.State.Theme);
            window.Surface.Measure(new Size(900, 675));
            window.Surface.Arrange(new Rect(0, 0, 900, 675));
            window.Surface.UpdateLayout();
            var settings = TextButtons(Assert.IsType<Controls.StackPanel>(viewport.Content))
                .ToDictionary(button => (string)button.Content);
            Assert.Equal(10, settings.Count);
            var resources = Application.Current.Resources;
            foreach (var caption in new[] { "Dark", "Light", "System", "5 min", "15 min", "30 min",
                         "Configure connection", "Check for updates", "Exit", "Open diagnostics" })
            {
                var button = settings[caption];
                bool selected = caption == selectedTheme || caption == "15 min";
                var face = Assert.IsType<Controls.Border>(button.Template.FindName("Face", button));
                Assert.Same(resources["NavInk"], button.Foreground);
                Assert.Same(resources[selected ? "SettingsSelection" : "NavPaper"], face.Background);
                Assert.Same(resources[selected ? "Focus" : "Control"], face.BorderBrush);
            }
            var neutral = settings["Configure connection"];
            var selectedInterval = settings["15 min"];
            bool dark = look == Look.Dark;
            if (dark) Assert.Equal(Color.FromRgb(237, 232, 222), Assert.IsType<SolidColorBrush>(neutral.Background).Color);
            else Assert.IsType<ImageBrush>(neutral.Background);
            Assert.Equal(dark ? Color.FromRgb(24, 24, 22) : Color.FromRgb(237, 233, 223),
                Assert.IsType<SolidColorBrush>(neutral.Foreground).Color);
            Assert.Equal(dark ? Color.FromRgb(244, 198, 180) : Color.FromRgb(73, 48, 39),
                Assert.IsType<SolidColorBrush>(selectedInterval.Background).Color);
            VerifyScaleFeedback(neutral);
            VerifyScaleFeedback(selectedInterval);
            return settings;
        }

        static IEnumerable<Controls.Button> TextButtons(DependencyObject parent) =>
            parent is Controls.Button { Content: string } button ? [button]
                : LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>().SelectMany(TextButtons);
    });

    private static void VerifyScaleFeedback(Controls.Button button)
    {
        var hitTarget = Assert.IsType<Controls.Grid>(button.Template.FindName("HitTarget", button));
        var face = Assert.IsType<Controls.Border>(button.Template.FindName("Face", button));
        var size = hitTarget.RenderSize;
        var scale = Assert.IsType<ScaleTransform>(face.RenderTransform);
        var common = Assert.Single(VisualStateManager.GetVisualStateGroups(hitTarget).OfType<VisualStateGroup>());
        foreach (var (visualState, magnification) in new[] { ("MouseOver", 1.06), ("Pressed", .94), ("Normal", 1d) })
        {
            Assert.True(VisualStateManager.GoToState(button, visualState, useTransitions: false));
            Assert.Equal(visualState, common.CurrentState.Name);
            // Apply the state's zero-duration animation without waiting for a desktop render tick.
            common.CurrentState.Storyboard.SeekAlignedToLastTick(hitTarget, TimeSpan.Zero,
                System.Windows.Media.Animation.TimeSeekOrigin.BeginTime);
            Assert.Equal(Colors.Transparent, Assert.IsType<SolidColorBrush>(hitTarget.Background).Color);
            Assert.Same(button.Background, face.Background);
            Assert.Same(button.BorderBrush, face.BorderBrush);
            Assert.Equal(size, hitTarget.RenderSize);
            Assert.Equal(magnification, scale.ScaleX, precision: 4);
            Assert.Equal(magnification, scale.ScaleY, precision: 4);
        }
    }

    [Fact]
    public Task TrayActionsHaveDistinctHoverPressedAndDisabledVisuals() => Sta.Run(async () =>
    {
        await using var controller = await DesktopSyncController.OpenAsync(Profile());
        using var owner = new DesktopWindow(controller, withTray: false, startAutomatically: false);
        _ = new System.Windows.Interop.WindowInteropHelper(owner).EnsureHandle();
        using var tray = new TrayPanel(owner, controller, () => { }, () => { }, () => { }, () => { });
        tray.Surface.Measure(new Size(272, double.PositiveInfinity));
        tray.Surface.Arrange(new Rect(tray.Surface.DesiredSize));
        var actions = Assert.IsType<System.Windows.Controls.StackPanel>(tray.Surface.Children[1]);
        var buttons = actions.Children.Cast<System.Windows.Controls.Button>().ToArray();
        Assert.Equal(4, buttons.Length);
        Assert.All(buttons, button => Assert.Same(buttons[0].Template, button.Template));
        Assert.NotNull(buttons[0].FocusVisualStyle);

        var button = buttons[0];
        button.ApplyTemplate();
        var highlight = Assert.IsType<System.Windows.Controls.Border>(button.Template.FindName("Highlight", button));
        var label = Assert.IsType<System.Windows.Controls.ContentPresenter>(button.Template.FindName("Label", button));
        var row = Assert.IsType<System.Windows.Controls.Border>(button.Template.FindName("Row", button));
        foreach (var (state, highlightOpacity, offset, rowOpacity) in new[]
        {
            ("Normal", 0d, 0d, 1d), ("MouseOver", .13d, 0d, 1d),
            ("Pressed", .28d, 1d, 1d), ("MouseOver", .13d, 0d, 1d),
            ("Normal", 0d, 0d, 1d), ("Pressed", .28d, 1d, 1d),
            ("Disabled", 0d, 0d, .45d), ("Normal", 0d, 0d, 1d)
        })
        {
            button.IsEnabled = state != "Disabled";
            Assert.True(VisualStateManager.GoToState(button, state, useTransitions: false));
            await Task.Delay(40, TestContext.Current.CancellationToken);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal(highlightOpacity, highlight.Opacity, precision: 4);
            Assert.Equal(offset, Assert.IsType<TranslateTransform>(label.RenderTransform).Y);
            Assert.Equal(rowOpacity, row.Opacity);
        }
        Assert.False(controller.Active);
    });

    [Fact]
    public Task RealProfileAndDpapiConnectionSurviveFolderLifecycleAndRestart() => Sta.Run(async () =>
    {
        var profile = Profile();
        var source = Path.Combine(Path.GetDirectoryName(profile.StateDirectory)!, "source"); Directory.CreateDirectory(source);
        var original = Path.Combine(source, "keep.txt"); await File.WriteAllTextAsync(original, "local original");
        var identity = await new ClientIdentityStore(profile.StateDirectory).GetOrCreateAsync();
        var connections = new WindowsConnectionStore(profile.StateDirectory);
        connections.Write(new(new("https://kernel.test"), new string('a', 43), new string('b', 43), "Assigned"));
        var protectedFile = Directory.GetFiles(profile.StateDirectory).Single(file => Path.GetFileName(file).Contains("connection", StringComparison.OrdinalIgnoreCase));
        var protectedBytes = await File.ReadAllBytesAsync(protectedFile);
        var preferences = new WindowsPreferencesStore(profile.StateDirectory);
        preferences.Write(new("light", false, false) { MinimumFreeDiskBytes = 123456, SmallBatchMappings = ["retained"] });
        await using (var controller = await DesktopSyncController.OpenAsync(profile))
        {
            Assert.Equal(identity, controller.ClientId); Assert.True(controller.State.Connected);
            Assert.False(controller.State.Enabled); Assert.Equal(Look.Light, controller.State.Theme);
            await controller.AddMappingAsync(source);
            var mirror = Assert.Single(controller.State.Mirrors);
            Assert.False(mirror.Enabled); // exclusions can be configured before opting in
            Assert.Null(mirror.ConfirmedAt); Assert.Equal(0, mirror.ConfirmedBytes);
            await controller.SetMappingEnabledAsync(mirror, false); Assert.False(mirror.Enabled);
            await controller.SetMappingEnabledAsync(mirror, true); Assert.True(mirror.Enabled);
            await controller.SaveExclusionsAsync(mirror, mirror.Excluded.ToArray(), mirror.Excluded.Append("cache").ToArray());
            Assert.Contains("cache", mirror.Excluded);
            controller.State.Automatic = false; controller.SaveViewPreferences();
            await controller.RemoveMappingAsync(mirror); Assert.Empty(controller.State.Mirrors);
        }
        await using var reopened = await DesktopSyncController.OpenAsync(profile);
        Assert.Equal(identity, reopened.ClientId); Assert.Empty(reopened.State.Mirrors);
        Assert.False(reopened.State.Automatic);
        Assert.Equal("local original", await File.ReadAllTextAsync(original));
        Assert.Equal(protectedBytes, await File.ReadAllBytesAsync(protectedFile));
        Assert.Equal(123456, preferences.Read().MinimumFreeDiskBytes);
        Assert.Equal(new[] { "retained" }, preferences.Read().SmallBatchMappings);
    });

    [Fact]
    public Task ControllerStopJoinsRealServiceAndRejectsStaleProgressOnRestart() => Sta.Run(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var profile = Profile();
        var source = Path.Combine(Path.GetDirectoryName(profile.StateDirectory)!, "source"); Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "keep.txt"), "original", ct);
        var id = await new ClientIdentityStore(profile.StateDirectory).GetOrCreateAsync();
        var store = new HyperionStateStore(Path.Combine(profile.StateDirectory, "hyperion.db")); await store.InitializeAsync(ct);
        await store.AddMappingAsync(new("source", id, source, true, DateTimeOffset.UtcNow), ct);
        new WindowsConnectionStore(profile.StateDirectory).Write(new(new("https://kernel.test"), new string('a', 43), new string('b', 43), "Assigned"));
        using var transport = new HeldTransport(); using var http = new HttpClient(transport);
        await using var controller = await DesktopSyncController.OpenAsync(profile, () => new(profile, http));
        var callbacks = new ConcurrentQueue<Action>(); controller.BindDispatcher(callbacks.Enqueue);
        var running = controller.StartAsync(false);
        await transport.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        Assert.True(controller.Active);
        var activeTray = TrayPresentation.Read(controller);
        Assert.Equal("Stop synchronization", activeTray.SyncLabel);
        Assert.Equal(TrayTone.Working, activeTray.Tone);
        Assert.True(activeTray.CanSync);
        await controller.StopAsync().WaitAsync(TimeSpan.FromSeconds(15), ct); await running;
        foreach (var callback in callbacks.ToArray()) callback();
        Assert.False(controller.Active); Assert.Equal(Outcome.Stopped, controller.Status);
        var stoppedTray = TrayPresentation.Read(controller);
        Assert.Equal("Synchronization stopped", stoppedTray.Title);
        Assert.Equal(TrayTone.Warning, stoppedTray.Tone);
        Assert.Equal("Sync now", stoppedTray.SyncLabel);
        Assert.True(transport.Cancelled); Assert.Equal(0, transport.Mutations);
        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(source, "keep.txt"), ct));
        controller.RecordFailure(new IOException("rejected " + new string('b', 43)));
        var failedTray = TrayPresentation.Read(controller);
        Assert.Equal(TrayTone.Error, failedTray.Tone);
        Assert.DoesNotContain(new string('b', 43), failedTray.Detail);
        await controller.SetEnabledAsync(false);
        var pausedTray = TrayPresentation.Read(controller);
        Assert.Equal("Synchronization paused", pausedTray.Title);
        Assert.False(pausedTray.CanSync);
    });

    private sealed class HeldTransport : HttpMessageHandler
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Cancelled;
        internal int Mutations;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method != HttpMethod.Get) Mutations++;
            Entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); return new(HttpStatusCode.OK); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { Cancelled = true; throw; }
        }
    }

    [Fact]
    public Task DamagedPreferencesRefuseAutomaticStartupWithoutResettingTheOriginal() => Sta.Run(async () =>
    {
        var profile = Profile(); Directory.CreateDirectory(profile.StateDirectory);
        var file = Path.Combine(profile.StateDirectory, "preferences.json");
        const string invalid = "{\"Theme\":\"future-policy\",\"SynchronizationEnabled\":false}";
        await File.WriteAllTextAsync(file, invalid);
        await Assert.ThrowsAsync<InvalidDataException>(() => DesktopSyncController.OpenAsync(profile));
        Assert.Equal(invalid, await File.ReadAllTextAsync(file));
    });

    [Fact]
    public Task ProtectedSettingIsOffByDefaultAndActualCheckboxPersistsWithoutChangingReserve() => Sta.Run(async () =>
    {
        var profile = Profile();
        var preferences = new WindowsPreferencesStore(profile.StateDirectory);
        preferences.Write(WindowsPreferences.Default with { MinimumFreeDiskBytes = 123456 });
        await using (var controller = await DesktopSyncController.OpenAsync(profile))
        {
            Assert.False(controller.State.ProtectedSynchronizationEnabled);
            using var window = new DesktopWindow(controller, withTray: false, startAutomatically: false);
            await ToggleProtectedAsync(window, controller, true);
            Assert.True(preferences.ReadForUpdate().ProtectedSynchronizationEnabled);
            Assert.Equal(123456, preferences.Read().MinimumFreeDiskBytes);
            await ToggleProtectedAsync(window, controller, false);
            Assert.False(preferences.ReadForUpdate().ProtectedSynchronizationEnabled);
            Assert.False(controller.ProtectedModePaused);
        }
        await using var reopened = await DesktopSyncController.OpenAsync(profile);
        Assert.False(reopened.State.ProtectedSynchronizationEnabled);
        Assert.Equal(123456, reopened.State.ProtectedMinimumFreeDiskBytes);
    });

    [Fact]
    public Task DisablingProtectedSettingJoinsWorkKeepsEnrollmentAndDoesNotRestartAnOrdinaryWriter() => Sta.Run(async () =>
    {
        var ct = TestContext.Current.CancellationToken; var profile = Profile();
        var source = Path.Combine(Path.GetDirectoryName(profile.StateDirectory)!, "source"); Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "keep.txt"), "original", ct);
        var guarded = Path.Combine(profile.StateDirectory, "guarded-sync"); Directory.CreateDirectory(guarded);
        var marker = Path.Combine(guarded, new string('a', 64) + ".json");
        const string evidence = "retained protected evidence"; await File.WriteAllTextAsync(marker, evidence, ct);
        var identity = await new ClientIdentityStore(profile.StateDirectory).GetOrCreateAsync();
        var store = new HyperionStateStore(Path.Combine(profile.StateDirectory, "hyperion.db")); await store.InitializeAsync(ct);
        await store.AddMappingAsync(new("source", identity, source, true, DateTimeOffset.UtcNow), ct);
        new WindowsConnectionStore(profile.StateDirectory).Write(new(new("https://kernel.test"), new string('a', 43), new string('b', 43), "Assigned"));
        using var transport = new HeldTransport(); using var http = new HttpClient(transport);
        await using var controller = await DesktopSyncController.OpenAsync(profile, () => new(profile, http));
        Assert.True(controller.State.ProtectedSynchronizationEnabled); // existing enrollment migration
        var running = controller.StartAsync(false); await transport.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        await controller.SetProtectedSynchronizationAsync(false).WaitAsync(TimeSpan.FromSeconds(15), ct); await running;
        Assert.True(transport.Cancelled); Assert.False(controller.Active); Assert.True(controller.ProtectedModePaused);
        Assert.False(new WindowsPreferencesStore(profile.StateDirectory).ReadForUpdate().ProtectedSynchronizationEnabled);
        Assert.Equal(evidence, await File.ReadAllTextAsync(marker, ct));
        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(source, "keep.txt"), ct));
        var tray = TrayPresentation.Read(controller); Assert.False(tray.CanSync); Assert.Contains("Protected", tray.Title);
        await controller.StartAsync(true); Assert.False(controller.Active); Assert.Contains("Protected mode", controller.Notice);
        Assert.Equal(0, transport.Mutations);
    });

    private static async Task ToggleProtectedAsync(DesktopWindow window, DesktopSyncController controller, bool desired)
    {
        window.Navigate(View.Settings);
        window.Surface.Measure(new Size(900, 675)); window.Surface.Arrange(new Rect(0, 0, 900, 675)); window.Surface.UpdateLayout();
        var control = FindProtected(window.Surface) ?? throw new InvalidOperationException("Protected setting control missing");
        Assert.Equal(controller.State.ProtectedSynchronizationEnabled, control.IsChecked);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Changed(bool _) { if (!controller.State.Configuring && controller.State.ProtectedSynchronizationEnabled == desired) done.TrySetResult(); }
        controller.Changed += Changed;
        try
        {
            control.IsChecked = desired;
            control.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await done.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }
        finally { controller.Changed -= Changed; }
    }

    private static System.Windows.Controls.CheckBox? FindProtected(DependencyObject node)
    {
        if (node is System.Windows.Controls.CheckBox check && System.Windows.Automation.AutomationProperties.GetAutomationId(check) == "ProtectedSynchronization") return check;
        foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
            if (FindProtected(child) is { } found) return found;
        return null;
    }

    [Fact]
    public Task ExternallyDamagedViewSettingsDoNotPreventSafeStopAndDispose() => Sta.Run(async () =>
    {
        var profile = Profile();
        await using var controller = await DesktopSyncController.OpenAsync(profile);
        using var window = new DesktopWindow(controller, withTray: false, startAutomatically: false);
        var file = Path.Combine(profile.StateDirectory, "desktop-view.json");
        const string invalid = "{damaged externally";
        await File.WriteAllTextAsync(file, invalid);
        Assert.False(window.Persist());
        Assert.Equal(Outcome.Failed, controller.Status);
        await controller.StopAsync();
        Assert.False(controller.Active);
        Assert.Equal(invalid, await File.ReadAllTextAsync(file));
    });

    [Fact]
    public Task InvalidViewStateIsRetainedAndNeverReplacedWithDemoState() => Sta.Run(async () =>
    {
        var profile = Profile(); Directory.CreateDirectory(profile.StateDirectory);
        var file = Path.Combine(profile.StateDirectory, "desktop-view.json");
        const string invalid = "{\"Schema\":\"unknown-future-version\"}";
        await File.WriteAllTextAsync(file, invalid);
        await Assert.ThrowsAsync<InvalidDataException>(() => DesktopSyncController.OpenAsync(profile));
        Assert.Equal(invalid, await File.ReadAllTextAsync(file));
    });

    private static WindowsProfileContext Profile() => new("desktop-test-" + Guid.NewGuid().ToString("N"),
        Path.Combine(Path.GetTempPath(), "neptune-desktop-tests-" + Guid.NewGuid().ToString("N"), "profile"), false);

    private static class Sta
    {
        private static readonly Task<Dispatcher> Ready = Start();
        private static Task<Dispatcher> Start()
        {
            var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));
                    ready.SetResult(app.Dispatcher); Dispatcher.Run();
                }
                catch (Exception error) { ready.TrySetException(error); }
            }) { IsBackground = true, Name = "Hyperion in-memory WPF tests" };
            thread.SetApartmentState(ApartmentState.STA); thread.Start(); return ready.Task;
        }
        internal static async Task Run(Func<Task> work) => await (await Ready).InvokeAsync(work).Task.Unwrap();
    }
}
