using System.Security.Cryptography;
using System.Text.Json;

namespace Hyperion.Windows;

/// <summary>One user, one atomic directory handoff. Originals and an independently
/// verified backup remain intact; a permanent bridge marker fences legacy writers.</summary>
internal static class WindowsProfileMigration
{
    internal sealed record Entry(string Path, long Bytes, string Sha256);
    internal sealed record Inventory(string[] Directories, Entry[] Files);
    internal sealed record Journal(string Schema, string Id, string Source, string Target, string Phase, Inventory Inventory);
    private const string Schema = "exocortex.hyperion.profile-layout-migration.v1";

    internal static string CanonicalRoot(string local) => WindowsProfileLocation.RootAt(Path.GetFullPath(local),"Hyperion");
    private static string LegacyRoot(string local)=>WindowsProfileLocation.RootAt(Path.GetFullPath(local),"Neptune");
    private static string Control(string local) => WindowsProfileLocation.ControlAt(Path.GetFullPath(local));
    private static string Marker(string source) => Path.Combine(source, "profiles", WindowsHyperionMigrationFence.MarkerName);
    private static string AccessPath(string local) => WindowsProfileLocation.AccessAt(Path.GetFullPath(local));
    private static void Plain(string path) => WindowsGuardedCapabilities.RequirePlainAncestors(path);
    private static string Hash(string file)
    {
        Plain(file);
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }
    private static void Save(string path, object value) => WindowsProfileCommands.WriteJsonAsync(path, value).GetAwaiter().GetResult();

    internal static string TargetRelative(string relative)
    {
        var parts = relative.Split('/');
        if (parts.Length == 3 && parts[0] == "profiles" &&
            (parts[2] == "neptune.db" || parts[2].StartsWith("neptune.db-", StringComparison.Ordinal) || parts[2].StartsWith("neptune.db.", StringComparison.Ordinal)))
            parts[2] = "hyperion.db" + parts[2]["neptune.db".Length..];
        return string.Join('/', parts);
    }

    private static bool Excluded(string relative) => relative == WindowsHyperionMigrationFence.LockName || relative == "profiles/" + WindowsHyperionMigrationFence.MarkerName;
    private static Inventory Snapshot(string root)
    {
        Plain(root);
        var directories = new List<string>(); var files = new List<Entry>();
        var pending = new Stack<string>(); pending.Push(root); var count = 0;long metadataBytes=0;
        while (pending.Count > 0)
        {
            var current = pending.Pop(); Plain(current);
            foreach (var path in Directory.EnumerateFileSystemEntries(current))
            {
                Plain(path);
                var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                if (Excluded(relative)) continue;
                if (++count > 100_000) throw new InvalidDataException("Profile migration inventory exceeds its bound.");
                metadataBytes+=System.Text.Encoding.UTF8.GetByteCount(relative)+128;
                if(metadataBytes>24*1024*1024)throw new InvalidDataException("Profile migration metadata exceeds its memory/journal bound.");
                if (Directory.Exists(path)) { directories.Add(relative); pending.Push(path); }
                else { var info = new FileInfo(path); files.Add(new(relative, info.Length, Hash(path))); }
            }
        }
        return new(directories.Order(StringComparer.Ordinal).ToArray(), files.OrderBy(x => x.Path, StringComparer.Ordinal).ToArray());
    }
    private static void RequireInventory(Inventory expected, string root, bool renamed)
    {
        var actual = Snapshot(root);
        var directories = expected.Directories.Select(x => renamed ? TargetRelative(x) : x).Order(StringComparer.Ordinal).ToArray();
        var files = expected.Files.Select(x => x with { Path = renamed ? TargetRelative(x.Path) : x.Path }).OrderBy(x => x.Path, StringComparer.Ordinal).ToArray();
        if (!actual.Directories.SequenceEqual(directories) || !actual.Files.SequenceEqual(files))
            throw new InvalidDataException("Profile originals, backup or staged copy changed; all copies retained, automatic activation refused.");
    }

    private static void Copy(Inventory inventory, string source, string target, string id, bool renamed)
    {
        Plain(source); Plain(target); Directory.CreateDirectory(target);
        foreach (var directory in inventory.Directories)
        { var output = Path.Combine(target, renamed ? TargetRelative(directory) : directory); Plain(output); Directory.CreateDirectory(output); }
        foreach (var entry in inventory.Files)
        {
            var input = Path.Combine(source, entry.Path);
            var output = Path.Combine(target, renamed ? TargetRelative(entry.Path) : entry.Path);
            Plain(input); Plain(output);
            if (File.Exists(output))
            {
                if (new FileInfo(output).Length != entry.Bytes || Hash(output) != entry.Sha256)
                    throw new InvalidDataException("A retained migration destination differs; it will not be overwritten.");
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            var partial = output + "." + id + ".migration-partial"; Plain(partial);
            // Only this journal-owned temporary file may be retried/truncated.
            using (var reader = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var writer = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None))
            { reader.CopyTo(writer); writer.Flush(true); }
            if (new FileInfo(partial).Length != entry.Bytes || Hash(partial) != entry.Sha256)
                throw new InvalidDataException("Profile migration copy failed digest verification.");
            File.Move(partial, output, false);
        }
        RequireInventory(inventory, target, renamed);
    }

