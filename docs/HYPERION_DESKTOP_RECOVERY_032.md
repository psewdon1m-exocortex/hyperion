# Hyperion 0.3.2 desktop recovery

This patch addresses three independent desktop failures observed after the
Neptune-to-Hyperion migration. It does not change the server protocol, enrollment
identity, encryption keys or SQLite schema. Release qualification is recorded
separately; this design document is not a native acceptance receipt.

## Existing profile location

Windows can redirect individual LocalAppData directories differently depending
on the launching process. A literal logical/physical path comparison could reject
an unchanged directory. The guarded lease now binds its initial resolved name
and native volume/file/creation identity and revalidates both names and ancestors.
Rename, replacement and reparse points still cause refusal.

A bounded first-launch discovery selects one existing canonical Hyperion root
before considering legacy data. Multiple canonical roots are refused. The small
user-home locator stores separate native bindings for the canonical root, legacy
source and migration control directory. They need not be physical siblings.
Read-only health/profile probes do not write this locator. A missing bound root
does not silently create replacement state. A committed migration journal is
read through a verified alias without rewriting its historical bytes. Spool
aliases are constrained to the same profile and expected layout.

Back up the locator and the entire separately bound data/recovery graph, including
WAL files, credentials, original migration input, marker and migration journal.
The locator is not a backup. Existing package-cache data remains in place and
must survive package-cache cleanup or launcher removal. Rebinding after a deliberate
restore to a new native directory identity requires an explicit recovery decision.

## Native read-only history

The legacy identity-only change reader now counts namespace and coherence
candidates per subscription generation. Global byte limits and the retained
generation limit remain enforced. Bounded maintenance retires only superseded,
unpinned metadata of its own current reader. Writer graphs, cursors, inbox data,
archived gaps and unresolved UNKNOWN rows are preserved. Tests cover repeated
replacement beyond sixteen generations and unresolved rows with a stale summary
counter. A journal gap still requires a complete byte audit.

## Publisher trust

The installer offers an unchecked, explicit per-user trust option. Only full-UI
Finish with that choice calls the installed executable's fixed enrollment mode;
silent install, repair without the choice and uninstall do not enroll trust.
The helper verifies its own default Windows signature, pinned certificate DER,
validity and code-signing usage before adding that certificate to CurrentUser/Root.
It then verifies through a fresh process to avoid a stale chain cache. It never
changes LocalMachine/Root or disables WinVerifyTrust. Windows may still require
its standard manual security confirmation. There is no public-CA or SmartScreen
reputation claim. Signature errors identify the exact Windows result.

## Qualification required before publication

The 0.3.2 helper also records the recognized default-profile autostart and
desktop-shortcut choices in its durable MSI recovery journal and passes both
explicitly when restoring the previous MSI. It refuses an unfamiliar startup
command instead of replaying arbitrary registry text. Earlier helpers did not
record these choices: a failed automatic update run by the published 0.3.0
helper was observed to preserve all profile files but reset both Windows
integration choices. Installing 0.3.2 with its MSI avoids using that old apply
implementation. The old helper's behavior is not a passing rollback claim.
Already published helper bytes are not changed by this release.

Qualify source tests, one exact signed payload in ZIP and MSI, native install,
installed update, preserved profiles/settings, denied direct downgrade and
controlled rollback. Include genuine published 0.3.0 and the retained 0.2.5 bridge
where affected. Reverify exact public hashes, manifest signatures, latest/tag
identity and the installed local version after publication. A targeted rerun
does not erase an unexplained full-suite failure. Existing unavailable archival
inputs retain their separate NOT_RUN dispositions.
