param([switch]$ConfirmDisposableHostedVm,[switch]$AuthenticatedHandoff,[Parameter(Mandatory)][ValidateSet("success","rollback")][string]$Scenario)
$ErrorActionPreference = 'Stop'
if (-not $ConfirmDisposableHostedVm -or $env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or -not $IsWindows -or -not [Environment]::Is64BitProcess) {
    throw 'QA provisioning only on explicitly selected disposable GitHub-hosted Windows x64.'
}
if (-not [Environment]::UserInteractive -or [Diagnostics.Process]::GetCurrentProcess().SessionId -eq 0) {
    Write-Host '::warning::BLOCKED: hosted runner has no interactive nonzero session; native portable apply not tested.'
    if ($env:GITHUB_STEP_SUMMARY) { Add-Content $env:GITHUB_STEP_SUMMARY 'Native portable apply: BLOCKED (no interactive runner session).' }
    exit 77
}
$root = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) ('Squadock-Apply-QA-' + [Guid]::NewGuid().ToString('N'))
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
    $handoff = ''
    if ($AuthenticatedHandoff) {
        # Only the disposable fixture copy replaces the real network client
        # construction with an independent, bounded, in-memory fake. Actual
        # pipe framing, peer proof, process launch, closure and apply unchanged.
        $source = Join-Path $PSScriptRoot '../../src/SquadDock.Windows/Desktop/PortableInteractiveHandoff.cs'
        $original = [IO.File]::ReadAllText($source)
        $needle = 'using var client=new InteractiveUpdateClient();'
        if ([regex]::Matches($original,[regex]::Escape($needle)).Count -ne 1) { throw 'Exact handoff fixture injection point changed.' }
        $transformed = $original.Replace($needle,'using var client=global::Program.CreateHandoffClient();')
        $handoff = Join-Path $root 'PortableInteractiveHandoff.Qa.cs'
        [IO.File]::WriteAllText($handoff,$transformed,[Text.UTF8Encoding]::new($false))
        Write-Host ('QA handoff source sha256=' + (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash.ToLowerInvariant())
        Write-Host ('QA handoff transformed source sha256=' + (Get-FileHash -LiteralPath $handoff -Algorithm SHA256).Hash.ToLowerInvariant())
    }
    function Publish-Fixture([string]$role,[string]$dir,[string]$name) {
        $out = Join-Path $root $dir
        if (Test-Path -LiteralPath $out) { throw 'Fixture role already exists.' }
        $single = if ($role -in @('A','B','BFail')) {'false'} else {'true'}
        dotnet publish (Join-Path $PSScriptRoot 'Squadock.PortableApply.Qa.csproj') -c Release -r win-x64 --self-contained true "-p:PublishSingleFile=$single" "-p:IncludeNativeLibrariesForSelfExtract=$single" -p:DebugType=None -p:DebugSymbols=false "-p:QaRole=$role" "-p:QaHandoffSource=$handoff" -o $out
        if ($LASTEXITCODE -ne 0) { throw ('Fixture build failed: ' + $role) }
        $file = Join-Path $out $name
        if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw ('Missing fixture role: ' + $role) }
        $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($file)
        if ($role -in @('A','B','BFail')) {
            if ((Get-Item -LiteralPath $file).Length -gt 16777216) { throw 'Fixture apphost violates existing 16 MiB parser bound.' }
            $version = if ($role -eq 'A') {'2099.1.1.0'} else {'2099.1.2.0'}
            if ($info.ProductName -cne 'Squadock' -or $info.FileVersion -cne $version -or $info.ProductVersion -cne $version) { throw 'App fixture version/product PE resources differ.' }
        } elseif ($role -eq 'Maintenance' -and $info.ProductName -cne 'Squadock Portable Maintenance') { throw 'Maintenance fixture product PE resource differs.' }
        Write-Host ('QA role=' + $role + ' sha256=' + (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant())
    }
    Publish-Fixture 'Controller' 'Controller' 'Squadock.PortableApply.Qa.exe'
    Publish-Fixture 'A' 'A' 'Squadock.Windows.exe'
    $roleB = if ($Scenario -eq 'success') {'B'} else {'BFail'}
    Publish-Fixture $roleB 'B' 'Squadock.Windows.exe'
    Publish-Fixture 'Maintenance' 'Maintenance' 'Squadock.PortableMaintenance.exe'
    $pin = (Get-FileHash -LiteralPath (Join-Path $root 'Maintenance/Squadock.PortableMaintenance.exe') -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText((Join-Path $root 'Maintenance.sha256'),$pin)
    $exe = Join-Path $root 'Controller/Squadock.PortableApply.Qa.exe'
    $psi = [Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $exe
    $psi.WorkingDirectory = $root
    $psi.UseShellExecute = $false
    $psi.UserName = $user
    $psi.Password = $secret
    $psi.Domain = $env:COMPUTERNAME
    $psi.LoadUserProfile = $true
    foreach($arg in @('--qa-scenario',$root,$Scenario,$sid)) { $psi.ArgumentList.Add($arg) }
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    # .NET uses the normal Windows logon API, not a forged/restricted admin token.
    # No password in command line, logs, environment or persisted artifact.
    try { $process = [Diagnostics.Process]::Start($psi) }
    catch {
        Write-Host '::warning::BLOCKED: hosted environment could not launch genuine standard-user process with loaded profile.'
        if ($env:GITHUB_STEP_SUMMARY) { Add-Content $env:GITHUB_STEP_SUMMARY 'Native portable apply: BLOCKED (standard-user logon unavailable).' }
        exit 77
    }
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    if (-not $process.WaitForExit(600000)) { throw 'Actual portable QA timed out; leave uncertain operation untouched in disposable VM.' }
    Write-Host ($stdout.GetAwaiter().GetResult())
    Write-Host ($stderr.GetAwaiter().GetResult())
    if ($process.ExitCode -eq 77) {
        Write-Host '::warning::BLOCKED: actual child failed genuine interactive-token gate.'
        if ($env:GITHUB_STEP_SUMMARY) { Add-Content $env:GITHUB_STEP_SUMMARY 'Native portable apply: BLOCKED (actual child token/session denied).' }
        exit 77
    }
    if ($process.ExitCode -ne 0) { throw ('Native portable apply fixture failed with exit ' + $process.ExitCode) }
    if ($env:GITHUB_STEP_SUMMARY) { Add-Content $env:GITHUB_STEP_SUMMARY 'Native portable apply: PASS actual full-directory transaction and exact terminal recovery/health.' }
}
finally {
    if ($process) {
        if ($process.HasExited -and $created) { Remove-LocalUser -Name $user }
        $process.Dispose()
    } elseif ($created) { Remove-LocalUser -Name $user }
    $secret.Dispose()
    # Do not destroy any staged/install/fixture data while uncertain children
    # may remain. The disposable hosted VM and its exact user profile expire.
}
