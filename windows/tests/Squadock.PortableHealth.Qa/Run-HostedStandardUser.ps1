param([switch]$ConfirmDisposableHostedVm)
$ErrorActionPreference = 'Stop'
if (-not $ConfirmDisposableHostedVm -or $env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or -not $IsWindows -or -not [Environment]::Is64BitProcess) {
    throw 'QA provisioning only on explicitly selected disposable GitHub-hosted Windows x64.'
}
if (-not [Environment]::UserInteractive -or [Diagnostics.Process]::GetCurrentProcess().SessionId -eq 0) {
    Write-Host '::warning::BLOCKED: hosted runner has no interactive nonzero session; native standard-user portable health not tested.'
    if ($env:GITHUB_STEP_SUMMARY) { Add-Content $env:GITHUB_STEP_SUMMARY 'Native standard-user portable health: BLOCKED (no interactive runner session).' }
    exit 77
}
# Harness links the exact production PortableHealthProcess source; its own
# native token check proves real same interactive standard owner/session.
$root = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) ('Squadock-Health-QA-' + [Guid]::NewGuid().ToString('N'))
if (Test-Path -LiteralPath $root) { throw 'QA path already exists.' }
$user = 'sqqa' + [Guid]::NewGuid().ToString('N').Substring(0,12)
$secret = ConvertTo-SecureString ([Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(36)) + 'aA!9') -AsPlainText -Force
$created = $false
$process = $null
try {
    $fixture = New-LocalUser -Name $user -Password $secret -Description 'Disposable Squadock CI standard-user fixture' -AccountNeverExpires
    $created = $true
    $sid = $fixture.SID.Value
    $usersSid = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-545')
    if (-not (Get-LocalGroupMember -SID $usersSid | Where-Object { $_.SID.Value -ceq $sid })) { Add-LocalGroupMember -SID $usersSid -Member $fixture }
    if (Get-LocalGroupMember -SID ([Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')) | Where-Object { $_.SID.Value -ceq $sid }) { throw 'Fixture unexpectedly administrative.' }
    $null = New-Item -ItemType Directory -Path $root
    # Fixed private CI payload: admin/SYSTEM full, exact fresh user read/execute only.
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetSecurityDescriptorSddlForm(('D:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)(A;OICI;0x1200a9;;;' + $sid + ')'))
    Set-Acl -LiteralPath $root -AclObject $acl
    dotnet publish (Join-Path $PSScriptRoot 'Squadock.PortableHealth.Qa.csproj') -c Release -r win-x64 --self-contained true -o $root
    if ($LASTEXITCODE -ne 0) { throw 'Native QA harness build failed.' }
    $exe = Join-Path $root 'Squadock.PortableHealth.Qa.exe'
    if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Native QA harness unavailable.' }
    $psi = [Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $exe
    $psi.WorkingDirectory = $root
    $psi.UseShellExecute = $false
    $psi.UserName = $user
    $psi.Password = $secret
    $psi.Domain = $env:COMPUTERNAME
    $psi.LoadUserProfile = $true
    $psi.ArgumentList.Add('--disposable-test')
    $psi.ArgumentList.Add($sid)
    $psi.ArgumentList.Add('--confirm-disposable-vm')
    # Deliberately never access/populate ProcessStartInfo.Environment:
    # alternate-credential logon must receive its own real loaded profile
    # environment, not this administrative launcher environment.
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    # .NET uses the normal Windows logon API, not a forged/restricted admin token.
    # No password in command line, logs, environment or persisted artifact.
    try { $process = [Diagnostics.Process]::Start($psi) }
    catch {
        Write-Host '::warning::BLOCKED: hosted environment could not launch genuine standard-user process with loaded profile.'
        if ($env:GITHUB_STEP_SUMMARY) { Add-Content $env:GITHUB_STEP_SUMMARY 'Native standard-user portable health: BLOCKED (standard-user logon unavailable).' }
        exit 77
    }
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    if (-not $process.WaitForExit(180000)) { throw 'Inert standard-user QA process timed out.' }
    Write-Host ($stdout.GetAwaiter().GetResult())
    Write-Host ($stderr.GetAwaiter().GetResult())
    if ($process.ExitCode -eq 77) {
        Write-Host '::warning::BLOCKED: actual child failed genuine interactive-token gate.'
        if ($env:GITHUB_STEP_SUMMARY) { Add-Content $env:GITHUB_STEP_SUMMARY 'Native standard-user portable health: BLOCKED (actual child token/session denied).' }
        exit 77
    }
    if ($process.ExitCode -ne 0) { throw ('Native standard-user portable health fixture failed with exit ' + $process.ExitCode) }
    if ($env:GITHUB_STEP_SUMMARY) { Add-Content $env:GITHUB_STEP_SUMMARY 'Native standard-user portable health: PASS (real non-elevated interactive user, fixed inert app-only process, whole job drain, refusal and no forced post-resume cancellation, explicit inert relaunch; no PSN or actual app payload).' }
}
finally {
    $ended = -not $process -or $process.HasExited
    if ($process) { $process.Dispose() }
    if ($created -and $ended) { Remove-LocalUser -Name $user }
    $secret.Dispose()
    # Do not terminate an uncertain running fixture or traverse its profile.
    # This entire explicitly selected hosted VM is discarded by GitHub.
    if ($ended -and (Test-Path -LiteralPath $root)) { Remove-Item -LiteralPath $root -Recurse -Force }
    if (-not $ended) { Write-Host '::warning::Inert health fixture state unknown; no forced kill or profile cleanup.' }
}
