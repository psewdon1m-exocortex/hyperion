# Hyperion 0.3.4 — external hard-link events

The Windows read-only USN adapter previously treated any `HARD_LINK_CHANGE` on
its NTFS volume as root membership uncertainty. The scheduler then invalidated
its subscription and required a complete audit, even for unrelated projects.
The strict historical writer classifier remains unchanged: an outside parent
alone cannot prove absence, because a writer opened outside may create an
inside hard link while its USN record still names the outside parent.

## Native qualification

The optional legacy reader now qualifies a separate **current outside cut**.
It opens the exact native file ID on the bound volume, enumerates and pins all
hard-link names and their parent paths, and rejects any current inside alias.
It revalidates file IDs, volume, link count, file USN, actual root identity and
journal continuity after capturing and applying a fresh native boundary.
`ERROR_INVALID_PARAMETER` is not evidence of deletion: an absent retired file
ID requires the retained, hash-validated terminal `DELETE|CLOSE` record.

A classification prefix handles at most 512 original observations and 128 hard-link identities;
individual files retain the existing 256-alias and total 4096-alias bounds.
Current deletion witnesses may use the exact last terminal record from the
already applied suffix, even when it follows the smaller acknowledged prefix.
This prevents a large create/delete burst from stranding an absent ID; it never
classifies or acknowledges the remaining suffix without its own checks.
Larger backlogs advance durable prefixes in later polls. A transient competing
writer defers qualification without replacing the subscription. The scheduler
reports verification in progress while folder events and periodic audits remain
enabled. Known inside IDs, new inside aliases, scoped namespace transitions,
unsupported/corrupt evidence or foreign consumers retain conservative fallback.

Dirty paths must reach the durable queue before their transfer checkpoint can
advance. Cancellation or restart replays pending work on the same owned
subscription. Root/journal/revision/gap changes fence the witness. No shared
journal is reset or resized and no other project's processes or files change.

## Evidence and bounded retention

The singleton `incremental_reader_external_cut` stores only the latest bounded
current witness, its audited watermark and a retired-observation count. Original
UNKNOWN dispositions remain UNKNOWN; qualification does not invent historical
Outside, a byte baseline, a writer cycle or deletion authority.

Only a successful durable full byte audit on the same native attempt, with a
qualified anchor and drained dirty-path handoff, permits bounded retirement of
covered optional hint observations. Exact hashes, UNKNOWN dispositions, inbox
pins, the latest replay window and all counters are checked. Writer/projection/
parent-reconciliation modules and unknown formats refuse this maintenance.
Business UNKNOWN records, profiles, encrypted connections, settings and recovery
checkpoints have a separate lifecycle and are retained. Freed SQLite pages are
reused; no automatic VACUUM or archive is introduced.

## Compatibility and verification

This is a Windows Hyperion release. Servitor remains the Linux host agent.
The native NTFS suite is an explicit additional Windows CI step on its private
volume; ordinary `Lane!=Live` tests remain separate. Cases cover concurrent
inside edits, 140 foreign identities, cancellation/restart, inside-alias races,
terminal deletion, both native file-ID widths, bounded audited history, corrupt
formats/hashes and foreign consumers. Actual run counts, exact signed artifact
hashes, upgrade receipts and release status belong to the release execution plan
and `.history`; this document alone does not assert PASS.

The extra reader table is optional scheduling metadata. Restoring the preceding
binary preserves profiles and business state; an older reader may conservatively
request a fresh audit because it cannot consume this current-outside witness.
