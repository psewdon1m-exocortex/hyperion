# Windows incremental synchronization

## Long transfers and bursts of changes on Windows (0.3.31)

On a long transfer with an established local index, Hyperion periodically
stops admitting work and waits for the current uploads and folder batches
to finish. It reads the next pages of the Saturn change feed before
continuing. This starts halfway through the advertised lease or after
two minutes, whichever comes first. A slow request can still outlast the
lease. The usual checks for expired cursors and missing history still apply.

The intermediate read does not acknowledge local changes. Hyperion keeps
the original receipts until it checks the local journal and remote state
at the end of the pass. Initial enumeration and recovery of interrupted
uploads finish before the client uses these intermediate reads.

Each page checks changed remote IDs against the local index. The check
uses every version in the page, even if a later event on the same file
matches its original version again.

If Windows drops file notifications, Hyperion now reads the retained NTFS
journal before starting a full folder check. This keeps changes that
already finished out of the interval being checked for concurrent edits.
Missing journal history still requires recovery.

## Mixed file and folder batches on Windows (0.3.30)

When retained uploads leave room for two full groups of 16 files but
less than a third, a bulk transfer can still process up to 16 folders
alongside the two groups. Folders need no temporary file. File workers
wait for a permit before acquiring any source, transfer or root lease.
The limit of 48 workers, two compatible network jobs and the shared
temporary storage limits stay in force. Recovery and live edits use the
existing scheduling rules. An entry is counted only after publication.

## Temporary upload storage on Windows (0.3.29)

When a stream attempt ends, Hyperion returns the reserved space to both
the folder and the shared pool if the temporary file is confirmed absent.
An existing chunk remains available for recovery. If Hyperion cannot
check the path, the reservation stays in place. A file that exceeds the
index budget still needs a successful admission check before upload.

The scheduler counts retained files across folders and leaves space for
the batch being prepared or cleaned up alongside the two network jobs.
The shared limits remain 64 temporary files and 1 GiB. Existing profiles,
delay settings, exclusions and server bindings are unchanged.

## Protected folders on Windows (0.3.28)

The protected scheduler can revisit newly eligible small files once per
8,192-entry selection window after directory work. It keeps the original
queue, including large files, and checks each claim against the current
binding, parent, delay, generation and conflict state. A selected candidate
is counted as transferred only after a remote receipt.

An overwrite left alone when the batch timer expires uses the same capability
check as a group. A response advertising the wrong backend or protocol stops
the attempt before preparing an individual upload.

When a native journal boundary splits a rename, Hyperion checks for the
matching retained event before starting a large scan and checks again at
the end. Uncertain hard links can still require full verification. If the
optional external hard-link check requires a migration copy that does not
fit the current budget, the client tries full verification under the same
disk limits. During
that time the transfer rate may be zero. Short membership comparisons
share one transaction within a directory, with at most 60 records across
all four phases. The cursor and any conflicts commit together.

The local index budget defaults to 16 GiB. An existing index, its recovery
copies and space for a new migration backup can exceed this limit.
With the client closed and synchronization paused for the selected profile,
an operator can opt in using
`--profile-command index-budget --gib 32 --output <new-receipt-path>`
on the Windows executable with the intended profile selected. Check free
space first. This setting applies to the profile's protected databases,
preserves the disk free-space floor (40 GiB by default), and leaves server
limits unchanged. It neither resumes synchronization nor removes copies.
Use `--gib 16` to restore the default. If current usage exceeds that limit,
admission can remain blocked. Never delete the journal or the queue to
force a retry.

The profile owns a durable path queue and two bounded legacy data lanes: one
background verification batch and one foreground change batch. The foreground
lane remains available while a background HTTP request is pending. Audit turns
also receive service under continuous foreground input.

The NTFS adapter reuses the existing native subscription and namespace reader.
It transfers path hints only after their durable queue commit. Rejected queue
commits replay; a future cursor, journal gap, ambiguous hard link or changed
root never proves that a tree is clean. Watcher overflow requires verification.
Read-only journal gaps can create a fresh, fenced subscription while preserving
the original evidence. Each replacement requires a new native anchor and byte
audit; recoverable failures use bounded retries and cooldown. See
[native tracking recovery](WINDOWS_NATIVE_TRACKING_RECOVERY.md).
The native cursor proves namespace continuity, not unchanged content: startup
and resume always require a byte audit, including same-size/same-mtime edits.

## Sync delay

In **Folders**, open **Sync delay** and enable the setting for a folder.
The default is off. The editor starts at 01:00:00 and accepts whole seconds
from 00:00:01 through 24:00:00. Each changed path has its own deadline.
Another event on the same path restarts its timer. A continuously rewritten
file may never be uploaded. Other paths can become eligible independently.

The initial check waits for the chosen interval. A later edit starts a new
timer for its path without moving the folder check. Changing the delay or
exclusions starts a new check under the saved policy. Already admitted
requests can finish before the setting is saved. Pausing a folder stops its
work and removes its pending paths from the active schedule.
The queue persists the path
and deadline across restarts. The client reads the current file at dispatch.
It does not save intermediate contents for this feature. Temporary files that
disappear before dispatch are skipped. Existing remote copies remain subject
to the usual complete mirror check and deletion grace period. Cleanup waits
for the folder's outstanding work to finish, so a busy file can delay cleanup
of other entries. This does not delay the transfer of other eligible files.

