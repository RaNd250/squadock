# Verified portable ZIP update — normal-user qualification only

The current machine-wide Program Files client must **not** overwrite its protected
installation from a normal account. No UAC bypass, ACL weakening, hidden elevated
helper or Inno change is part of this route. Explicit immutable portable ZIP
downloads can be verified without modifying any install. The current public Beta6
lacks the complete payload inventory; a new independently reviewed initial
portable bootstrap is required. No same-version or older release is applied.

The fixed future normal-owner layout is separate from application settings:
`%LocalAppData%\SquadockPortable` with `App`, `Maintenance`,
`PORTABLE-BOOTSTRAP.json`, and `StartupAnchor.json`; user data remains at
`%LocalAppData%\Squadock`. The app and every managed file/directory are ordinary,
single-link, exact owner/SYSTEM private ACL, no reparse point/foreign content.
No arbitrary extracted folder or Program Files is adopted. The separate already
reviewed standalone `Maintenance\Squadock.PortableMaintenance.exe` is never
replaced by the app ZIP. It is an exact independent x64 PE product
`Squadock Portable Maintenance`; its independent reviewed SHA256 is in the
canonical bootstrap receipt:

```json
{"InstallId":"<guid>","OwnerSid":"<actual normal account SID>","MaintenanceExeSha256":"<reviewed lowercase sha256>","Baseline":{"Release":{"Version":"2027.1.12.0","Tag":"v2027.1.12.0-beta.6","ReleaseId":123,"AssetId":456,"ArchiveName":"Squadock-2027.1.12.0-Windows-x64-UNSIGNED-BETA.zip","ArchiveSize":123,"ArchiveSha256":"<sha256>","SourceCommit":"<sha40>"},"InventorySha256":"<sha256>"}}
```

Actual values must come from the verified immutable release transport and
independently reviewed initial portable bootstrap, not mutable/local guesses.
Beta6 shown for format only, it lacks required inventory.

Initial canonical `PortableStartupAnchor.Enroll(installId, exactBaseline)` is
distinct from a transaction. The bootstrap process creates this anchor only
after actual verified baseline closure. Before a new transaction, prepare an
exact full target `Target-<transaction Guid N>` from the approved immutable ZIP
and independently check entire canonical inventory/PE resource/source/version.
Durably write Pending startup anchor BEFORE publishing exact Prepared
`ApplyJournal.json`. Crash/missing journal is blocked, never a new enrollment.
No current files are overwritten. Startup requires exact initial Enrolled +
positive journal absence + baseline closure, or exact terminal journal/anchor
and closure; Pending, unknown or missing/torn blocks.

The unwired native `PortableFixedApplyStore.ApplyReviewedAsync` runs only from
the exact fixed normal maintenance executable with same owner, actual immutable
release revalidation, actual native global/local maintenance markers and
all-session client guard. Before every rename verify exact complete managed
tree (bounded canonical inventory, every file hash/path/ordinary identity/ACL,
x64 PE product/file/product version and exact BUILD-INFO source/version) and
positive destination absence. Recheck exact directory ID and full closure after
individual same-volume MoveFileEx rename. The two renames are NOT one atomic
transaction; durable canonical phase intent/confirmation ensures pending
startup blocks after interruption. Never delete previous/rejected content.
A stopped known failed offline health can restore only exact recorded prior;
unknown/unconfirmed health retains ownership and requires inspection.
Terminal journal then actual durable anchor advancement; a crash between stays
Pending.

Health boundary holds all exact published App files/directories with no-write/
no-delete sharing and checks actual complete hashes before execution. The
separate reviewed health runner may only create fixed normal app offline
self-test children; it passes an actual held exact suspended process handle
for the narrow all-session exception, which checks actual image, PID, session,
same normal primary token and no elevation. Any unknown process-tree completion
blocks finalization. A callback is not proof by itself: actual bounded process
job/exit proof and native fixture qualification remain required.

This source is not activated or dispatched. The portable initial bootstrap and
staging/maintenance launcher integration, native standard-user test with actual
PE/runtime/held process tree, startup guard and restart/recovery QA remain gates.
Do not enable CanApply or advertise automatic update until these pass.

## Qualification preparation APIs

`PortableQualificationPreparation.BootstrapReviewedAsync` creates the
positively absent fixed normal-user portable root from an explicitly approved
held immutable baseline ZIP plus separately independently reviewed standalone
maintenance executable stream/SHA256. It creates private ordinary exact paths,
extracts every expected member with locally generated ZoneId=3, verifies actual
full app closure/PE and maintenance exact x64 product, writes exact receipt and
distinct Enrolled startup anchor. It never launches either executable, overwrites
existing folders or changes Program Files. Unknown residue blocks future use.

`PrepareReviewedAsync` runs only from the actual fixed enrolled portable App
process and explicitly approved verified newer ZIP, exact initial receipt and
anchor, current whole app closure and reviewed maintenance. It serializes
normal-owner preparations, creates only exact new target directory/members,
retains ZoneId=3, revalidates immutable source and exact whole target. Pending
anchor is durable **before** Prepared journal; no current file changes and no
automatic launcher. `MayStartFixedPortable()` is the unwired actual startup gate:
nonfixed Program Files/other paths unaffected; fixed App requires complete exact
enrolled or terminal anchor/journal relationship and app closure, no pending,
extra files, missing state or active maintenance. Prepared/previous/rejected
copies cannot start as current app.

These ports are available for manually approved disposable qualification with
actual normal account and inert exact A/B x64 app PE resources. The initial QA
host can bootstrap from reviewed inert ZIP A, the actual installed inert A
process can prepare exact inert B then voluntarily exit, and distinct fixed
normal maintenance can perform the real rename/journal transaction with actual
bounded inert health job; success/failure rollback cases run on separate fresh
normal-account roots. Production dispatch and automatic CanApply remain off.

### Disabled normal-user handoff source

The separate fixed-root dispatcher is not enabled. The normal app may offer an
apply confirmation only when the explicit runtime gate and verified current
enrolled portable layout are both eligible. It uses a one-shot current-user
named pipe with kernel-reported peer PIDs, held actual normal app/maintenance
process handles, matching owner/session and exact reviewed fixed executable,
and canonical challenge binding to the prepared journal. The helper independently
revalidates immutable source through the GitHub API and the complete held
closure, requires the final consent frame, clean EOF and the original app's
actual voluntary normal exit zero within 45 seconds. It never force-closes the
client or runs elevated. Unknown result leaves Pending blocked for explicit
inspection; do not silently retry or clear state. If the UI observes changed
party/session/idle state after the final intent, it must leave the app open
through the helper's bounded wait, and only then allow unrelated normal close.
Normal startup contains a gate wired behind the same disabled runtime flag.
Preparation is still for the first enrolled baseline only; future terminal
journal rotation needs its own reviewed retention policy. Actual native
handoff, maintenance bootstrap/health and real product integration remain
qualification requirements, not released behavior.
