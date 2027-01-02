namespace Hyperion.Core;

// A disposable ordering hint, never a second queue of operations or file bytes.
// Drain each bounded page, including partial groups and large files, before refilling.
internal sealed class CycleCandidateWindow
{
    internal const int Limit = 8192;
    internal readonly record struct Hint(string Node, string Parent, bool Directory, long Size, bool RemoteName = false);
    private readonly Queue<string> _files = new(), _directories = new(), _tail = new();
    private int _initialCount, _issuedParents;
    private bool _refreshed;
    public int Count => _files.Count + _directories.Count + _tail.Count;

    // A short first page can see only root files until the directory receipts
    // arrive. Revisit the indexed frontier once before serial transfers take
    // over the entire queue. Never starve an original hint with repeated fills.
    internal bool CanRefresh => !_refreshed && _initialCount - Count >= 80 &&
        _issuedParents >= SmallFileBatchScheduler.BulkItems && _files.Count == 0 &&
        Count >= SmallFileBatchScheduler.BulkItems;

    internal void Refresh(IReadOnlyList<Hint> page)
    {
        if (!CanRefresh || page.Count > Limit) throw new InvalidOperationException("Invalid candidate refresh.");
        _refreshed = true;
        var queued = new HashSet<string>(_tail, StringComparer.Ordinal);
        queued.UnionWith(_directories);
        var opened = page.Where(i => !i.Directory && !i.RemoteName &&
            i.Size is > 0 and <= SmallFileBatchPlan.MaximumFileBytes && queued.Add(i.Node))
            .Take(Math.Min(Limit - Count, 2048)).ToArray();
        EnqueueSmallFiles(opened);
    }

    // With 48 workers, reserving 32 for directories leaves only one 16-file
    // job. Keep a single directory job and room for two upload jobs. A second
    // pair can fill the senders while local adoptions or cleanup finish.
    internal static (bool Files, int Next) Lane(int offset, bool seeded)
    {
        const int width = SmallFileBatchScheduler.BulkItems;
        int period = (seeded ? 5 : 2) * width;
        offset %= period;
        return (offset >= width, (offset + 1) % period);
    }

    internal void Fill(IReadOnlyList<Hint> page)
    {
        if (Count != 0 || page.Count > Limit) throw new InvalidOperationException("Invalid candidate window.");
        _initialCount = page.Count;
        _issuedParents = 0;
        _refreshed = false;
        foreach (var item in page.Where(i => i.Directory).OrderByDescending(i => i.RemoteName))
            _directories.Enqueue(item.Node);

        // Keep consecutive full batches in one parent so both network slots
        // can run together. Do not mix in empty-file or large-file transports.
        var files = page.Where(i => !i.Directory && !i.RemoteName);
        EnqueueSmallFiles(files);
        foreach (var item in files.Where(i => i.Size == 0)) _tail.Enqueue(item.Node);
        foreach (var item in files.Where(i => i.Size is < 0 or > SmallFileBatchPlan.MaximumFileBytes)) _tail.Enqueue(item.Node);
        // The claim still verifies generation, baseline, policy and content.
        foreach (var item in page.Where(i => !i.Directory && i.RemoteName)) _tail.Enqueue(item.Node);
    }

    private void EnqueueSmallFiles(IEnumerable<Hint> files)
    {
        var groups = files.Where(i => i.Size is > 0 and <= SmallFileBatchPlan.MaximumFileBytes)
            .GroupBy(i => i.Parent, StringComparer.Ordinal).OrderByDescending(g => g.Count());
        // A short remainder at the end of one parent would offset every
        // subsequent 16-item job. Drain whole groups first, then all tails
        // in this same bounded page. These are hints, never network plans.
        const int width = SmallFileBatchScheduler.BulkItems;
        var tails = new Queue<IEnumerable<Hint>>?[width];
        foreach (var group in groups)
        {
            int remainder = group.Count() % width;
            int full = group.Count() - remainder;
            foreach (var item in group.Take(full)) _files.Enqueue(item.Node);
            if (remainder > 0) (tails[remainder] ??= new()).Enqueue(group.Skip(full));
        }
        // Best fit in the next age group, oldest first within a size.
        // A group still has to be split into one transport per parent.
        int room = width;
        while (true)
        {
            int n = Math.Min(room, width - 1);
            while (n > 0 && tails[n] is not { Count: > 0 }) n--;
            if (n == 0)
            {
                // All remaining tails cross this boundary. Carry the smallest
                // overflow forward rather than deferring any work to a new page.
                n = room + 1;
                while (n < width && tails[n] is not { Count: > 0 }) n++;
                if (n >= width) break;
            }
            foreach (var item in tails[n]!.Dequeue()) _files.Enqueue(item.Node);
            room -= n;
            if (room <= 0) room += width;
        }
    }

    internal string Take(bool preferFiles)
    {
        if (_directories.Count == 0 || preferFiles && (_files.Count > 0 || _tail.Count > 0))
            return (_files.Count > 0 ? _files : _tail).Dequeue();
        _issuedParents++;
        return _directories.Dequeue();
    }
}
