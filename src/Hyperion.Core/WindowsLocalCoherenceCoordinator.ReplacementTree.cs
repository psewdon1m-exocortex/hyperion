using System.Collections.Concurrent;

namespace Hyperion.Core;

public sealed partial class WindowsLocalCoherenceCoordinator
{
    // Only an explicit replacement can choose this path. Never load a saved
    // directory tree or promote a previously failed attempt. Both views come
    // from concurrent native handles inside this attempt's real USN interval.
    internal bool BufferReplacementScan { get; set; }
    private sealed record ObservedBranch(LocalNamespaceDirectory Directory, LocalNamespaceHandleProof Proof,
        List<LocalNamespaceEntry> Names, List<LocalDirectoryAlias> Aliases);

    private async Task<Dictionary<string, ObservedBranch>?> ReadReplacementTree(
        LocalNamespaceCandidate candidate, CancellationToken ct)
    {
        const long maxBytes = 1024L << 20;
        if (GC.GetGCMemoryInfo().TotalAvailableMemoryBytes - GC.GetTotalMemory(false) < 2 * maxBytes) return null;
        var branches = new Dictionary<string, ObservedBranch>(StringComparer.Ordinal);
        var queued = new HashSet<string>(StringComparer.Ordinal) { candidate.RootFileId128 };
        var next = new List<LocalNamespaceDirectory> { new(candidate.CandidateId, candidate.RootFileId128,
            "", RootProof.Handle.CreationTime, Guid.NewGuid().ToString("N")) };
        var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct };
        long bytes = 0;
        // If the cache cannot fit, discard it before making a single durable
        // parent claim. The ordinary streaming enumerator still owns the scan.
        int full = 0;
        bool Charge(long size)
        {
            if (Interlocked.Add(ref bytes, size) <= maxBytes) return true;
            Volatile.Write(ref full, 1);
            return false;
        }
        while (next.Count != 0)
        {
            var level = next;
            next = [];
            var finished = new ConcurrentQueue<ObservedBranch>();
            await Parallel.ForEachAsync(level, options, async (directory, token) =>
            {
                if (Volatile.Read(ref full) != 0 || !Charge(1024 + directory.RelativePath.Length * 2L)) return;
                await using var names = await OpenAnchorDirectoryAsync(directory, token);
                var branch = new ObservedBranch(directory, names.Proof, [], []);
                while (true)
                {
                    var page = await names.ReadPageAsync(token);
                    foreach (var item in page.Entries)
                    {
                        if (!Charge(320 + 2L * item.Name.Length)) return;
                        branch.Names.Add(item);
                    }
                    if (page.End) break;
                }
                await using var aliases = await _aliases.OpenAsync(directory, names.Proof, token);
                while (true)
                {
                    var page = await aliases.ReadPageAsync(token);
                    foreach (var alias in page.Entries)
                    {
                        if (!Charge(192 + 2L * alias.Name.Length)) return;
                        branch.Aliases.Add(alias);
                    }
                    if (page.End) break;
                }
                await aliases.ValidateUnchangedAsync(token);
                await names.ValidateUnchangedAsync(token);
                finished.Enqueue(branch);
            });
            if (Volatile.Read(ref full) != 0) return null;
            foreach (var branch in finished)
            {
                ct.ThrowIfCancellationRequested();
                branches.Add(branch.Directory.FileId128, branch);
                foreach (var item in branch.Names)
                {
                    if (!item.IsDirectory || item.Excluded) continue;
                    if (!queued.Add(item.FileId128)) throw new InvalidDataException("Duplicate native directory identity.");
                    var prefix = branch.Directory.RelativePath;
                    var relative = prefix.Length == 0 ? item.Name : prefix + "/" + item.Name;
                    if (relative.Length > 4096) throw new InvalidDataException("Invalid native path length.");
                    if (!Charge(224 + relative.Length * 2L)) return null;
                    next.Add(new(candidate.CandidateId, item.FileId128, relative, item.CreationTime, Guid.NewGuid().ToString("N")));
                }
            }
        }
        return branches;
    }

    private async Task PersistReplacementTree(LocalSourceJournalSession session, LocalNamespaceCandidate candidate,
        LocalCoherenceState coherence, Dictionary<string, ObservedBranch> branches, CancellationToken ct)
    {
        int count = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (++count % 64 == 0) await session.CaptureNextAsync(_journal, cancellationToken: ct);
            while (await session.RefillNamespaceFrontierAsync(candidate.CandidateId, ct) is not null) ct.ThrowIfCancellationRequested();
            var parent = await session.ClaimNamespaceDirectoryAsync(candidate.CandidateId, ct);
            if (parent is null) break;
            if (!branches.Remove(parent.FileId128, out var branch) ||
                parent.CreationTime != branch.Directory.CreationTime ||
                parent.RelativePath != branch.Directory.RelativePath || parent.CandidateId != branch.Directory.CandidateId)
                throw new InvalidDataException("Buffered directory differs from its durable native claim.");
            await session.RecordNamespaceHandleAsync(parent, branch.Proof, ct);
            await session.RecordCoherenceParentAsync(coherence.CoherenceId, parent, branch.Proof, ct);
            foreach (var page in branch.Names.Chunk(session.NamespaceStageCapacity))
                await session.StageNamespaceEntriesAsync(parent, page, ct);
            if (_observer is not null) await _observer(new(LocalCoherenceStage.Parent128Enumerated,candidate.CandidateId,parent.FileId128),ct);
            foreach (var page in branch.Aliases.Chunk(session.NamespaceStageCapacity))
                await session.StageCoherenceAliasesAsync(coherence.CoherenceId, parent, page, ct);
            if (_observer is not null) await _observer(new(LocalCoherenceStage.ParentAliasesEnumerated,candidate.CandidateId,parent.FileId128),ct);
            await session.CompleteCoherenceParentAsync(coherence.CoherenceId, parent, ct);
            await session.CompleteNamespaceDirectoryAsync(parent, ct);
        }
        if (branches.Count != 0) throw new InvalidDataException("Unclaimed native directories remain.");
    }
}
