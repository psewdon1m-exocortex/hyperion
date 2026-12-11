# Hyperion 0.3.7 Exact mirror

Folders has a compact fourth square action, Exact mirror, with its own icon.
The setting belongs to each mapping and is saved in SQLite. New and existing
mappings default to enabled, as explicitly requested by the owner. Migration
does not enable a paused folder; a saved opt-out survives initialization and
restart. Default mappings keep their existing incremental queue identity;
changing the setting fences work with the previous cleanup policy.

During ordinary synchronization, a complete local audit defines the target
tree after exclusions. Exact mirror moves excluded server copies and entries
that exist only on Saturn to Saturn Trash, including direct Saturn uploads.
Local source files are never deleted. An excluded resumable upload is cancelled
before cleanup so it cannot commit a late excluded copy. With Exact mirror off,
excluded uploads and copies remain preserved and cleanup only selects known
missing files with the last synchronized ETag observed in the remote listing.
It does not remove whole remote-only collections in that mode.

Partial, denied, unstable or failed observations do not authorize cleanup.
After complete remote enumeration, Exact mirror revalidates local membership
before its first DELETE. New foreground work yields cleanup before the next
mutation. Existing disappearance grace, mapping cancellation/join, origin and
child-path validation, bounded remote enumeration, device authorization and
Saturn deletion budgets remain active. An authoritative exact mirror can become
empty and can move more than the ordinary legacy mass-deletion threshold to
Trash. This is the requested exact-mirror policy, not an incomplete-scan bypass.

The first successful full ordinary audit after upgrade can therefore move
previously preserved excluded copies or server-only files to Trash. Disabling
the setting preserves those copies on subsequent audits; it does not restore
items already in Trash. Protected Synchronization retains its separate reviewed,
ownership-bound deletion rules; this setting does not bypass its approval path.

Saturn 0.2.22 already supplies the required scoped WebDAV and Trash operations.
No Saturn source change, new server release or Kernel Register change is needed.
Linux host backup remains in Servitor. Existing 0.3.6 connection diagnostics and
native journal safety remain part of the required regression suite.

Release evidence, independently verified CI receipts, exact signed installation
and update qualification, and local all-profile preservation are recorded in
the main release execution plan and `.history`, separately from this contract.
