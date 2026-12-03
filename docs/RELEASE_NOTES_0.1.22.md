# Neptune 0.1.22

Legacy Windows mirrors prioritize unfinished or older confirmed passes after an
interruption, including across application restart. Verification of unchanged
files and remote folders has explicit status text; recovery is shown only for a
pending retained upload. Phase transitions no longer leave an old footer behind.

Legacy resumable upload completion has a finite five-minute response budget for
the server's stored-file verification and publication. Other control requests
keep their 30-second deadline. Cancellation, original-byte retention, SHA/ETag
checks, profile identity, exclusions and periodic reconciliation remain intact.

This release does not claim a storage throughput improvement. A completion that
exceeds its budget remains recoverable. Profiles and settings are preserved by
the installed upgrade; new signed release bytes require their own native and
publisher admission before publication.
