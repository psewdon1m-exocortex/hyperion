using System.Windows;
using System.Windows.Controls;
using Hyperion.Windows.Desktop;
using Xunit;

namespace Hyperion.Windows.Tests;

public sealed partial class DesktopTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task FirstIdleExitOrCloseCompletesWithoutReenteringClosing(bool settingsExit) => Sta.Run(async () =>
    {
        await using var controller = await DesktopSyncController.OpenAsync(Profile());
        controller.State.StayInTray = settingsExit;
        using var window = new DesktopWindow(controller, withTray: false, startAutomatically: false);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        try
        {
            Assert.False(controller.Active);
            if (settingsExit)
            {
                window.Navigate(View.Settings);
                var exitButton = Assert.Single(ClosingButtons(window.Surface), button => button.Content is "Exit");
                exitButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            else window.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.NotEqual(Outcome.Failed, controller.Status);
        }
        finally
        {
            // A failing old implementation sets closeReady before its recursive
            // Close throws. Retire only this unshown fixture after the assertion.
            if (!closed.Task.IsCompleted) window.Close();
        }
    });

    private static IEnumerable<Button> ClosingButtons(DependencyObject parent)
    {
        if (parent is Button button) yield return button;
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
            foreach (var nested in ClosingButtons(child)) yield return nested;
    }
}
