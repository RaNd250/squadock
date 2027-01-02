# Portable offline health boundary (no installer)

The fixed portable app-only update must independently pin the complete verified
closure at LocalAppData/SquadockPortable/App/Squadock.Windows.exe and hold
maintenance ownership. The native health process accepts only this exact local
ordinary x64 path, actual normal interactive primary owner SID/session, and two
fixed offline commands: --self-test and --self-test-native. No caller executable,
shell, arbitrary args, UAC, token privilege adjustment, inherited handles or
inherited .NET profiler/startup-hook environment. It creates a suspended child
with CreateProcessW, verifies held process identity, token role, owner/session
and the exact independently held closure/maintenance context; only then resumes
inside a private non-inherited no-breakaway job.

Wait for both root normal exit and entire job process drain. Root exit alone is
not success. Nonzero known exit with all processes stopped returns
FailedAndStopped; unknown/timeout/cancellation after resume returns Unconfirmed,
retains handles and closure reference, prohibits retry/rollback. Only an exact
child created by this invocation that was never resumed can be terminated on
pre-resume rejection. No forced process termination after any resume attempt.
The caller must retain transaction guards and pinned closure on Unconfirmed.
Real app self-test qualification requires the exact documented offline entry
paths; no login/party/voice/network initialization is permitted.

A separate voluntary relaunch is allowed only after successful durable apply,
released maintenance and explicit user approval, the exact held app closure
and independent post-commit boundary. It uses no arguments, same normal owner,
suspended child proof before resume; Launched means process started, not UI or
PSN health verified. No auto retry or elevation.

## Disposable inert fixture

Run the generated QA apphost on a fresh isolated **interactive standard-user**
Windows VM, not the user's installed machine. The fixed portable root must be
absent. The fixture copies only its own inert QA apphost/dependencies to the
fixed root; never real Squadock, no PSN, audio, browser, network or installer.

```powershell
dotnet build windows/tests/Squadock.PortableHealth.Qa
& windows/tests/Squadock.PortableHealth.Qa/bin/Debug/net8.0-windows/Squadock.PortableHealth.Qa.exe --disposable-test ([Security.Principal.WindowsIdentity]::GetCurrent().User.Value) --confirm-disposable-vm
```

Exit 77 is explicit BLOCKED (no actual normal interactive token), not a pass.
Positive fixture checks both fixed offline commands, nonzero stopped result,
whole-job child drain, pre-resume refusal, declined/approved inert relaunch,
and cancellation after resume with retained unknown state/no retry. Last case
intentionally leaves its isolated root for inspection; no forced kill. A real
native portable-store transaction, actual normal app closure/offline health and
rollback qualification are still required before production dispatch.

The hosted Windows qualification entry point is
windows/tests/Squadock.PortableHealth.Qa/Run-HostedStandardUser.ps1
-ConfirmDisposableHostedVm, on an explicitly selected github-hosted runner.
It builds/publishes the fixed inert harness to private CI-only storage, creates
a fresh actual local standard user with an ephemeral unlogged random password,
uses Windows normal logon with loaded profile, verifies the exact expected SID
in the real process, and reports blocked 77 if no real interactive normal
session. No admin/elevated substitute. On successful/stopped harness exit it
removes the fixture account and its own private CI payload; no traversal of user
profile. If the harness is still running/unknown, it leaves it alone rather
than force-killing any process; the disposable VM is discarded.

PortableOfflineHealth.ProbeAsync is the typed store callback; it independently
reverifies the held exact PortableManagedClosure before, between, and after the
two fixed commands in addition to the native store's real maintenance/journal/
all-session boundary. It retains no arbitrary path/command API. The store owns
the closure and retains it on Unconfirmed. ProductionQualified remains false
until independently qualified real portable transaction/health/rollback runs.

The hosted alternate-credential launcher deliberately does not customize the
child process Environment collection. Its fresh normal-user loaded profile and
actual Windows known folders are used; fixture explicitly checks LocalAppData
is under that real existing user profile and refuses any empty/relative/fallback
root. No write permission is granted to the CI harness itself.
