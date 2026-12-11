# Native backlog qualification and diagnostics (0.3.8)

Some ordinary NTFS files return `ERROR_NOT_SUPPORTED` from
`FindFirstFileNameW`, including a pnpm-store identity reproduced in both retained
production reader databases. Earlier clients retried that same prefix and showed
only “verifying native change tracking”. Reading the volume journal was still
advancing; that did not mean the qualification boundary was advancing. Folder
events and periodic full verification remained available.

The reader now queries the complete native `FileHardLinkInformation` list on the
held file handle. Its bounded parser validates counts, character lengths, entry
offsets and single-component names. Each returned parent is opened by native ID
and checked against the same volume and ordinary non-reparse directory policy.
Ancestry guards remain held until the whole witness ends. All aliases are opened
and checked against the original file identity, complete link count and current
USN; an alias inside the watched root still refuses an outside witness. Shared
parent guards are reused only while held, never as an unprotected path cache.

One NTFS file may have up to 1024 names (the original plus 1023 additional hard
links). A witness still holds at most 4096 aliases and 128 file claims.
The expanded per-file budget is an explicit read-only-hint policy; guarded
writers retain their prior 256-alias limit and full-membership fallback.
When several foreign files exceed its combined alias budget, the reader reduces the
ordered qualification prefix instead of discarding a valid subscription. Each
poll observes a finite witness boundary once; subsequent prefixes validate
continuity and their live witnesses without repeatedly ingesting the reader's
own SQLite feedback. New events remain beyond the cursor for the next poll.

Neither native metadata nor an outside witness authorizes server deletion or a
guarded write. Original UNKNOWN records and their digests remain unchanged.
History retirement still requires a successful durable byte audit. Genuine
journal gaps, inside membership, invalid identities and unavailable native
membership require verification; they are not silently accepted as outside.

The footer distinguishes catch-up, waiting, required full verification and an
active native reader. Activity persists transitions, bounded progress samples,
phase, refusal code, Win32 error where applicable, captured/qualified USN and the
remaining journal-observation count. These observations are not a count of
distinct user files. Lack of qualification progress becomes an explicit warning;
recovery clears the native footer. Reporting works while foreground sync is idle
and does not replace foreground file-progress ETA or its errors.

Regression coverage includes accumulated foreign events with an inside edit,
interruption/restart without a subscription replacement, long aliases, a combined
high-link-count budget, unsupported membership, malformed native lists, durable
dirty-path acknowledgement and background Activity persistence. Existing race,
inside-alias, terminal-deletion, evidence-format and writer-authority checks stay
mandatory. Private retained-copy replay complements synthetic NTFS qualification;
its production input snapshots remain immutable.

Profiles, settings, credentials, source folders, startup choices, migration and
recovery data retain their existing identities. Saturn 0.2.22 remains compatible;
no server or Kernel Register change is required. Linux host backup remains in
Servitor.

Native contracts: [FILE_LINKS_INFORMATION](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/ntifs/ns-ntifs-_file_links_information),
[FILE_LINK_ENTRY_INFORMATION](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/ntifs/ns-ntifs-_file_link_entry_information),
[CreateHardLinkW](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-createhardlinkw).
