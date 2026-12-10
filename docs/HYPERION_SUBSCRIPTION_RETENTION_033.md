# Hyperion 0.3.3 — bounded native subscription history

The optional Windows change reader previously retained every subscription
generation. JournalGap or uncertain directory observations could therefore
exhaust its 64-subscription budget even after a successful full synchronization.
Watchers and periodic verification continued, but native acceleration fell back
with `SubscriptionCapacity`.

## Policy

- Hard admission ceiling: **1024 subscriptions**. Writers retain their existing
  ownership, evidence, database, inbox and WAL admission checks.
- Read-only maintenance starts after a successful full audit. Before allocating
  a new subscription it also runs at **255 existing records**, so the first
  attempt is no later than admission of record **256**.
- Retain the certified generation and its **two predecessors**, plus any newer
  unverified generations. Retain only two small supersession diagnostics and one
  current verification certificate. There is no growing archive.
- Each deletion uses bounded, persistent retirement phases and exact keys.
  Interrupted maintenance resumes after restart; existing byte counters and
  physical disk/WAL admission remain in force. Freed SQLite pages are reused;
  the application does not run a disruptive automatic VACUUM.

## What permits retirement

The scheduler binds each byte audit to the same native subscription attempt that
preceded enumeration. It first commits the successful full audit in the durable
queue. The reader then verifies its live owner, exact root incarnation and
binding, active namespace/coherence, revision, gap epoch and clean native cut.
All previously observed dirty paths must already have reached the durable queue
checkpoint, and the exact completed audit epoch must still have no pending work.
Cancelled, deferred, restarted or superseded audits cannot issue a certificate.

An older, inactive read-only generation inside that certified cut is explicitly
closed as `SupersededByVerifiedAudit`. Old native UNKNOWN scheduling observations
are superseded by the verified current baseline; they are not relabelled as
successfully replayed operations. The old gap reason and observation-row count
are retained in bounded diagnostics. Current/new unverified generations are not
removed by age or by capacity pressure.

Business UNKNOWN originals, upload checkpoints, recovery receipts and the DAV
operation queue have a separate lifecycle and are never cleared by this reader.
The presence of writer, projection or parent-reconciliation modules prevents
automatic reader retention. Unknown retention formats, foreign bindings, active
graphs and ownership changes also refuse deletion. The existing full-audit and
retry/cooldown fallback remains; capacity exhaustion never silently drops work.

The change does not reset or resize the shared NTFS journal and does not change
source files, profile settings, encrypted connections, exclusions or startup
choices. Historical release reports retain their original observations.

## Verification

The acceptance suite covers the 255/256 cleanup boundary, hard 1024/1025 ceiling,
unverified audit fences, cancellation, queued edits, disabled roots, epoch
changes, native gaps, exact binding and format refusal, active-graph and foreign
consumer protection, bounded diagnostics, restart during phased retirement and
SQLite counter consistency. A real NTFS case performs **1025 replacements**,
first accumulating 256 unverified subscriptions, then verifying bounded
retirement and subsequent changed-file delivery. Exact run results are recorded
in the release execution plan and `.history`; this description alone is not a
PASS receipt.
