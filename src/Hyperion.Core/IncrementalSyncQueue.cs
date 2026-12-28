using Microsoft.Data.Sqlite;

namespace Hyperion.Core;

public sealed record IncrementalPathWork(string MappingId, long Generation, string Path, long Revision, bool Audit);
public sealed record IncrementalRootWork(string MappingId, long Generation, bool Enabled, bool AuditRequired,
    bool AuditBuilding, long AuditEpoch, long AuditDueMilliseconds, long Pending, string? BlockReason = null);

// A single dispatcher owns the OS lock for its entire lifetime. There is no
// age/PID based lease takeover. Peek + exact revision acknowledgement makes a
// crash replayable and prevents an old completion swallowing a newer event.
// This database is scheduling evidence, never a remote receipt or byte seal.
public sealed class IncrementalSyncQueue : IAsyncDisposable
{
    private readonly SqliteConnection _db;
    private readonly FileStream _owner;
    private readonly SemaphoreSlim _serial = new(1, 1);
    private readonly TimeProvider _clock;
    private bool _disposed;
    private Dictionary<string, int> _delays = new(StringComparer.Ordinal);
    public const int MaximumPaths = 1_000_000;
    public const long MaximumPathBytes = 256L * 1024 * 1024;
    private IncrementalSyncQueue(SqliteConnection db, FileStream owner, TimeProvider clock) => (_db, _owner, _clock) = (db, owner, clock);

