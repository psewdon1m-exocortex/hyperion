using Microsoft.Data.Sqlite;

namespace Hyperion.Core;

public sealed partial class HyperionStateStore
{
    internal async Task<LocalCoherenceRetirement> RetireReadOnlyAppliedInbox(string root, string owner, string id,
        LocalJournalAdmission admission, CancellationToken ct)
    {
        await using (var c = await OpenCoherenceAsync(ct))
        {
            using var t = c.BeginTransaction(deferred: true);
            var source = await ReadLocalStateAsync(c, t, root, owner, ct);
            await RequirePureReadOnlyHintConsumer(c, t, source, ct);
            await ReaderExternalFormat(c, t, false, ct);
            await ReaderRetentionFormatAsync(c, t, false, ct);
            var row = await RequireCoherenceAsync(c, t, root, owner, id, false, ct);
            var ns = await ReadNamespaceAsync(c, t, row.State.CandidateId, ct);
            if (ns.State.Status != LocalNamespaceStatus.EnumerationComplete) return new(0, 0, false, 0);
        }
        // The existing primitive validates every exact original disposition
        // and keeps the identical UNKNOWN payload/hash in coherence storage.
        // This removes only applied duplicate inbox bytes, not uncertainty,
        // dirty nodes, checkpoints, or the raw evidence needed by the witness.
        // Unapplied consumers and all existing retirement pins still refuse.
        return await RetireCoherenceInboxAsync(root, owner, id, admission, ct, true);
    }
}

public sealed partial class LocalSourceJournalSession
{
    internal Task<LocalCoherenceRetirement> RetireReadOnlyAppliedInboxBatchAsync(string id, CancellationToken ct)
        => SerialAsync(() => _store.RetireReadOnlyAppliedInbox(_root, _owner, id, _admission, ct), ct);
}
