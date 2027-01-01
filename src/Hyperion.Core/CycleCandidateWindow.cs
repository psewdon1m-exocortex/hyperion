namespace Hyperion.Core;

// A disposable ordering hint, never a second queue of operations or file bytes.
// Drain each bounded page, including partial groups and large files, before refilling.
internal sealed class CycleCandidateWindow
{
    internal const int Limit = 8192;
    internal readonly record struct Hint(string Node, string Parent, bool Directory, long Size);
    private readonly Queue<string> _files = new(), _directories = new();
    public int Count => _files.Count + _directories.Count;

    internal void Fill(IReadOnlyList<Hint> page)
    {
        if (Count != 0 || page.Count > Limit) throw new InvalidOperationException("Invalid candidate window.");
        foreach (var item in page)
            if (item.Directory) _directories.Enqueue(item.Node);

        // Keep consecutive full batches in one parent so both network slots
        // can run together. Do not mix in empty-file or large-file transports.
        var files = page.Where(i => !i.Directory);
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
        foreach (var item in files.Where(i => i.Size == 0)) _files.Enqueue(item.Node);
        foreach (var item in files.Where(i => i.Size is < 0 or > SmallFileBatchPlan.MaximumFileBytes)) _files.Enqueue(item.Node);
    }

    internal string Take(bool preferFiles) =>
        (_directories.Count == 0 || preferFiles && _files.Count > 0 ? _files : _directories).Dequeue();
}
