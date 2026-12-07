namespace Hyperion.Windows;

internal sealed record WindowsLocalEntry(string FullPath, string RelativePath, bool IsDirectory);

internal sealed record WindowsLocalSnapshot(WindowsLocalEntry[] Entries, string[] AccessDeniedPaths)
{
    internal bool WasUnstable { get; init; }
    internal bool CanReconcileRemote => !WasUnstable && AccessDeniedPaths.Length == 0;

    internal static WindowsLocalSnapshot Read(string root, CancellationToken cancellationToken, Hyperion.Core.MappingSyncPolicy? policy = null, int maximumEntries = int.MaxValue)
    {
        var entries = new List<WindowsLocalEntry>();
        var denied = new List<string>();
        var pending = new Stack<string>();
        pending.Push(root);
        var observed = 0;
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            try
            {
            foreach (var child in Directory.EnumerateFileSystemEntries(directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++observed > maximumEntries) throw new IOException("Source inventory exceeds its bounded scan capacity.");
                var relative = Path.GetRelativePath(root, child).Replace('\\', '/');
                if (policy?.Excludes(relative) == true) continue;
                FileAttributes attributes;
                try { attributes = File.GetAttributes(child); }
                catch (UnauthorizedAccessException)
                {
                    denied.Add(child);
                    continue;
                }
                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                var isDirectory = (attributes & FileAttributes.Directory) != 0;
                entries.Add(new WindowsLocalEntry(child, relative, isDirectory));
                if (isDirectory) pending.Push(child);
            }
            }
            catch (UnauthorizedAccessException)
            {
                // A lazy enumerator can fail after yielding accessible siblings.
                // Such a scan never authorizes absence or remote cleanup.
                denied.Add(directory);
            }
        }
        return new WindowsLocalSnapshot(entries.ToArray(), denied.ToArray());
    }
}