Periodic checks preserve existing path deadlines. **Sync now** requests an
immediate verification of enabled folders. Changing the setting or resuming a
paused folder starts a new verification under the selected policy. The folder
card shows the delay, waiting paths and the next scheduled check. The times are
eligibility times. Network availability and other work can affect dispatch.

Protected mode supports the same delay. Enable it in Settings on a qualified
Saturn root, then select small-file batches in the folder's Review dialog.
The first protected check waits for the configured interval. Later changes
keep individual deadlines in the durable event inbox. The batch sender only
groups ready work. Existing immutable uploads still follow their recovery rules.
A delayed protected request requires a protected root and completion of ordinary
uploads. If the capability is missing, the client stops that request and keeps
the ordinary queue. The setting does not change server schedules or host backups.

Ordinary selections share successful discovery for up to 30 seconds on the
same connection. A Kernel 429 suspends new work until Retry-After, with a
one-minute default. If a read-only native index contains uncertain history
above its recovery threshold, a fresh index uses one separate slot. The
original evidence and the ordinary queue are retained. A fresh subscription
still requires full verification.

## Verification and mirror safety

Verification builds are serialized and persisted in pages of 500. Data batches
contain at most 128 audit paths or 32 foreground paths while an audit is active.
The queue admits at most 1,000,000 paths and 256 MiB across the profile.
Each queued path costs its UTF-8 byte length plus 128 bytes. The separate
audit inventory has the same count and byte limits and counts only UTF-8
path bytes. Both limits apply across all mappings. Completed inventory is
retired transactionally. On reopening the queue, Hyperion reconstructs usage
from the durable rows. SQLite tracks subsequent changes in the same transaction.
The read-only NTFS tracking database has a separate 4 GiB disk budget per
mapping to accommodate its namespace tables and indexes. The free-space
reserve and the limits on the journal inbox and evidence still apply.
Capacity/source failures retain a verification obligation and delay retries.
Default periodic verification is due 30 minutes after successful completion.
An explicit verification overrides that deadline; timer ticks do not overlap.
Populated directories moved into a source enqueue files and empty leaves as
foreground work. Partial selections never authorize remote deletion. In ordinary
synchronization, the per-folder Exact mirror setting defaults to enabled,
including for existing profiles. At the end of a complete audit Hyperion lists
the Saturn folder, revalidates local membership, and moves excluded or server-only
entries to Trash. The WebDAV inventory for one mirror is bounded by 1,000,000
entries and 256 MiB for the combined UTF-8 relative paths and absolute URIs.
An incomplete listing cannot authorize deletion. With Exact mirror off,
deletion only applies to previously synchronized files whose remote ETag still
matches.

Pause/remove closes a mapping's admission, cancels and joins its leases, then
changes its durable configuration. Removal detaches the mapping; it preserves
local files and remote files. Neighboring mappings continue. Generations fence
old acknowledgements and progress callbacks. Accepted requests with a lost
response retain their original bytes and operation; cancelling HTTP is not a
remote rollback.

New retained Windows uploads use a v2 manifest bound to the profile, client,
mapping and canonical source path. An original from a different mapping or
credential, or an old v1 original without ownership evidence, requires review.
Its bytes/checkpoint are preserved and only that mapping stops dispatching.
Do not delete these originals or attribute them by a reused folder name. Review
and resolve the original operation with its actual owner before re-enabling the
mapping. Older clients refuse v2 manifests; downgrade with pending originals
requires review. Guarded writer enrollment cannot bypass any retained original.

With Saturn's optional `batchResolve` metadata feature, unchanged local hashes
are checked in bounded read-only path batches. A missing optional capability
uses the existing DAV path; authentication errors remain errors. Metadata
observations do not supply ABSENT/version/CAS authority. Upload checksum,
precondition, retained-byte and receipt verification remain mandatory.

## Validation lanes

Ordinary CI runs `Lane!=Live` on Windows and Linux. Native Windows tests require
the existing private NTFS CI fixture, with sufficient free space and an actual
retired journal prefix. Do not substitute the shared host journal.

Case/NFC-only renames require a fresh complete namespace observation before
either spelling is published. Historical spellings are replaced by the current
inventory, with concurrently admitted names retained for collision detection.
The current spelling is then queued as urgent work. A real pair of local names
with the same Saturn canonical identity still blocks writes; this does not grant
rename or deletion authority. Catalog metadata may retain its original spelling
when its canonical leaf identity matches. The existing 30-second disappearance
grace remains in force before retiring an old local record.

Explicit `Lane=Live` tests additionally exercise physical 100k files, production
metadata reads over HTTPS, and real Windows update health. Their required
`INCREMENTAL_*`, `HYPERION_FRESH_CYCLE_*` and `ENDURANCE_WINDOWS_PAYLOAD` inputs are
owned isolated fixtures. Missing inputs are NOT_RUN, never acceptance PASS.
Full acceptance also requires the new desktop shell/service integration,
interactive checks and the signed release/upgrade cycle recorded in the main
release execution plan. A local build does not satisfy those gates.
