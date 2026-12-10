# Windows native change tracking recovery

For the updated 0.3.3 subscription budget and verified retirement policy, see
[bounded native subscription history](./HYPERION_SUBSCRIPTION_RETENTION_033.md).
The generation-retention description below records the original 0.2.3 behavior.

The ordinary mirror's NTFS reader is optional acceleration. It reports dirty
paths to the durable scheduler, never upload receipts, writer authority, absence
proofs or permission to delete remote data. Folder events and the profile's
periodic verification remain available when this reader cannot qualify.

## Why the reader could remain unavailable

A volume journal can overwrite a retained cursor or change its journal identity.
The reader then records `JournalGap`. Previously, opening the reader reused
subscription generation 1, even when that subscription was permanently invalid.
A successful DAV byte audit could not repair native journal continuity, and the
scheduler's native exception path did not arrange recovery. Directory observations
could also replay a file-only transfer checkpoint indefinitely.

The observed production indexes on 6 December 2026 had invalid `JournalGap` cursors
older than the retained first USN on C:. That volume journal was 32 MiB. Earlier
native proofs also retained hard-link membership uncertainty. These facts do not
identify which process created the historical hard-link events or the exact time
the reader fell behind.

## Recovery boundary

Only the `legacy-change-reader-v1` / `windows-raw-nfc-v1` identity-only consumer
can recover automatically. Native root identity, incarnation, volume, profile,
client and mapping must match exactly. Retained writer scopes, a different read
mode, changed legacy revision, unrecognized schemas and other gap reasons are
refused. Protected writer recovery retains its separate explicit workflow.

Under the existing lifetime OS lock, recovery atomically activates a strictly
newer source generation at the newly observed journal `NextUsn`. The old source
cursor, gap, inbox and coherence evidence remain retained and fenced; no database
reset or cursor jump inside the old generation is used. A crash before its anchor
is built can reopen the new generation. Interrupted or uncertain anchor work gets
another generation, never an invented successful cut.

A fresh subscription always requests a full byte audit after that subscription
boundary, even if a fallback audit just completed. Native availability is restored
only after a qualified fresh native namespace and successful journal observation.
An anchor alone remains metadata: it does not prove file bytes or a completed
profile synchronization. Existing missing-file grace, queue commits and remote
reconciliation checks still apply.

## Scheduling and resource limits

Each automatic restart is gated by a completed full audit. The first two failed
attempts use 2s and 4s delays. Repeated failures use a 5minute cooldown; 30s of healthy
tracking resets the streak. Cooldown does not keep a completed synchronization
session busy. Pausing, removing a mapping or disposing the service cancels and
joins delayed or active recovery work. Native generation history is capped at64
subscriptions and existing namespace/database quotas still apply; capacity and
ownership failures retain fallback rather than silently deleting evidence.

No recovery operation enlarges, recreates or resets the shared Windows journal.
Neither user source files nor profile preferences/credentials are rewritten by
the native recovery adapter.

## ETA

File verification can acknowledge a whole metadata batch at once. The progress
estimator learns its observed cadence instead of resetting warmup at every10s
pause. Sample time includes the complete interval, preventing a delayed burst
from looking instantaneous. Stale estimates disappear after an adaptive10–60s
silence; explicit network waiting, plan changes and retries still reset them.
The final remote-folder traversal keeps an unknown total and no numeric ETA.

## Verification

Focused tests cover source-generation fencing, retained gap/inbox evidence,
journal replacement, foreign identities/modes/writers, cancellation, history
capacity, interrupted and healthy native anchors, directory changes, replayed
queue commits and invalid future transfer cursors. Real-NTFS service tests check
the fallback audit plus fresh-subscription audit, subsequent file publication to
an isolated HTTP fixture and mapping-disable cancellation during backoff.

Production-index qualification uses private SQLite snapshots. It may read native
metadata of the actual roots, but changes only snapshot databases and makes no
production HTTP requests. Qualification of that metadata does not claim that the
installed production application has been updated or recovered.
