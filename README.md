# Hyperion

Windows client for synchronizing selected folders through Saturn.

**Exocortex status** · Production core

[Documentation](docs/README.md) · [Releases](https://github.com/psewdon1m-exocortex/hyperion/releases)

Hyperion is the Windows synchronization client for Saturn, formerly Neptune.
Version **0.3.15** supports [sync delay](docs/INCREMENTAL_SYNC.md#sync-delay) with
protected small-file batches, reduces repeated Kernel discovery, honors rate
limits and rebuilds exhausted read-only indexes while retaining old evidence.
Version **0.3.14** keeps pending upload recovery consistent when another transfer
finishes during a folder check. Already confirmed uploads are skipped safely.
Version **0.3.13** lets protected synchronization reopen and clean up small-file
batches in Windows profiles with long paths.
Version **0.3.12** keeps the first folder check independent of later edits,
joins policy changes before profile shutdown and avoids retry warnings when
a folder is paused. See [Sync delay](docs/INCREMENTAL_SYNC.md#sync-delay).
Version **0.3.11** adds an optional per-folder sync delay for ordinary Windows
synchronization. Each changed path waits for its own quiet period before transfer.
See [Sync delay](docs/INCREMENTAL_SYNC.md#sync-delay).
Version **0.3.10** supports up to one million paths and 256 MiB of path
accounting per profile for incremental work and full verification. The WebDAV
mirror inventory has the same limits per folder.
See [incremental synchronization](docs/INCREMENTAL_SYNC.md).
Version **0.3.9** retries coherent hard-link count races, reports exact native
failure phases, and gates recoverable worker restarts on a fresh full audit;
see the [native recovery policy](docs/HYPERION_NATIVE_RECOVERY_039.md).
Version **0.3.8** repairs native hard-link qualification on accumulated queues
and reports its actual progress and refusal reasons in the UI and saved Activity;
see the [native backlog policy](docs/HYPERION_NATIVE_BACKLOG_038.md).
Version **0.3.6** shows and persists specific connection/recovery failures,
including HTTP status, DNS/TLS/proxy/socket errors, deadlines and the affected
operation; see the [release](https://github.com/psewdon1m-exocortex/hyperion/releases/tag/hyperion-v0.3.6)
and [diagnostic policy](docs/HYPERION_NETWORK_DIAGNOSTICS_036.md).
It retains the [bounded native catch-up policy](docs/HYPERION_NATIVE_CATCHUP_035.md).
It retains the [external hard-link qualification policy](docs/HYPERION_EXTERNAL_HARDLINKS_034.md).
It retains physical profile-root binding, bounded native-reader history recovery
and publisher-trust enrollment; the accepted 0.3.0 migration baseline remains
recorded in the readiness document.
Its source, signed artifacts, migration checks and acceptance limits are recorded
in [current readiness](HYPERION_DEPLOYMENT_READINESS.md).

The supported upgrade starts at the genuine **Neptune 0.2.5 bridge**. Kernel
0.4.1 and Saturn 0.2.20 supply the compatible discovery and wire contracts. Linux
host backup belongs to [Servitor](https://github.com/psewdon1m-exocortex/servitor).
No new Hyperion Linux distribution is published. The renamed Hyperion.Linux
project and retained Linux templates are compatibility test inputs, not a new
host-agent deployment. Original Neptune reports and signed releases retain their
original identities; [the former README](legacy/neptune/docs/README.md) is archived.

## Install and migrate

Use the verified MSI for an installed client, or the verified portable ZIP for a
portable client. Do not unpack a ZIP over an MSI-managed installation. The MSI
offers an installation directory, Start-menu and optional desktop shortcuts,
autostart, optional interactive launch and an unchecked publisher-trust option
for this Windows user. First trust enrollment may require Windows confirmation;
certificate validation stays enabled. Unattended installation does not
launch the application. A clean installation uses
`%LOCALAPPDATA%/Programs/Exocortex/Hyperion`. Upgrading Neptune0.2.5 retains the
registered installation directory, including a legacy directory named Neptune;
this is part of the signed bridge contract, not a second portable installation.

Close old installed, portable and development Neptune writers for this Windows
account. The first normal Hyperion start moves the logical profile layout to
`%LOCALAPPDATA%/Hyperion/profiles/<profile>` using a verified copy and atomic
activation. The main database becomes `hyperion.db`; profile IDs, preferences,
connections, DPAPI credentials, exclusions, Activity, source/device/root IDs,
pending originals and UNKNOWN states are retained. Watched source folders do not
move. The Windows account must remain the same for CurrentUser DPAPI.

All profiles are migrated together. The original Neptune tree and independent
backup remain intact. `%LOCALAPPDATA%/Hyperion.migration/journal.json` records the
durable phases; the permanent marker under the old Neptune profiles blocks the
0.2.5 bridge before profile access. Interrupted migration resumes before writers
open. Unknown markers, independent conflicting Hyperion data, changed originals,
missing migrated databases or insufficient physical copy space cause refusal,
not an empty replacement, implicit merge, credential reset or discarded work.

Existing local spool fields can contain old absolute profile paths. Verified
read-time aliases resolve only those fields of active canonical profile databases
to the same copied bytes. Stored intent hashes, receipts, operation IDs and
historical database rows are not rewritten to rename the client. Archive database
reads keep their original interpretation. Owned per-profile startup commands are
migrated resumably; foreign/development commands are not overwritten.

See [the complete migration and recovery contract](docs/HYPERION_MIGRATION.md).
For existing profiles visible through packaged AppData, see the
[0.3.2 recovery and update contract](docs/HYPERION_DESKTOP_RECOVERY_032.md).
The shared user-home locator binds the existing physical profile graph; it does
not move data or create an empty replacement. For the first update from0.3.0,
prefer the MSI: its immutable old helper cannot inherit the new rollback-choice fix.

## Discovery, trust and synchronization

The canonical repository is [psewdon1m-exocortex/hyperion](https://github.com/psewdon1m-exocortex/hyperion).
Keep both `repositories.neptune.url` and `repositories.hyperion.url` in Kernel
Register pointing through their open Volt references to this repository. Existing
Neptune Outdoor credential kinds remain unchanged. New connections use Hyperion
Outdoor credentials; editing an existing connection retains its kind. An auth
401/403 never permits a fallback to another key, repository or unrestricted data.

The client explicitly requests `hyperion-sync/1` on Saturn sync routes. Its known
public alias normalizes to the existing internal binding so signed intents,
root/device identity, cursors and saved receipts do not fork. Other binding
fields still compare exactly, and unknown protocols are refused. Synchronization
remains one-way local-to-Saturn; remote changes never overwrite watched files.
Incremental changes, nonoverlapping background verification, safe folder removal,
native JournalGap recovery, persisted Activity and phase-aware ETA remain active.
Protected synchronization is opt-in; its saved free-space reserve is inactive in
ordinary mode. User preferences are preserved, not reset during migration.

New release tags are `hyperion-vX.Y.Z` starting at0.3.0. MSI/ZIP, manifests,
payload evidence and `hyperion.pem` form one exact signed release family. The
publisher key remains DBD1; renaming its public file does not rotate the key.
Existing self-signed Authenticode trust and RFC3161 timestamps are retained; public
CA trust or SmartScreen approval is not claimed. Never create a replacement
repository under the vacated Neptune name: old redirects and signed assets are
part of retained recovery. [Bounded legacy exceptions](docs/HYPERION_LEGACY_COMPATIBILITY.md)
are compatibility contracts, not new product branding.

## Build, tests and release

Build with the pinned .NET SDK using `dotnet build Hyperion.slnx -c Release`.
Portable Core tests run on Linux; Windows CI runs the full non-Live Core suite on
an owned private NTFS/USN volume, plus Hyperion.Windows.Tests and MSI authoring.
Canonical test environment variables use `HYPERION_`. Do not use the shared host
journal as a substitute fixture. Live qualification is separate. Existing
archival NOT_RUN cases retain their explicit dispositions and are never PASS.

Run `scripts/test-hyperion-release.py`, existing packaging/verifier checks and the
[seven-area pre-push gate](.github/pre-push-gate.json). Native admission requires
the authentic signed Neptune0.2.5 installer/helper, real Hyperion MSI/portable
payloads, read-only prewriter health, forced rollback, all-profile preservation,
interrupted migration recovery, startup/shortcuts and current signed GUI checks.
Synthetic future-name fixtures from stage1 do not qualify Hyperion0.3.0.

Every final release requires the pinned Part12 catalog, exact source CI, existing
publisher signatures, anonymous payload verification and a same-run final report
before stable/latest. Historical Neptune verifiers are retained under legacy;
their original signed identities remain required, not rewritten into Hyperion.

Documentation authority is [Part00](https://github.com/psewdon1m-exocortex/general/blob/main/PART_00_SYSTEM_UNIFICATION_SPECIFICATION.md),
[Part05](https://github.com/psewdon1m-exocortex/general/blob/main/PART_05_CI_RELEASES_AND_LOCAL_UPDATES.md),
[Part06](https://github.com/psewdon1m-exocortex/general/blob/main/PART_06_UNIFIED_ACCEPTANCE_CHECKLIST.md)
and the applicable Parts. Local project documentation does not override them.
