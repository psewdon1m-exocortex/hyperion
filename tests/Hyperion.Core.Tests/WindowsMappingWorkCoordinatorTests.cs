using Hyperion.Windows;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed class WindowsMappingWorkCoordinatorTests
{
    [Fact]
    public async Task RemoveWaitsForAdmittedWorkBeforeChangingStateAndKeepsNeighborRunning()
    {
        var coordinator = new WindowsMappingWorkCoordinator();
        using var neighbor = coordinator.TryEnter("neighbor", TestContext.Current.CancellationToken)!;
        var work = coordinator.TryEnter("removed", TestContext.Current.CancellationToken)!;
        var mutated = false;
        var cancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = work.Token.Register(() => cancellation.TrySetResult());
        var remove = coordinator.ReconfigureAsync("removed", false, _ => { mutated = true; return Task.CompletedTask; }, TestContext.Current.CancellationToken);
        // CancelAsync can propagate a linked token on a worker thread. Observe
        // that boundary explicitly rather than depending on its scheduling.
        await cancellation.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.True(work.Token.IsCancellationRequested);
        Assert.False(work.IsCurrent);
        Assert.Null(coordinator.TryEnter("removed", TestContext.Current.CancellationToken));
        Assert.False(mutated);
        Assert.False(remove.IsCompleted);
        Assert.True(neighbor.IsCurrent);
        Assert.False(neighbor.Token.IsCancellationRequested);
        work.Dispose();
        await remove;
        Assert.True(mutated);
        Assert.Null(coordinator.TryEnter("removed", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReenableDoesNotReadmitUntilMutationCommittedAndOldGenerationStayedRetired()
    {
        var coordinator = new WindowsMappingWorkCoordinator();
        var old = coordinator.TryEnter("folder", TestContext.Current.CancellationToken)!;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var change = coordinator.ReconfigureAsync("folder", true, async ct => { started.SetResult(); await commit.Task.WaitAsync(ct); }, TestContext.Current.CancellationToken);
        old.Dispose();
        await started.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Null(coordinator.TryEnter("folder", TestContext.Current.CancellationToken));
        commit.SetResult();
        await change;
        using var current = coordinator.TryEnter("folder", TestContext.Current.CancellationToken)!;
        Assert.True(current.IsCurrent);
        Assert.False(current.Token.IsCancellationRequested);
        Assert.False(old.IsCurrent);
    }

    [Fact]
    public async Task FailedStateMutationKeepsAdmissionClosedAndExplicitRetryCanResume()
    {
        var coordinator = new WindowsMappingWorkCoordinator();
        await Assert.ThrowsAsync<IOException>(() => coordinator.ReconfigureAsync("folder", true,
            _ => throw new IOException("durable commit failed"), TestContext.Current.CancellationToken));
        Assert.Null(coordinator.TryEnter("folder", TestContext.Current.CancellationToken));
        await coordinator.ReconfigureAsync("folder", true, _ => Task.CompletedTask, TestContext.Current.CancellationToken);
        using var work = coordinator.TryEnter("folder", TestContext.Current.CancellationToken)!;
        Assert.True(work.IsCurrent);
    }
}
