# Hyperion 0.3.5 — bounded native catch-up

The 0.3.4 current-outside witness prevents verified unrelated hard-link events
from replacing a native subscription. Its original one-prefix-per-poll pacing
was insufficient for a large inherited UNKNOWN tail: a two-second pause after
each successful 512-record prefix let continuing volume traffic outgrow the
acknowledged prefix. Recapturing the journal after every ordinary suffix page
also ingested the two readers' own SQLite writes.

## Progress and ownership

Each poll now advances at most eight independently committed prefixes. Each
prefix retains the 512-observation, 128-identity, native alias and receipt bounds.
Actual progress returns `Advancing` and schedules another poll after 25 ms;
an unstable native witness returns `Verifying` and retains the two-second wait.
Cancellation and root removal still join the owned tasks and native handles.

Only prefixes with new hard-link identity claims need the additional native
capture and applied cut. Ordinary retained suffixes validate the already
captured/applied poll boundary, current root and live journal continuity without
recapturing SQLite's own activity. Later OS observations remain for the next
normal capture. Native alias validation, terminal deletion evidence, inside and
scoped namespace rejection, owner/revision/gap fences and the strict writer
classifier are unchanged.

The pure read-only adapter can also retire an applied duplicate inbox page
before membership is qualified. The original UNKNOWN payload and hash remain
in coherence storage with their exact disposition; dirty paths, checkpoints
and uncertainty remain intact. The existing retirement primitive verifies all
keys, hashes, counters and unapplied-consumer pins. Writer, projection and parent
reconciliation modules, incomplete namespaces and unknown formats refuse this
maintenance. A bounded 32-page pass prevents a large duplicate tail from making
one retirement turn unbounded. This is not UNKNOWN supersession: final optional
UNKNOWN retirement still requires the successful durable byte audit.

The ordinary strict writer pump keeps its separate anchored-only retirement
entry. Only the legacy incremental reader selects the bounded read-only entry;
its binding, format and consumer guards remain mandatory.

## Qualification

The explicit private-volume CI lane includes sustained foreign traffic with two
native readers, not merely a quiet finite burst. Both readers must catch the
continuing input without replacing subscriptions and must deliver real inside
edits to the durable sink. The exact-duplicate test checks that uncertainty and
dirty data survive pre-qualification inbox retirement. Earlier alias-race,
terminal-suffix, cancellation/restart, corruption, file-ID-width and writer
safety cases remain mandatory.

`HYPERION_RETAINED_EXTERNAL_CATCHUP` is a separate opt-in local lane. It consumes
explicit private snapshots made with SQLite's read-only online backup API,
replays disposable copies against the actual native roots, preserves the input
snapshot hashes and generations, and makes no production HTTP or source-content
writes. Its absence is NOT_RUN, never a fabricated archived-input PASS.

Actual counts, timings, signed package identities, publication and local
all-profile preservation results are recorded in `.history` and the release
execution plan. Production availability must be observed separately; successful
copy replay alone does not claim production recovery or a full server-byte E2E.