    private static Journal? ReadJournal(string local)
    {
        var path = Path.Combine(Control(local), "journal.json"); Plain(path);
        if (!File.Exists(path)) return null;
        if (new FileInfo(path).Length > 32 * 1024 * 1024) throw new InvalidDataException("Migration journal exceeds bound.");
        var journal = JsonSerializer.Deserialize<Journal>(File.ReadAllText(path)) ?? throw new InvalidDataException("Invalid migration journal.");
        if (journal.Schema != Schema || !Guid.TryParseExact(journal.Id, "N", out _) ||
            journal.Phase is not ("prepared" or "fenced" or "backed-up" or "staged" or "committed"))
            throw new InvalidDataException("Unrecognized migration ownership or phase.");
        var source=LegacyRoot(local);var target=CanonicalRoot(local);
        if(journal.Source!=source||journal.Target!=target)
        {
            if(!WindowsProfileLocation.QualifiedCommittedAlias(local,journal.Source,journal.Target,journal.Phase))
                throw new InvalidDataException("Unrecognized migration ownership or phase.");
            // Preserve the durable journal byte-for-byte. A verified directory
            // alias only changes how its committed paths are opened for reads.
            journal=journal with{Source=source,Target=target};
        }
        foreach (var pathPart in journal.Inventory.Directories.Concat(journal.Inventory.Files.Select(x => x.Path)))
            if (Path.IsPathRooted(pathPart) || pathPart.Split('/', '\\').Any(x => x is "" or "." or "..") || pathPart.Contains(':'))
                throw new InvalidDataException("Unsafe migration inventory path.");
        return journal;
    }
    private static void RequireMarker(Journal journal)
    {
        var path = Marker(journal.Source); Plain(path);
        if (!File.Exists(path) || new FileInfo(path).Length > 4096) throw new InvalidDataException("The permanent legacy-writer fence is missing or invalid.");
        using var value = JsonDocument.Parse(File.ReadAllText(path));
        if (value.RootElement.GetProperty("schema").GetString() != Schema || value.RootElement.GetProperty("transaction").GetString() != journal.Id)
            throw new InvalidDataException("Legacy migration marker belongs to a different operation.");
    }

