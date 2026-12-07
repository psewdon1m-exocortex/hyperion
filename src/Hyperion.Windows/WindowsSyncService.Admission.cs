namespace Hyperion.Windows;

public sealed partial class WindowsSyncService
{
    private readonly SemaphoreSlim _selectedCapacity = new(2, 2);
    private readonly object _selectedLock = new();
    private int _selectedActive;
    private TaskCompletionSource? _selectedDrained;
    // Call while holding _syncGate. Releasing that gate admits a second
    // bounded data lane; profile-wide mutations retain it and join both lanes.
    private void EnterSelectedData()
    {
        lock (_selectedLock)
            if (_selectedActive++ == 0) _selectedDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private void LeaveSelectedData()
    {
        lock (_selectedLock)
            if (--_selectedActive == 0) _selectedDrained!.TrySetResult();
    }
    private bool SelectedDataActive { get { lock (_selectedLock) return _selectedActive != 0; } }
    private Task JoinSelectedDataAsync(CancellationToken ct = default)
    {
        lock (_selectedLock) return _selectedActive == 0 ? Task.CompletedTask : _selectedDrained!.Task.WaitAsync(ct);
    }
}