    public static async Task<IncrementalSyncQueue> OpenAsync(string path, TimeProvider? clock = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var owner = new FileStream(path + ".owner", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = HyperionStateStore.NativeDatabasePath(path),
            Cache = SqliteCacheMode.Private, Pooling = false, DefaultTimeout = 30 }.ToString());
        try
        {
            await db.OpenAsync(ct);
            var tables = new HashSet<string>(StringComparer.Ordinal);
            using (var names = db.CreateCommand())
            {
                names.CommandText = "SELECT name FROM sqlite_schema WHERE type='table' AND name NOT LIKE 'sqlite_%' LIMIT 6";
                await using var reader = await names.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct)) tables.Add(reader.GetString(0));
            }
            if (tables.Count != 0)
            {
                if (!tables.SetEquals(new[] { "incremental_format", "incremental_roots", "incremental_paths", "incremental_audit_members" }))
                    throw new InvalidDataException("Unknown or incomplete incremental queue format; retained evidence was not changed.");
                using var version = db.CreateCommand(); version.CommandText = "SELECT version FROM incremental_format LIMIT 2";
                await using var reader = await version.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct) || reader.GetInt64(0) != 1 || await reader.ReadAsync(ct))
                    throw new InvalidDataException("Unsupported incremental queue version; retained evidence was not changed.");
            }
            using (var options = db.CreateCommand())
            {
                options.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON;";
                await options.ExecuteNonQueryAsync(ct);
            }
            using var tx = db.BeginTransaction();
            using var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS incremental_format(version INTEGER PRIMARY KEY CHECK(version=1));
                INSERT OR IGNORE INTO incremental_format VALUES(1);
                CREATE TABLE IF NOT EXISTS incremental_roots(
                  mapping TEXT PRIMARY KEY, fingerprint TEXT NOT NULL, generation INTEGER NOT NULL,
                  enabled INTEGER NOT NULL, sequence INTEGER NOT NULL DEFAULT 0,
                  audit_required INTEGER NOT NULL DEFAULT 1, audit_building INTEGER NOT NULL DEFAULT 0,
                  audit_epoch INTEGER NOT NULL DEFAULT 0, audit_due INTEGER NOT NULL DEFAULT 0,
                  served INTEGER NOT NULL DEFAULT 0, error TEXT);
                CREATE TABLE IF NOT EXISTS incremental_paths(
                  mapping TEXT NOT NULL REFERENCES incremental_roots(mapping), path TEXT NOT NULL,
                  revision INTEGER NOT NULL, audit INTEGER NOT NULL, due INTEGER NOT NULL,
                  PRIMARY KEY(mapping,path));
                CREATE INDEX IF NOT EXISTS incremental_paths_ready ON incremental_paths(audit,due,mapping,revision);
                CREATE INDEX IF NOT EXISTS incremental_paths_due ON incremental_paths(due,mapping);
                CREATE INDEX IF NOT EXISTS incremental_paths_dispatch ON incremental_paths(mapping,audit,revision,due);
                CREATE TABLE IF NOT EXISTS incremental_audit_members(
                  mapping TEXT NOT NULL REFERENCES incremental_roots(mapping), epoch INTEGER NOT NULL,
                  path TEXT NOT NULL, directory INTEGER NOT NULL, PRIMARY KEY(mapping,path));

                -- The owner lock and the private connection cover all queue writes.
                -- Rebuild once on open instead of rescanning every row per page.
                CREATE TEMP TABLE usage_by_root(
                  mapping TEXT PRIMARY KEY, pending INTEGER NOT NULL DEFAULT 0,
                  path_bytes INTEGER NOT NULL DEFAULT 0, members INTEGER NOT NULL DEFAULT 0,
                  member_bytes INTEGER NOT NULL DEFAULT 0);
                INSERT INTO usage_by_root(mapping,pending,path_bytes)
                  SELECT mapping,COUNT(*),SUM(length(CAST(path AS BLOB))+128)
                  FROM incremental_paths GROUP BY mapping;
                INSERT INTO usage_by_root(mapping,members,member_bytes)
                  SELECT mapping,COUNT(*),SUM(length(CAST(path AS BLOB)))
                  FROM incremental_audit_members GROUP BY mapping
                  ON CONFLICT(mapping) DO UPDATE SET members=excluded.members,member_bytes=excluded.member_bytes;
                CREATE TEMP TRIGGER count_path_insert AFTER INSERT ON main.incremental_paths BEGIN
                  INSERT INTO usage_by_root(mapping,pending,path_bytes)
                    VALUES(NEW.mapping,1,length(CAST(NEW.path AS BLOB))+128)
                    ON CONFLICT(mapping) DO UPDATE SET pending=pending+1,path_bytes=path_bytes+excluded.path_bytes;
                END;
                CREATE TEMP TRIGGER count_path_delete AFTER DELETE ON main.incremental_paths BEGIN
                  UPDATE usage_by_root SET pending=pending-1,path_bytes=path_bytes-length(CAST(OLD.path AS BLOB))-128
                    WHERE mapping=OLD.mapping;
                END;
                CREATE TEMP TRIGGER count_member_insert AFTER INSERT ON main.incremental_audit_members BEGIN
                  INSERT INTO usage_by_root(mapping,members,member_bytes)
                    VALUES(NEW.mapping,1,length(CAST(NEW.path AS BLOB)))
                    ON CONFLICT(mapping) DO UPDATE SET members=members+1,member_bytes=member_bytes+excluded.member_bytes;
                END;
                CREATE TEMP TRIGGER count_member_delete AFTER DELETE ON main.incremental_audit_members BEGIN
                  UPDATE usage_by_root SET members=members-1,member_bytes=member_bytes-length(CAST(OLD.path AS BLOB))
                    WHERE mapping=OLD.mapping;
                END;
                """;
            await command.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
            return new(db, owner, clock ?? TimeProvider.System);
        }
        catch { await db.DisposeAsync(); await owner.DisposeAsync(); throw; }
    }

    private SqliteCommand Command(SqliteTransaction? transaction, string sql, params (string, object)[] parameters)
    {
        var command = _db.CreateCommand(); command.Transaction = transaction; command.CommandText = sql;
        foreach (var (key, value) in parameters) command.Parameters.AddWithValue(key, value);
        return command;
    }
    private long Now => _clock.GetUtcNow().ToUnixTimeMilliseconds();
    private async Task<T> Serial<T>(Func<Task<T>> action, CancellationToken ct)
    {
        await _serial.WaitAsync(ct);
        try { ObjectDisposedException.ThrowIf(_disposed, this); return await action(); }
        finally { _serial.Release(); }
    }
    private static void Validate(string path)
    {
        if (path.Length > 4096 || path.Contains('\\') || path.Any(char.IsControl)
            || path.Length > 0 && path.Split('/').Any(part => part.Length == 0 || part is "." or ".."))
            throw new ArgumentException("A bounded relative path is required.");
    }

    // Call before any dispatch, also after restart. Missing roots become
    // tombstones; their generations cannot accidentally admit a captured list.
    public Task<bool> ConfigureAsync(IReadOnlyDictionary<string, (string Fingerprint, bool Enabled)> roots, CancellationToken ct = default,
        IReadOnlyDictionary<string, int>? delays = null)
        => Serial(async () =>
        {
            if (roots.Count > 256) throw new InvalidOperationException("Incremental mapping capacity exceeded.");
            var configured = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var id in roots.Keys)
            {
                var seconds = delays?.GetValueOrDefault(id) ?? 0;
                ArgumentOutOfRangeException.ThrowIfNegative(seconds);
                ArgumentOutOfRangeException.ThrowIfGreaterThan(seconds, SyncMapping.MaximumDelaySeconds);
                if (seconds > 0) configured.Add(id, seconds);
            }
            using var tx = _db.BeginTransaction();
            var existing = new Dictionary<string, (string Fingerprint, bool Enabled)>(StringComparer.Ordinal);
            using (var read = Command(tx, "SELECT mapping,fingerprint,enabled FROM incremental_roots"))
            await using (var reader = await read.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct)) existing.Add(reader.GetString(0), (reader.GetString(1), reader.GetBoolean(2)));
            if (existing.Keys.Union(roots.Keys, StringComparer.Ordinal).Count() > 4096)
                throw new InvalidOperationException("Retained mapping generation capacity exceeded; explicit scheduler-history retirement is required.");
            foreach (var id in existing.Keys.Union(roots.Keys, StringComparer.Ordinal))
            {
                (string Fingerprint, bool Enabled) desired = roots.GetValueOrDefault(id, (existing.GetValueOrDefault(id).Fingerprint ?? "retired", false));
                // A delay change fences prior work like any other folder policy
                // change. An identical configuration preserves persisted deadlines.
                var delay = configured.GetValueOrDefault(id);
                if (delay > 0) desired.Fingerprint += ":delay-" + delay;
                if (existing.TryGetValue(id, out var prior) && prior == desired) continue;
                using var set = Command(tx, """
                    INSERT INTO incremental_roots(mapping,fingerprint,generation,enabled,audit_due) VALUES($id,$fingerprint,1,$enabled,$due)
                    ON CONFLICT(mapping) DO UPDATE SET fingerprint=$fingerprint,generation=generation+1,enabled=$enabled,
                      audit_required=1,audit_building=0,audit_due=$due,error=NULL;
                    DELETE FROM incremental_paths WHERE mapping=$id;
                    DELETE FROM incremental_audit_members WHERE mapping=$id;
                    """, ("$id", id), ("$fingerprint", desired.Fingerprint), ("$enabled", desired.Enabled ? 1 : 0),
                    ("$due", delay == 0 ? 0 : Now + delay * 1000L));
                await set.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
            _delays = configured;
            return true;
        }, ct);

    public Task<IReadOnlyList<IncrementalRootWork>> RootsAsync(CancellationToken ct = default) => Serial<IReadOnlyList<IncrementalRootWork>>(async () =>
    {
        var roots = new List<IncrementalRootWork>();
        using var command = Command(null, """
            SELECT mapping,generation,enabled,audit_required,audit_building,audit_epoch,audit_due,
              COALESCE((SELECT pending FROM usage_by_root WHERE mapping=r.mapping),0),error
            FROM incremental_roots r ORDER BY served,mapping
            """);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) roots.Add(new(reader.GetString(0), reader.GetInt64(1), reader.GetBoolean(2),
            reader.GetBoolean(3), reader.GetBoolean(4), reader.GetInt64(5), reader.GetInt64(6), reader.GetInt64(7), reader.IsDBNull(8) ? null : reader.GetString(8)));
        return roots;
    }, ct);

    public Task<bool> EnqueueAsync(string id, long generation, IReadOnlyList<string> paths, bool audit = false, CancellationToken ct = default, bool forceAudit = false)
        => Serial(async () =>
        {
            if (paths.Count > 500) throw new ArgumentOutOfRangeException(nameof(paths));
            foreach (var path in paths) Validate(path);
            using var tx = _db.BeginTransaction();
            using var root = Command(tx, "SELECT sequence FROM incremental_roots WHERE mapping=$id AND generation=$generation AND enabled=1", ("$id", id), ("$generation", generation));
            if (await root.ExecuteScalarAsync(ct) is not long sequence) return false;
            // Replay can include existing paths. Charge only the rows actually inserted,
            // and keep the audit obligation atomic with rejecting an oversized page.
            tx.Save("admission");
            // An ordinary audit preserves the quiet period. Explicit Sync now
            // also admits paths replayed between RunNow and the inventory page.
            var delay = _delays.GetValueOrDefault(id);
            var due = Now + (audit ? 0 : delay * 1000L);
            foreach (var path in paths)
            {
                sequence = checked(sequence + 1);
                using var insert = Command(tx, """
                    INSERT INTO incremental_paths VALUES($id,$path,$revision,$audit,$due)
                    ON CONFLICT(mapping,path) DO UPDATE SET revision=$revision,audit=MIN(audit,$audit),
                        due=CASE WHEN $delayed=0 OR $force=1 THEN MIN(due,$due)
                                 WHEN $audit=1 THEN due ELSE $due END
                    """, ("$id", id), ("$path", path), ("$revision", sequence), ("$audit", audit ? 1 : 0), ("$due", due), ("$delayed", delay > 0), ("$force", audit && forceAudit));
                await insert.ExecuteNonQueryAsync(ct);
            }
            using var occupancy = Command(tx, "SELECT COALESCE(SUM(pending),0),COALESCE(SUM(path_bytes),0) FROM usage_by_root");
            bool overflow;
            await using (var reader = await occupancy.ExecuteReaderAsync(ct))
            {
                await reader.ReadAsync(ct);
                overflow = reader.GetInt64(0) > MaximumPaths || reader.GetInt64(1) > MaximumPathBytes;
            }
            if (overflow)
            {
                tx.Rollback("admission");
                using var gap = Command(tx, "UPDATE incremental_roots SET audit_required=1,audit_due=$due,error=CASE WHEN error='RecoveryRequired' THEN error ELSE 'PathCapacity' END WHERE mapping=$id", ("$id", id), ("$due", due));
                await gap.ExecuteNonQueryAsync(ct);
                await tx.CommitAsync(ct);
                return false;
            }
            using var advance = Command(tx, "UPDATE incremental_roots SET sequence=$sequence WHERE mapping=$id", ("$sequence", sequence), ("$id", id));
            await advance.ExecuteNonQueryAsync(ct); await tx.CommitAsync(ct); return true;
        }, ct);

    public Task<IReadOnlyList<IncrementalPathWork>> PeekAsync(bool auditTurn = false, int limit = 128, CancellationToken ct = default,
        bool? auditKind = null, IReadOnlyList<(string MappingId, string Path)>? excluded = null)
        => Serial<IReadOnlyList<IncrementalPathWork>>(async () =>
        {
            if (limit is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(limit));
            var result = new List<IncrementalPathWork>();
            if (excluded?.Count > 500) throw new ArgumentOutOfRangeException(nameof(excluded));
            var condition = auditKind is null ? "" : " AND p.audit=" + (auditKind.Value ? "1" : "0");
            var extra = new List<(string, object)>();
            if (excluded is { Count: > 0 })
            {
                condition += " AND NOT (" + string.Join(" OR ", excluded.Select((_, index) => $"(p.mapping=$excludeId{index} AND p.path=$excludePath{index})")) + ")";
                for (var index = 0; index < excluded.Count; index++)
                { extra.Add(("$excludeId" + index, excluded[index].MappingId)); extra.Add(("$excludePath" + index, excluded[index].Path)); }
            }
            using var tx = _db.BeginTransaction();
            string id; bool audit;
            using (var next = Command(tx, $"""
                SELECT mapping,audit FROM (
                    SELECT r.mapping,kind.audit,r.served,
                        (SELECT p.revision FROM incremental_paths p INDEXED BY incremental_paths_dispatch
                         WHERE p.mapping=r.mapping AND p.audit=kind.audit AND p.due<=$now {condition}
                         ORDER BY p.revision LIMIT 1) AS first_revision
                    FROM incremental_roots r CROSS JOIN (SELECT 0 AS audit UNION ALL SELECT 1) kind
                    WHERE r.enabled=1 AND COALESCE(r.error,'')<>'RecoveryRequired'
                      AND EXISTS(SELECT 1 FROM incremental_paths ready WHERE ready.mapping=r.mapping AND ready.due<=$now)
                )
                WHERE first_revision IS NOT NULL
                ORDER BY {(auditTurn ? "audit DESC" : "audit")},served,first_revision LIMIT 1
                """, new[] { ("$now", (object)Now) }.Concat(extra).ToArray()))
            await using (var reader = await next.ExecuteReaderAsync(ct))
            { if (!await reader.ReadAsync(ct)) return result; id = reader.GetString(0); audit = reader.GetBoolean(1); }
            using (var query = Command(tx, $"""
                SELECT r.generation,p.path,p.revision FROM incremental_paths p INDEXED BY incremental_paths_dispatch
                JOIN incremental_roots r ON r.mapping=p.mapping
                WHERE p.mapping=$id AND p.audit=$audit AND p.due<=$now {condition} ORDER BY p.revision LIMIT $limit
                """, new[] { ("$id", (object)id), ("$audit", audit ? 1 : 0), ("$now", Now), ("$limit", limit) }.Concat(extra).ToArray()))
            await using (var reader = await query.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct)) result.Add(new(id, reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2), audit));
            using var served = Command(tx, "UPDATE incremental_roots SET served=(SELECT COALESCE(MAX(served),0)+1 FROM incremental_roots) WHERE mapping=$id", ("$id", id));
            await served.ExecuteNonQueryAsync(ct); await tx.CommitAsync(ct); return result;
        }, ct);

    public Task<bool> AcknowledgeAsync(IncrementalPathWork item, CancellationToken ct = default) => Serial(async () =>
    {
        using var command = Command(null, """
            DELETE FROM incremental_paths WHERE mapping=$id AND path=$path AND revision=$revision
            AND EXISTS(SELECT 1 FROM incremental_roots WHERE mapping=$id AND generation=$generation AND enabled=1)
            """, ("$id", item.MappingId), ("$path", item.Path), ("$revision", item.Revision), ("$generation", item.Generation));
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }, ct);

    public Task<IReadOnlyList<bool>> AcknowledgeBatchAsync(IReadOnlyList<IncrementalPathWork> items, CancellationToken ct = default)
        => Serial<IReadOnlyList<bool>>(async () =>
        {
            if (items.Count > 500) throw new ArgumentOutOfRangeException(nameof(items));
            var result = new bool[items.Count]; if (items.Count == 0) return result;
            using var tx = _db.BeginTransaction();
            using var command = Command(tx, """
                DELETE FROM incremental_paths WHERE mapping=$id AND path=$path AND revision=$revision
                AND EXISTS(SELECT 1 FROM incremental_roots WHERE mapping=$id AND generation=$generation AND enabled=1)
                """);
            var id = command.Parameters.Add("$id", SqliteType.Text); var path = command.Parameters.Add("$path", SqliteType.Text);
            var revision = command.Parameters.Add("$revision", SqliteType.Integer); var generation = command.Parameters.Add("$generation", SqliteType.Integer);
            for (var index = 0; index < items.Count; index++)
            {
                var item = items[index]; id.Value = item.MappingId; path.Value = item.Path; revision.Value = item.Revision; generation.Value = item.Generation;
                result[index] = await command.ExecuteNonQueryAsync(ct) == 1;
            }
            await tx.CommitAsync(ct); return result;
        }, ct);

    public Task<bool> DeferAsync(IncrementalPathWork item, TimeSpan delay, CancellationToken ct = default) => Serial(async () =>
    {
        using var command = Command(null, "UPDATE incremental_paths SET due=$due WHERE mapping=$id AND path=$path AND revision=$revision", ("$due", checked(Now + (long)delay.TotalMilliseconds)), ("$id", item.MappingId), ("$path", item.Path), ("$revision", item.Revision));
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }, ct);

    public Task<bool> RequireAuditAsync(string id, CancellationToken ct = default, bool settled = false) => Serial(async () =>
    {
        var delay = settled ? 0 : _delays.GetValueOrDefault(id);
        using var command = Command(null, """
            UPDATE incremental_roots SET audit_required=1,
                audit_due=CASE WHEN audit_required=1 AND audit_due>0 AND $preserve=1 THEN audit_due
                    WHEN $due=0 THEN 0
                    WHEN audit_required=1 AND audit_due>0 THEN MIN(audit_due,$due)
                    ELSE $due END
            WHERE mapping=$id
            """, ("$id", id), ("$due", delay == 0 ? 0 : Now + delay * 1000L),
            ("$preserve", settled && _delays.ContainsKey(id)));
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }, ct);

    public Task<bool> RunNowAsync(string id, CancellationToken ct = default) => Serial(async () =>
    {
        using var tx = _db.BeginTransaction();
        using var command = Command(tx, """
            UPDATE incremental_paths SET due=0 WHERE mapping=$id AND due>$now;
            UPDATE incremental_roots SET audit_required=1,audit_due=0 WHERE mapping=$id AND enabled=1;
            """, ("$id", id), ("$now", Now));
        var changed = await command.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return changed != 0;
    }, ct);

    public Task<long?> NextPathDueAsync(string id, CancellationToken ct = default) => Serial<long?>(async () =>
    {
        using var command = Command(null, "SELECT MIN(due) FROM incremental_paths WHERE mapping=$id", ("$id", id));
        return await command.ExecuteScalarAsync(ct) is long due ? due : null;
    }, ct);

    public Task<bool> RequireOriginalRecoveryAsync(string id, long generation, CancellationToken ct = default) => Serial(async () =>
    {
        using var command = Command(null, "UPDATE incremental_roots SET error='RecoveryRequired',audit_required=1 WHERE mapping=$id AND generation=$generation AND enabled=1", ("$id", id), ("$generation", generation));
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }, ct);

    public Task<bool> DisableAsync(string id, CancellationToken ct = default) => Serial(async () =>
    {
        using var tx = _db.BeginTransaction();
        using var command = Command(tx, """
            UPDATE incremental_roots SET enabled=0,generation=generation+1,audit_required=1 WHERE mapping=$id AND enabled=1;
            DELETE FROM incremental_paths WHERE mapping=$id;
            DELETE FROM incremental_audit_members WHERE mapping=$id;
            """, ("$id", id));
        // These are scheduling hints only. The root tombstone and monotonic
        // sequence stay; remote UNKNOWN originals/checkpoints live separately.
        var changed = await command.ExecuteNonQueryAsync(ct); await tx.CommitAsync(ct); return changed > 0;
    }, ct);

    public Task<long> BeginAuditAsync(string id, long generation, CancellationToken ct = default) => Serial(async () =>
    {
        using var tx = _db.BeginTransaction();
        using var command = Command(tx, """
            UPDATE incremental_roots SET audit_building=1,audit_required=0,audit_due=0,audit_epoch=ABS(audit_epoch)+1
            WHERE mapping=$id AND generation=$generation AND enabled=1 RETURNING audit_epoch
            """, ("$id", id), ("$generation", generation));
        if (await command.ExecuteScalarAsync(ct) is not long epoch) throw new InvalidOperationException("Audit root generation changed.");
        using var clear = Command(tx, "DELETE FROM incremental_audit_members WHERE mapping=$id", ("$id", id));
        await clear.ExecuteNonQueryAsync(ct); await tx.CommitAsync(ct); return epoch;
    }, ct);

    public Task<bool> SaveAuditMembersAsync(string id, long generation, long epoch, IReadOnlyList<(string Path, bool Directory)> paths, CancellationToken ct = default)
        => Serial(async () =>
        {
            if (paths.Count > 500) throw new ArgumentOutOfRangeException(nameof(paths));
            using var tx = _db.BeginTransaction();
            using var current = Command(tx, "SELECT 1 FROM incremental_roots WHERE mapping=$id AND generation=$generation AND audit_epoch=$epoch AND audit_building=1 AND enabled=1", ("$id", id), ("$generation", generation), ("$epoch", epoch));
            if (await current.ExecuteScalarAsync(ct) is null) return false;
            foreach (var (path, directory) in paths)
            {
                Validate(path);
                using var insert = Command(tx, """
                    INSERT INTO incremental_audit_members VALUES($id,$epoch,$path,$directory)
                    ON CONFLICT(mapping,path) DO UPDATE SET epoch=excluded.epoch,directory=excluded.directory
                    """, ("$id", id), ("$epoch", epoch), ("$path", path), ("$directory", directory ? 1 : 0));
                await insert.ExecuteNonQueryAsync(ct);
            }
            using var capacity = Command(tx, "SELECT COALESCE(SUM(members),0),COALESCE(SUM(member_bytes),0) FROM usage_by_root");
            await using (var reader = await capacity.ExecuteReaderAsync(ct))
            {
                await reader.ReadAsync(ct);
                if (reader.GetInt64(0) > MaximumPaths || reader.GetInt64(1) > MaximumPathBytes)
                    throw new IOException("Concurrent audit inventory capacity reached; existing scheduling evidence is retained.");
            }
            await tx.CommitAsync(ct); return true;
        }, ct);

    public Task<bool> FinishAuditBuildAsync(string id, long generation, long epoch, CancellationToken ct = default) => Serial(async () =>
    {
        using var command = Command(null, "UPDATE incremental_roots SET audit_building=0 WHERE mapping=$id AND generation=$generation AND audit_epoch=$epoch AND enabled=1", ("$id", id), ("$generation", generation), ("$epoch", epoch));
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }, ct);

    public Task<bool> FailAuditBuildAsync(string id, long generation, TimeSpan delay, CancellationToken ct = default) => Serial(async () =>
    {
        using var command = Command(null, "UPDATE incremental_roots SET audit_building=0,audit_required=1,audit_due=$due,error='AuditSourceUnavailable' WHERE mapping=$id AND generation=$generation AND enabled=1", ("$due", checked(Now + (long)delay.TotalMilliseconds)), ("$id", id), ("$generation", generation));
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }, ct);

    public Task<bool> DeferAuditAsync(string id, long generation, long epoch, TimeSpan delay, CancellationToken ct = default) => Serial(async () =>
    {
        using var command = Command(null, "UPDATE incremental_roots SET audit_due=$due WHERE mapping=$id AND generation=$generation AND audit_epoch=$epoch AND enabled=1", ("$due", checked(Now + (long)delay.TotalMilliseconds)), ("$id", id), ("$generation", generation), ("$epoch", epoch));
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }, ct);

    public Task<long?> NextDueAsync(CancellationToken ct = default) => Serial<long?>(async () =>
    {
        using var command = Command(null, """
            SELECT MIN(due) FROM (
              SELECT (SELECT MIN(p.due) FROM incremental_paths p WHERE p.mapping=r.mapping) AS due
              FROM incremental_roots r WHERE r.enabled=1 AND COALESCE(r.error,'')<>'RecoveryRequired'
              UNION ALL
              SELECT r.audit_due FROM incremental_roots r WHERE r.enabled=1 AND r.audit_building=0 AND COALESCE(r.error,'')<>'RecoveryRequired'
                AND ((r.audit_required=1 AND r.audit_due>0 AND r.error IS NULL)
                     OR NOT EXISTS(SELECT 1 FROM incremental_paths p WHERE p.mapping=r.mapping))
            )
            """);
        return await command.ExecuteScalarAsync(ct) is long due ? due : null;
    }, ct);

    public Task<bool> SetPeriodicAuditDueAsync(string id, long generation, long due, CancellationToken ct = default) => Serial(async () =>
    {
        ArgumentOutOfRangeException.ThrowIfNegative(due);
        using var command = Command(null, "UPDATE incremental_roots SET audit_due=$due WHERE mapping=$id AND generation=$generation AND enabled=1 AND audit_epoch<0 AND audit_building=0 AND audit_required=0 AND COALESCE(error,'')<>'RecoveryRequired'",
            ("$id", id), ("$generation", generation), ("$due", due));
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }, ct);

    public Task<bool> CompleteAuditAsync(string id, long generation, long epoch, TimeSpan? interval, CancellationToken ct = default) => Serial(async () =>
    {
        using var tx = _db.BeginTransaction();
        using var command = Command(tx, """
            UPDATE incremental_roots SET audit_epoch=-audit_epoch,audit_due=$due,error=NULL
            WHERE mapping=$id AND generation=$generation AND audit_epoch=$epoch AND audit_building=0
              AND audit_required=0 AND enabled=1 AND NOT EXISTS(SELECT 1 FROM incremental_paths WHERE mapping=$id)
            """, ("$id", id), ("$generation", generation), ("$epoch", epoch), ("$due", interval is { } period ? checked(Now + (long)period.TotalMilliseconds) : long.MaxValue));
        var completed = await command.ExecuteNonQueryAsync(ct) == 1;
        if (completed)
        {
            using var clear = Command(tx, "DELETE FROM incremental_audit_members WHERE mapping=$id AND epoch=$epoch", ("$id", id), ("$epoch", epoch));
            await clear.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct); return completed;
    }, ct);

    internal Task<bool> IsCompletedAuditAsync(string id, long generation, long epoch, CancellationToken ct = default) => Serial(async () =>
    {
        using var command = Command(null, """
            SELECT 1 FROM incremental_roots WHERE mapping=$id AND generation=$generation AND enabled=1
              AND audit_epoch=-$epoch AND audit_building=0 AND audit_required=0 AND error IS NULL
              AND NOT EXISTS(SELECT 1 FROM incremental_paths WHERE mapping=$id)
            """, ("$id", id), ("$generation", generation), ("$epoch", epoch));
        return epoch > 0 && await command.ExecuteScalarAsync(ct) is not null;
    }, ct);

    public Task<IReadOnlyList<(string Path, bool Directory)>> ReadAuditMembersAsync(string id, long epoch, string after = "", CancellationToken ct = default)
        => Serial<IReadOnlyList<(string, bool)>>(async () =>
        {
            var result = new List<(string, bool)>();
            using var command = Command(null, "SELECT path,directory FROM incremental_audit_members WHERE mapping=$id AND epoch=$epoch AND path>$after ORDER BY path LIMIT 500", ("$id", id), ("$epoch", epoch), ("$after", after));
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) result.Add((reader.GetString(0), reader.GetBoolean(1)));
            return result;
        }, ct);

    public async ValueTask DisposeAsync()
    {
        await _serial.WaitAsync();
        try { if (_disposed) return; _disposed = true; await _db.DisposeAsync(); await _owner.DisposeAsync(); }
        finally { _serial.Release(); }
    }
}
