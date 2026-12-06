# Neptune 0.2.4 integration

This release integrates the final Folders/Settings/theme/tray/dialog changes from
the retained UI development copy onto the accepted 0.2.3 runtime. The eight
original UI/test inputs had the same Git base contents on both branches. Native
JournalGap generation recovery, audit fences, cancellation and adaptive ETA stay
on the 0.2.3 implementation; duplicate ETA files are not reapplied.

New folders are persisted paused, including when the profile is connected and
synchronization is globally enabled. Configure exclusions first, then explicitly
enable that folder. Existing enabled folders retain their state. Exclusions accept
root-relative file/subfolder prefixes and full descendant paths, with file/folder
pickers. Full paths are stored as relative prefixes; the root itself, a sibling,
another drive and relative traversal are refused. The source is not modified.
Saved nonempty exclusions give the folder's Exclusions card the accent color.

## Product and release boundaries

From **0.2.4 onward Neptune publishes Windows MSI and portable ZIP only**. Servitor
owns Linux host backup and its future packages. Portable Core and legacy Linux
compatibility tests remain in Linux CI, while fresh standalone Neptune Linux
payload publication is explicitly retired for these tags. Signed historical
Neptune releases through 0.2.3 retain their mandatory Linux/Windows inventory and
remain verifiable. A new Windows-only release requires exactly eleven payload,
manifest, checksum, signature and public-key assets, plus its final qualification
report. Both Windows manifests must be genuinely signed. No Linux artifact is
silently omitted from a legacy release.

The native Windows admission remains bound to exact published bytes. The generic
release workflow retains its fail-closed native readiness gate. The selected
candidate is published once through the qualified metadata branch after source
CI, isolated installation/upgrade/rollback/trust and current GUI acceptance.
Public prerelease downloads and the same-run final report precede stable/latest
promotion. UI acceptance/waivers from 0.2.3 are not inherited.

## Coordinated dependency decision

- **Kernel 0.4.0**, exact source
  `3dff6a49d4be5b6ef1996079eb37293f4e4a01cc`, replaces the older Kernel contract
  checkout in Neptune's release qualification. Its Windows outdoor discovery,
  service policy, bootstrap, machine enrollment and original-principal permission
  behavior are checked on an isolated copy. The additional Servitor test verifies
  the new repository grant, one-time migration and preservation of later operator
  restrictions. This approves these integration contracts, not every Kernel
  subsystem or a production Kernel upgrade.
- **Servitor 0.6.19** retains the verified pins and compatible historical
  `updater-v0.6.19` tag. No machine credentials or live Kernel Register values are
  migrated by this Neptune release.
- **Saturn 0.2.19** has green source/release qualification. Its GitHub `latest`
  marker is synchronized independently; package bytes and signatures are retained.
- Gryphon qualification, full Pluto native CI and owner-held Perimetr/Mastermind
  releases remain separate work. Their unfinished checks are not promoted to PASS.

The release execution plan and `.history` hold the actual checks, exact candidate
identity and remaining steps. A successful source test is not an installed-client,
GUI or production synchronization claim.
