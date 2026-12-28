namespace Hyperion.Windows;

// Partial work never authorizes mirror cleanup. Only the completed audit's
// whole namespace can enter the existing, revalidated deletion-grace path.
internal sealed record WindowsSyncSelection(string MappingId, string PolicyHash, WindowsLocalSnapshot Snapshot,
    bool CompleteAudit, Func<string, Task>? Confirmed = null, Func<bool>? YieldToChanges = null,
    Func<CancellationToken, Task<IAsyncDisposable>>? EnterMirrorMutation = null);
