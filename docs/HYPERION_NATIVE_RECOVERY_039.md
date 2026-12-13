# Native observation races and recovery (0.3.9)

The 13 December production report showed OBSERVER's native reader disabled by
`InvalidDataException`. The existing Activity event retained only the type, so
the original exception site cannot be recovered. Its SQLite quick check and all
16,427 retained observation hashes passed; this does not prove a complete
server-side byte audit or identify the original exception.

A separate reproducible defect exists when a hard-link count changes between
the identity read and the native parent/name query. A complete valid list with
a different count formerly raised `InvalidDataException`, stopping the worker.
The parser now validates the entire returned list before reporting that count
change as a retryable `HardlinkChangedDuringProof`. Truncated, malformed,
ambiguous and escaping lists remain invalid. Each retry opens and validates a
new current witness, including identities, link count, USN and ancestry guards.
An inside alias requires a full verification; it never qualifies as outside.

Native failure diagnostics retain the phase/operation, reason, exception type,
HResult and bounded message. Desktop Activity applies its existing secret,
URL and control-character redaction and retains its 100-entry limit. Failures
of retained state or native response formats require diagnostic review and
leave native acceleration disabled; neither state nor UNKNOWN is cleared.

Transient I/O, explicitly retryable Win32 errors and supported journal gaps
request a fresh full audit before retry. An audit completed before the failure
cannot authorize restart. Existing bounded delays (2s, 4s, then 5 minutes) apply;
folder disable/removal cancels and joins recovery. A new attempt resets the
progress monitor. Recovery scheduling, restart and success are persisted.

The Overview headline, status colour and tray distinguish completed
synchronization from pending/unavailable native acceleration. Folder events
and periodic verification remain live during native recovery.

Regression scope includes valid count growth/shrink, malformed lists, a real
NTFS count change between reads with an outside or inside alias, repeated
races with an accumulated queue, rejected durable handoff, restart, inside
edits, audit-gated recovery, retained format corruption, diagnostic persistence
and recovery presentation. Native tests require an owned private NTFS journal;
they never change the journal of the user's source volume.

No original production failure stack is claimed. The reproducible race and
the diagnostics/recovery defects are fixed independently of that uncertainty.
