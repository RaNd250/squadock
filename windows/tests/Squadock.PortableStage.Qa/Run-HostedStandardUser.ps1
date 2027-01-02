param([switch]$ConfirmDisposableHostedVm)
$ErrorActionPreference = 'Stop'
if (-not $ConfirmDisposableHostedVm -or $env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or -not $IsWindows -or -not [Environment]::Is64BitProcess) {
    throw 'QA provisioning only on explicitly selected disposable GitHub-hosted Windows x64.'
}
if (-not [Environment]::UserInteractive -or [Diagnostics.Process]::GetCurrentProcess().SessionId -eq 0) {
    Write-Host '::warning::BLOCKED: hosted runner has no interactive nonzero session; native standard-user staging not tested.'
    if ($env:GITHUB_STEP_SUMMARY) { Add-Content $env:GITHUB_STEP_SUMMARY 'Native standard-user staging: BLOCKED (no interactive runner session).' }
    exit 77
}
# The standalone harness links actual stage source and an exact copy of only the
# application's real native token query. Refuse drift or any true/false stub.
$production = [IO.File]::ReadAllText((Join-Path $PSScriptRoot '../../src/SquadDock.Windows/Program.cs')).Replace("`r`n", "`n")
$qa = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'ActualTokenGate.cs')).Replace("`r`n", "`n")
$decl = [regex]::Match($qa,'(?s)    \[DllImport\("advapi32.dll", SetLastError = true\)\].*?GetTokenInformation\(.*?;').Value
$method = [regex]::Match($qa,'(?s)    internal static bool VerifiedUnelevatedToken\(\).*?\n    \}').Value
if (-not $decl -or -not $method -or -not $production.Contains($decl) -or -not $production.Contains($method)) { throw 'QA token gate differs from actual production code.' }
$root = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) ('Squadock-Stage-QA-' + [Guid]::NewGuid().ToString('N'))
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
    dotnet publish (Join-Path $PSScriptRoot 'Squadock.PortableStage.Qa.csproj') -c Release -r win-x64 --self-contained true -o $root
    if ($LASTEXITCODE -ne 0) { throw 'Native QA harness build failed.' }
    $exe = Join-Path $root 'Squadock.PortableStage.Qa.exe'
    if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Native QA harness unavailable.' }
    $psi = [Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $exe
    $psi.WorkingDirectory = $root
    $psi.UseShellExecute = $false
    $psi.UserName = $user
    $psi.Password = $secret
    $psi.Domain = $env:COMPUTERNAME
    $psi.LoadUserProfile = $true
    $psi.ArgumentList.Add($sid)
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    # .NET uses the normal Windows logon API, not a forged/restricted admin token.
    # No password in command line, logs, environment or persisted artifact.
    try { $process = [Diagnostics.Process]::Start($psi) }
    catch {
        Write-Host '::warning::BLOCKED: hosted environment could not launch genuine standard-user process with loaded profile.'
        if ($env:GITHUB_STEP_SUMMARY) { Add-Content $env:GITHUB_STEP_SUMMARY 'Native standard-user staging: BLOCKED (standard-user logon unavailable).' }
        exit 77
    }
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    if (-not $process.WaitForExit(120000)) { throw 'Inert standard-user QA process timed out.' }
    Write-Host ($stdout.GetAwaiter().GetResult())
    Write-Host ($stderr.GetAwaiter().GetResult())
    if ($process.ExitCode -eq 77) {
        Write-Host '::warning::BLOCKED: actual child failed genuine interactive-token gate.'
        if ($env:GITHUB_STEP_SUMMARY) { Add-Content $env:GITHUB_STEP_SUMMARY 'Native standard-user staging: BLOCKED (actual child token/session denied).' }
        exit 77
    }
    if ($process.ExitCode -ne 0) { throw ('Native standard-user staging fixture failed with exit ' + $process.ExitCode) }
    if ($env:GITHUB_STEP_SUMMARY) { Add-Content $env:GITHUB_STEP_SUMMARY 'Native standard-user staging: PASS (real non-elevated interactive user, mock-only transport, private ACL, exact ZIP/MoTW, no apply/execution).' }
}
finally {
    if ($process) {
        if (-not $process.HasExited) { $process.Kill(); $process.WaitForExit() }
        $process.Dispose()
    }
    if ($created) { Remove-LocalUser -Name $user }
    $secret.Dispose()
    # Entire hosted VM/profile is discarded by GitHub. Do not recursively
    # traverse a profile or arbitrary application path as administrator.
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}
