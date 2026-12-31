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
        foreach (var group in groups)
            foreach (var item in group) _files.Enqueue(item.Node);
        foreach (var item in files.Where(i => i.Size == 0)) _files.Enqueue(item.Node);
        foreach (var item in files.Where(i => i.Size is < 0 or > SmallFileBatchPlan.MaximumFileBytes)) _files.Enqueue(item.Node);
    }

    internal string Take(bool preferFiles) =>
        (_directories.Count == 0 || preferFiles && _files.Count > 0 ? _files : _directories).Dequeue();
}
