# Hyperion 0.3.6 connection diagnostics

An internet connection does not establish that a specific authenticated Saturn
request succeeded. Earlier admission exceptions and background probes collapsed
several distinct failures into `Waiting for network`, hiding the cause from
Activity even after hours of periodic retry. The historical cause cannot be
reconstructed from that old text alone.

The recovery coordinator now keeps a bounded immutable failure description.
Admission retains it instead of replacing it with a generic exception. Explicit
DNS/other route states replace old states; ordinary OS change hints retain the
last concrete cause and the existing server Retry-After boundary. Cancelled or
superseded probes cannot publish a late result.

The display and saved Activity distinguish HTTP status (including 401/403/407,
408,429 and5xx), DNS, TLS, proxy, connection/socket errors, control versus idle
timeouts, and invalid recovery responses or local configuration/access errors.
Context identifies Kernel discovery, Saturn enrollment, heartbeat, preferences,
DAV or synchronization. It includes a method and sanitized host where a request
is available. A semantic failure is never described as proof of internet loss.

Background probe failures, authenticated probe success and completed connection
recovery are dispatched to the desktop and saved atomically with Activity.
Probe success means admission can resume; it does not claim files are synced.
Repeated identical diagnostic entries are limited to one per five minutes in
the UI, while the latest displayed cause is always updated. Changed causes and
recovery transitions are retained immediately. Existing bounded Activity
retention remains in force; no additional archive or growing log is created.

Descriptions use closed classifications, numeric HTTP statuses, exception type,
transport/socket enum and a query/userinfo/path-free host. They do not copy raw
exception messages, response bodies, request paths, query strings, headers,
credentials or tokens. Known application deadline/validation literals may select
a more precise closed code. Existing UI credential/control-character redaction
still applies. Diagnostic subscribers cannot turn a successful authenticated
probe into a network failure or hold the route lock through UI dispatch.

Retry-After, authenticated recovery, cancellation, durable pending operations,
write admission, native hard-link safety and retained profiles remain required.
Tests include classification/redaction, preserved cause across admission and
route storms, stale probe fencing, callback failure isolation, real WPF Activity
and tray projection, and persisted failure/recovery events across profile reopen.
Exact installer, signed artifact, public release and local preservation results
are recorded separately in `.history` and the release execution plan. No past
outage is retroactively marked diagnosed or fixed by a successful current probe.
