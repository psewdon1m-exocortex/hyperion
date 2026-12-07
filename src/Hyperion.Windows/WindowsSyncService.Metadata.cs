using System.Security.Cryptography;
using Hyperion.Core;

namespace Hyperion.Windows;

public sealed partial class WindowsSyncService
{
    private sealed record LegacyFileObservation(long Size, DateTimeOffset ModifiedAt, string Sha256);
    private sealed record LegacyHashAttempt(LegacyFileObservation? Observation, Exception? Error);

    private long _legacyContentReads, _legacyContentBytes;
    internal (long Files, long Bytes) LegacyContentReads => (Interlocked.Read(ref _legacyContentReads), Interlocked.Read(ref _legacyContentBytes));

    private async Task<LegacyFileObservation> ReadLegacyFileAsync(string file, CancellationToken ct)
    {
        Interlocked.Increment(ref _legacyContentReads);
        using var ancestry = SourceDirectoryLease.HoldForFile(file);
        var info = new FileInfo(file);
        var size = info.Length;
        var modifiedAt = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
        await using var source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        SourceDirectoryLease.RequireFilePath(source, file);
        var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(source, ct));
        Interlocked.Add(ref _legacyContentBytes, size);
        var after = new FileInfo(file);
        if (after.Length != size || after.LastWriteTimeUtc != modifiedAt.UtcDateTime) throw new SourceChangedDuringReadException();
        return new(size, modifiedAt, hash);
    }

    private async Task<Dictionary<string, LegacyHashAttempt>> ReadLegacyHashBatchAsync(WindowsLocalEntry[] entries,
        IProgress<string>? progress, string mappingName, CancellationToken ct)
    {
        var result = new Dictionary<string, LegacyHashAttempt>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            WindowsSyncProgressReporter.Sample(progress,$"{mappingName} · hashing {entry.RelativePath}");
            try { result.Add(entry.RelativePath, new(await ReadLegacyFileAsync(entry.FullPath, ct), null)); }
            catch (Exception error) when (error is not OperationCanceledException) { result.Add(entry.RelativePath, new(null, error)); }
        }
        return result;
    }

    private static async Task PrepareLegacyDirectoriesAsync(WebDavSyncClient client, WindowsSyncMetadataClient metadata,
        WindowsSyncMetadataCapability? capability, PreparedConnection prepared, string mappingName, Uri mappingRoot,
        IReadOnlySet<string> directories, CancellationToken ct)
    {
        foreach (var batch in new[] { "" }.Concat(directories.OrderBy(value => value.Count(c => c == '/'))).Chunk(capability?.MaximumItems ?? 500))
        {
            var paths = batch.Select(relative => relative.Length == 0 ? mappingName : mappingName + "/" + relative).ToArray();
            var supported = paths.Where(WindowsSyncMetadataClient.CanResolve).ToArray();
            var observed = capability is null || supported.Length == 0 ? null : await metadata.ResolveAsync(capability, prepared.SaturnToken, supported, ct);
            for (var index = 0; index < batch.Length; index++)
            {
                var root = batch[index].Length == 0 ? prepared.NamespaceRoot : mappingRoot;
                var relative = batch[index].Length == 0 ? mappingName : batch[index];
                if (observed?.GetValueOrDefault(paths[index]) is { Directory: true }) client.ObserveExistingDirectory(root, prepared.SaturnToken, relative);
                else await client.EnsureDirectoryAsync(root, prepared.SaturnToken, relative, ct);
            }
        }
    }
}
