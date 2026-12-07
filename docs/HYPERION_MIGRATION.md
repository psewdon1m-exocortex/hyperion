# Hyperion profile migration and update contract

Neptune0.2.5's immutable MSI helper passes a path with spaces as a quoted whole
property instead of `INSTALLDIR="value"`; Windows Installer returns1639 for both
apply and restoration. Use the verified signed MSI directly for these old
installations, retaining the existing directory and backing up all profiles.
Do not repeatedly retry the old in-app helper or delete a pending recovery journal.
Hyperion's helper fixes the property quoting. An unfinished old binary transaction
or retained recovery-helper directory blocks profile migration until reviewed
recovery is complete; this historical failure is not recorded as PASS.

The supported source is the real signed Neptune0.2.5 bridge. New product,
executable and manifests are Hyperion Windows / Hyperion.Windows.exe /
hyperion-windows*.json with the unchanged publisher identity and MSI UpgradeCode.
The signed `exocortex.neptune-hyperion.transition.v1` contract declares legacy
read-only health, the input neptune-v1 layout and retained installation directory;
the output layout is hyperion-v1. A manual MSI update from an older installed
Neptune version is refused before mutation; install the bridge first.

1. The original helper retains its authentic previous MSI and recovery payload.
2. It installs the verified candidate and invokes Hyperion with --update-health
   and --update-origin. That path validates the exact installed legacy journal,
   token/profile/product, reads all legacy profiles and checks copy capacity.
   It does not move profiles or create the migration marker. The original helper
   independently rechecks the legacy fingerprint before committing health.
3. Normal Hyperion startup waits briefly for the genuine old helper to finish and
   refuses other old writers belonging to this Windows account. Foreign Windows
   accounts are not its profile owners. No process is forcibly terminated.
4. An exclusive per-user bridge lease protects a bounded exact inventory. Before
   claiming profiles, the disk must hold an independent backup, staged copy and
   readonly-health clone. Reparse paths, ambiguous data or unknown markers refuse.
5. Durable phases are prepared, fenced, backed-up, staged and committed. The old
   marker is permanent. Copy bytes are flushed and verified; readonly SQLite
   checks run against a separate clone because even readonly access can change
   SHM/empty WAL sidecars. Staged data stays byte exact, except main DB filenames
   become hyperion.db. An atomic same-volume directory move activates it.
6. A crash after any durable boundary resumes from the owned journal. Partial
   copy retry touches only that transaction's temporary file. Conflicting copies,
   changed originals and missing committed profile databases are retained and
   refused. Startup never silently initializes an empty replacement database.
7. Active canonical profile database readers translate only their own old local
   spool fields. Sibling profiles, traversal, unrelated files and archive DBs do
   not acquire an alias. Stored intent/receipt/hash bytes, IDs, phases, UNKNOWN
   records and byte accounting remain unchanged. New captures use canonical paths.
8. Owned old Run entries are backed by a durable startup plan and changed to the
   corresponding Hyperion profile command. Conflict or user changes refuse
   overwrite. MSI preserves the default startup/desktop choice and legacy custom
   directory; foreign/development entries are retained.

After profile writers run, binary downgrade is not data recovery. The permanent
marker makes the old025 runtime/helper refuse access. Do not clear it to force a
downgrade. Keep originals, the verified backup and both qualified recovery inputs.
Restart Hyperion to resume an interrupted owned migration. Unknown ownership,
later unsupported legacy writes or conflicting trees require an explicit reviewed
recovery from retained evidence, not automatic merge/deletion. Watched source
folders and remote Saturn content are not overwritten by profile migration.

The migration and ordinary sync require the original Windows DPAPI account.
Kernel/Saturn root/device registrations, Outdoor token hashes/kinds, mapping IDs,
native source identities and remote cursors are preserved. Kernel Register keeps
both repository keys through the transition. Server UI/backend compatibility names
in older deployed releases are not a reason to recreate a pipeline or credential.