    internal static async Task EnsureAtAsync(string local, Func<string, Task> validateReadOnly, Action<string>? checkpoint = null)
    {
        local = Path.GetFullPath(local); Plain(local); Directory.CreateDirectory(local);
        var original = LegacyRoot(local); var target = CanonicalRoot(local);
        var journal = ReadJournal(local);
        if (journal?.Phase == "committed")
        {
            RequireMarker(journal);RequireCommittedProfilePresence(journal);
            // A deliberately restarted pre-bridge executable cannot understand
            // the marker. Never silently ignore later writes in its retained tree.
            RequireInventory(journal.Inventory,original,false);
            return;
        }
        Plain(AccessPath(local));
        using var canonicalGate = new FileStream(AccessPath(local), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (journal is null && !Directory.Exists(Path.Combine(original, "profiles")))
        { Plain(target); Directory.CreateDirectory(target); return; }
        Plain(original); Directory.CreateDirectory(original);
        var legacyLease = Path.Combine(original, WindowsHyperionMigrationFence.LockName); Plain(legacyLease);
        using var legacyGate = new FileStream(legacyLease, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (journal is null)
        {
            if (Directory.Exists(target) || File.Exists(target)) throw new IOException("Both Hyperion and legacy profiles exist without a qualified migration journal; no automatic merge.");
            WindowsHyperionMigrationFence.RequireUnmigratedAt(original);
            journal = new(Schema, Guid.NewGuid().ToString("N"), original, target, "prepared", Snapshot(original));
            if(JsonSerializer.SerializeToUtf8Bytes(journal).Length>31*1024*1024)
                throw new InvalidDataException("Profile inventory cannot fit a resumable migration journal.");
            RequirePhysicalCapacity(journal.Inventory,target);
            Directory.CreateDirectory(Control(local)); Save(Path.Combine(Control(local), "journal.json"), journal); checkpoint?.Invoke("prepared");
        }
        var journalPath = Path.Combine(Control(local), "journal.json");
        var work = Path.Combine(Control(local), journal.Id); Plain(work); Directory.CreateDirectory(work);
        var backup = Path.Combine(work, "legacy-backup"); var staged = Path.Combine(work, "canonical-staged");
        if (journal.Phase == "prepared")
        {
            RequireInventory(journal.Inventory, original, false);
            var marker = Marker(original); Plain(marker);
            if (File.Exists(marker) || Directory.Exists(marker)) RequireMarker(journal);
            else Save(marker, new { schema = Schema, transaction = journal.Id, target = "Hyperion", original_profiles_retained = true });
            journal = journal with { Phase = "fenced" }; Save(journalPath, journal); checkpoint?.Invoke("fenced");
        }
        RequireMarker(journal); RequireInventory(journal.Inventory, original, false);
        if (journal.Phase == "fenced")
        {
            Copy(journal.Inventory, original, backup, journal.Id, false);
            journal = journal with { Phase = "backed-up" }; Save(journalPath, journal); checkpoint?.Invoke("backed-up");
        }
        RequireInventory(journal.Inventory, backup, false);
        if (journal.Phase == "backed-up")
        {
            Copy(journal.Inventory, backup, staged, journal.Id, true);
            // SQLite readonly access may change derived SHM/empty WAL files.
            // Probe a separately verified disposable clone, never the retained
            // originals, immutable backup or to-be-activated staged tree.
            var health = Path.Combine(work, "readonly-health-" + Guid.NewGuid().ToString("N"));
            Copy(journal.Inventory, backup, health, journal.Id, true);
            await validateReadOnly(health);
            RequireInventory(journal.Inventory, staged, true);
            journal = journal with { Phase = "staged" }; Save(journalPath, journal); checkpoint?.Invoke("staged");
        }
        if (journal.Phase == "staged")
        {
            if (Directory.Exists(target))
            {
                if (Directory.Exists(staged)) throw new IOException("Ambiguous staged and active profile trees; retained without overwrite.");
                RequireInventory(journal.Inventory, target, true); // crash after atomic move, before receipt
            }
            else { RequireInventory(journal.Inventory, staged, true); Directory.Move(staged, target); checkpoint?.Invoke("directory-moved"); }
            journal = journal with { Phase = "committed" }; Save(journalPath, journal); checkpoint?.Invoke("committed");
        }
    }

    internal static FileStream EnterCanonicalAccessAt(string local)
    {
        var journal = ReadJournal(local);
        if(journal is null&&Directory.Exists(Path.Combine(LegacyRoot(local),"profiles")))
            throw new IOException("Legacy profiles require the qualified migration before canonical profile access.");
        if (journal is not null) { if (journal.Phase != "committed") throw new IOException("Profile migration is incomplete; resume before opening a writer."); RequireMarker(journal); RequireCommittedProfilePresence(journal); }
        var path = AccessPath(local); Plain(path);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.Read, FileShare.Read);
    }

    internal static string? CommittedMigrationIdAt(string local)
    {
        var journal=ReadJournal(local);
        if(journal is null)return null;
        if(journal.Phase!="committed")throw new IOException("Migration has not committed.");
        RequireMarker(journal);return journal.Id;
    }

    private static void RequireCommittedProfilePresence(Journal journal)
    {
        Plain(journal.Target);
        if(!Directory.Exists(journal.Target))throw new IOException("Committed profiles are missing; use retained migration recovery.");
        foreach(var entry in journal.Inventory.Files)
        {
            var parts=entry.Path.Split('/');
            if(parts.Length!=3||parts[0]!="profiles"||parts[2]!="neptune.db")continue;
            var path=Path.Combine(journal.Target,TargetRelative(entry.Path));Plain(path);
            if(!File.Exists(path))throw new IOException("A migrated profile database is missing; empty replacement is blocked. Use retained migration recovery.");
        }
    }

    internal static void RequireLegacyCopyCapacityAt(string local)
    {
        var original=LegacyRoot(local);
        if(Directory.Exists(original))RequirePhysicalCapacity(Snapshot(original),CanonicalRoot(local));
    }
    private static void RequirePhysicalCapacity(Inventory inventory,string target)
    {
        var data=inventory.Files.Aggregate(0L,(sum,file)=>checked(sum+file.Bytes));
        var needed=checked(data*3+((long)inventory.Files.Length+inventory.Directories.Length)*3*4096+128L*1024*1024);
        var drive=new DriveInfo(Path.GetPathRoot(Path.GetFullPath(target))!);
        if(drive.AvailableFreeSpace<needed)throw new IOException("Not enough physical space for verified profile backup, staged relocation and readonly health copy; profiles were not activated.");
    }
}
