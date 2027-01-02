# Application ZIP updates (no installer)

Startup checks remain read-only and optional, independent of Launch Squadock
with Windows. The update notice displays the newest public Windows release
version, plain release notes, and the canonical release page. In-app beta preparation
is available only for an immutable full beta ZIP with a verified release asset digest
and immutable source tag commit provided by the release identity policy. A
mutable/missing-digest release (or a stable release in this beta-only path) is view-only. A GitHub digest is not a publisher
signature: the UI explicitly discloses this distinction.

The user must first click Prepare app update and affirmatively choose Download
and verify ZIP in a default-Cancel dialog displaying the exact version, ZIP
filename, size and digest. No startup or background auto-download. Preparation
requires fresh affirmative bridge account/party status, matching session,
explicit inactive party, no microphone/speaker/recording/finalization, no user
operation or unsent draft, non-minimized visible window. Unknown, stale,
changed, busy, opt-out or window close cancels, never ends voice or sends a
message. A user can cancel manually and there is no automatic retry.

The approved ZIP is downloaded into protected-by-current-user private local
staging and its complete payload inventory is inspected. A verified ZIP can
be revealed in Explorer only by explicit click; the app never executes it.
No installer EXE, privileged helper, Program Files mutation, automatic shutdown,
or application replacement is available in this milestone. A separately
qualified fixed portable maintenance component with exact atomic rollback,
normal-user-owned path and complete verified inventory is required before
offering a second Apply confirmation and graceful voluntary exit. Existing
Program Files installs require a separately qualified protected no-installer
transaction; do not imply this is already supported. The current app and account
data remain untouched.

Synthetic WinUI QA uses only mock immutable metadata, checks the active voice
party blocks preparation, leaves that synthetic party, and cancels the explicit
download confirmation; it performs no network, ZIP download or apply. Core
unit tests independently exercise all missing/busy/stale local readiness facts.

## Second explicit portable apply consent (gated source)

The verified ZIP remains revealable. A separate Apply app update and close
Squadock control is visibly unavailable unless the actual reviewed fixed
portable enrollment/maintenance probe succeeds. That probe is currently hard
disabled, and Program Files is not eligible. No installer, UAC, or fake
readiness flag. The download approval is never apply approval.

A future qualified activation requires a distinct default-Cancel second dialog
after verified full payload inventory, explicitly approving the application-only
transaction and voluntary exit. The worker consumes only immutable dispatcher
idle observations with monotonic freshness; no XAML/PSN access from the worker.
A changed account/session, active party/capture/recording, draft, operation,
window close or opt-out cancels. After the exact authenticated maintenance
handoff acknowledges final voluntary intent, the app pauses scheduling normal
reads and waits briefly for every already-pending read without cancelling
sends or voice. It closes normally only in the same dispatcher turn after
fresh affirmative idle and all reads stopped. The helper independently
requires actual held normal process exit and all clients stopped.

False/ambiguous handoff may have persisted the Pending transaction, so the
client stays open at least through a conservative 50-second window after
handoff returns (helper's exact exit window is 45 seconds). No silent reset,
rollback, retry or forced close; the UI preserves an explicit inspection
warning. User can close normally after that bounded window, but must inspect
the pending state before another attempt. Current production activation
remains false; no portal or installer is launched by this draft.
