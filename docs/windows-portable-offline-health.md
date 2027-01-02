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
$env:SQUADOCK_DISPOSABLE_PORTABLE_QA='1'
& windows/tests/Squadock.PortableHealth.Qa/bin/Debug/net8.0-windows/Squadock.PortableHealth.Qa.exe --disposable-test
Remove-Item Env:SQUADOCK_DISPOSABLE_PORTABLE_QA
```

Exit 77 is explicit BLOCKED (no actual normal interactive token), not a pass.
Positive fixture checks both fixed offline commands, nonzero stopped result,
whole-job child drain, pre-resume refusal, declined/approved inert relaunch,
and cancellation after resume with retained unknown state/no retry. Last case
intentionally leaves its isolated root for inspection; no forced kill. A real
native portable-store transaction, actual normal app closure/offline health and
rollback qualification are still required before production dispatch.
