namespace Hyperion.Windows;

/// <summary>Stage 2 may migrate only after all bridge readers have released
/// this user-scoped lease. Any durable migration marker refuses old access.</summary>
internal static class WindowsHyperionMigrationFence
{
    internal const string MarkerName = ".hyperion-migration.json";
    internal const string LockName = ".hyperion-migration.lock";
    private static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Neptune");
    internal static FileStream EnterLegacyAccess() => EnterLegacyAccessAt(Root);
    internal static FileStream EnterCurrentAccess() => WindowsProfileMigration.EnterCanonicalAccessAt(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    internal static void RequireUnmigratedAt(string root)
    {
        var marker = Path.Combine(Path.GetFullPath(root), "profiles", MarkerName);
        // File.Exists hides access/IO failures. Only actual absence can permit
        // legacy access; even an empty, unknown or directory marker fences it.
        try { _ = File.GetAttributes(marker); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }
        throw new InvalidOperationException("Hyperion migration has claimed these profiles. Old Neptune access is blocked; use Hyperion recovery and do not remove the migration marker.");
    }

    internal static FileStream EnterLegacyAccessAt(string root)
    {
        root = Path.GetFullPath(root);
        RequireUnmigratedAt(root);
        WindowsGuardedCapabilities.RequirePlainAncestors(root);
        // Coordination lives outside profiles: read-only update health must
        // not create a profile directory or mutate an absent profile baseline.
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, LockName);
        WindowsGuardedCapabilities.RequirePlainAncestors(path);
        var lease = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Read, FileShare.Read);
        try
        {
            WindowsGuardedCapabilities.RequirePlainAncestors(path);
            RequireUnmigratedAt(root);
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }
}
