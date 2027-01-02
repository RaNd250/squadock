$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:GITHUB_REF -cne 'refs/heads/test/windows-portable-actual-handoff-diagnostic-20270102') { throw 'Targeted disposable CI only.' }
function Replace-Exact([string]$text,[string]$needle,[string]$replacement) {
    if ([regex]::Matches($text,[regex]::Escape($needle)).Count -ne 1) { throw 'Exact QA source needle changed.' }
    return $text.Replace($needle,$replacement)
}
function Add-PhaseMarkers([string]$text) {
    $pairs = @(
        @('var prepared=await PortableQualificationPreparation.PrepareReviewedAsync(client,staged,true,ct).ConfigureAwait(false);','app-before-prepare','app-after-prepare'),
        @('using var context=PreparedContext.Open(requireApp:true,prepared,ct);','app-before-context','app-after-context'),
        @('using var child=await Task.Run(()=>Process.Start(start),CancellationToken.None).ConfigureAwait(false)','app-before-shell-start',''),
        @('??throw new IOException("Reviewed portable maintenance launch unavailable.");','','app-after-shell-start'),
        @('using var peer=PeerProof.HoldExpected(child.SafeHandle,context.MaintenancePath,context.OwnerSid,(uint)process.SessionId);','app-before-hold-expected','app-after-hold-expected'),
        @('await listener.WaitForConnectionAsync(token).ConfigureAwait(false);','app-before-pipe-wait','app-pipe-connected'),
        @('Live();await WriteFrame(listener,challenge,1,token).ConfigureAwait(false);','app-before-frame1','app-frame1-sent'),
        @('if(await ReadFrame(listener,challenge,token).ConfigureAwait(false)!=2)return false;','app-before-frame2','app-frame2-accepted'),
        @('Live();await WriteFrame(listener,challenge,3,token).ConfigureAwait(false);','app-before-frame3','app-frame3-sent'),
        @('using var context=PreparedContext.Open(requireApp:false,null,ct);','maintenance-before-context','maintenance-after-context'),
        @('using var self=PeerProof.HoldCurrent(context.MaintenancePath,context.OwnerSid,(uint)process.SessionId);','maintenance-before-self-proof','maintenance-after-self-proof'),
        @('using var client=global::Program.CreateHandoffClient();','maintenance-before-mock-client','maintenance-after-mock-client'),
        @('if(!await client.ReverifyAsync(context.Notice,context.Journal.Baseline.Release.Version,ct).ConfigureAwait(false))return 5;','maintenance-before-reverify','maintenance-after-reverify'),
        @('await pipe.ConnectAsync(15000,token).ConfigureAwait(false);','maintenance-before-pipe-connect','maintenance-pipe-connected'),
        @('using var peer=PeerProof.HoldKernelPeer(pipe.SafePipeHandle,expectedPid,context.AppPath,context.OwnerSid,(uint)process.SessionId);','maintenance-before-kernel-peer','maintenance-after-kernel-peer'),
        @('Live();if(await ReadFrame(pipe,challenge,token).ConfigureAwait(false)!=1)return 5;Live();','maintenance-before-frame1','maintenance-frame1-accepted'),
        @('await WriteFrame(pipe,challenge,2,token).ConfigureAwait(false);','maintenance-before-frame2','maintenance-frame2-sent'),
        @('if(await ReadFrame(pipe,challenge,exitWindow.Token).ConfigureAwait(false)!=3)return 5;','maintenance-before-frame3','maintenance-frame3-accepted'),
        @('if(await pipe.ReadAsync(eof,exitWindow.Token).ConfigureAwait(false)!=0||!await peer.WaitExactExitZeroAsync(exitWindow.Token).ConfigureAwait(false))return 5;','maintenance-before-eof-exit','maintenance-eof-exit-confirmed'),
        @('var result=await PortableFixedApplyStore.ApplyReviewedAsync(client,notice,journal,true,qualifiedHealth,ct).ConfigureAwait(false);','maintenance-before-store','maintenance-after-store')
    )
    foreach ($pair in $pairs) {
        $prefix = if ($pair[1]) { 'global::Program.TraceHandoff("' + $pair[1] + '");' + "`n" } else { '' }
        $suffix = if ($pair[2]) { "`n" + 'global::Program.TraceHandoff("' + $pair[2] + '");' } else { '' }
        $text = Replace-Exact $text $pair[0] ($prefix + $pair[0] + $suffix)
    }
    return $text
}
$qa = '.\windows\tests\Squadock.PortableApply.Qa'
$programPath = Join-Path $qa 'Program.cs'
$runnerPath = Join-Path $qa 'Run-HostedPortableApply.ps1'
foreach($p in @($programPath,$runnerPath)) { Write-Host ('QA original source sha256=' + (Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash.ToLowerInvariant()) }
$program = [IO.File]::ReadAllText((Resolve-Path $programPath)).Replace("`r`n","`n")
$trace = @'
    // Diagnostic-only append, fixed local trace name, no identities/paths/secrets.
    internal static void TraceHandoff(string phase)
    {
        try { TraceBundle(HandoffBundle(),phase); } catch(Exception) {}
    }
    static void TraceBundle(string bundle,string phase)
    {
        try
        {
            if(!System.Text.RegularExpressions.Regex.IsMatch(phase,@"\A[a-z0-9-]{1,80}\z"))return;
#if QA_MAINTENANCE
            const string role="maintenance";
#elif QA_APP_A || QA_APP_B
            const string role="app";
#else
            const string role="controller";
#endif
            using var f=new FileStream(Path.Combine(bundle,"qa-"+role+"-phase.txt"),FileMode.Append,FileAccess.Write,FileShare.ReadWrite);
            byte[] line=Encoding.ASCII.GetBytes(phase+"\n");f.Write(line);f.Flush(true);
        }
        catch(Exception){}
    }
'@
$program = Replace-Exact $program '    internal static InteractiveUpdateClient CreateHandoffClient()' ($trace + "`n" + '    internal static InteractiveUpdateClient CreateHandoffClient()')
# Add bounded drain: no indefinite handle inheritance wait, no force-close.
$program = Replace-Exact $program 'await process.WaitForExitAsync(ct.Token);Console.Write(await stdout);Console.Error.Write(await stderr);' 'await process.WaitForExitAsync(ct.Token);try{await Task.WhenAll(stdout,stderr).WaitAsync(TimeSpan.FromSeconds(5));}catch(TimeoutException){TraceHandoff("child-output-drain-timeout");throw;}Console.Write(await stdout);Console.Error.Write(await stderr);'
$program = Replace-Exact $program 'using var process=Process.Start(psi)??throw new InvalidOperationException("QA child failed to launch.");' 'TraceHandoff("child-before-start");using var process=Process.Start(psi)??throw new InvalidOperationException("QA child failed to launch.");TraceHandoff("child-after-start");'
$program = Replace-Exact $program 'Require(HandoffBundle()==bundle,"Independent fixture input marker differs.");' 'Require(HandoffBundle()==bundle,"Independent fixture input marker differs.");TraceBundle(bundle,"controller-marker-ready");'
$program = Replace-Exact $program 'var baseline=new Fixture(bundle,true);' 'TraceHandoff("controller-before-baseline");var baseline=new Fixture(bundle,true);'
$program = Replace-Exact $program 'Require(await Child(App(),"--qa-startup-check")==0,"Initial startup gate blocked.");' 'TraceHandoff("controller-bootstrap-complete");Require(await Child(App(),"--qa-startup-check")==0,"Initial startup gate blocked.");TraceHandoff("controller-initial-startup-verified");'
$program = Replace-Exact $program 'Require(await Child(App(),"--qa-handoff")==0,"Actual A authenticated handoff/voluntary exit failed.");' 'TraceHandoff("controller-before-handoff-child");Require(await Child(App(),"--qa-handoff")==0,"Actual A authenticated handoff/voluntary exit failed.");TraceHandoff("controller-handoff-child-exited");'
$program = Replace-Exact $program 'await WaitTerminalHandoff();' 'TraceHandoff("controller-before-terminal-wait");await WaitTerminalHandoff();TraceHandoff("controller-terminal-observed");'
$program = Replace-Exact $program 'Require(PortableInteractiveHandoff.MayOfferApply(),"Actual authenticated handoff gate not offered.");' 'TraceHandoff("app-entry");Require(PortableInteractiveHandoff.MayOfferApply(),"Actual authenticated handoff gate not offered.");TraceHandoff("app-gate-accepted");'
$program = Replace-Exact $program 'using var stage=await PortableUpdateStaging.StageAsync(client,notice,A,true);' 'TraceHandoff("app-before-stage");using var stage=await PortableUpdateStaging.StageAsync(client,notice,A,true);TraceHandoff("app-stage-complete");'
$program = Replace-Exact $program 'return await PortableInteractiveHandoff.RunMaintenanceAsync(args,PortableOfflineHealth.ProbeAsync);' 'TraceHandoff("maintenance-entry");int rc=await PortableInteractiveHandoff.RunMaintenanceAsync(args,PortableOfflineHealth.ProbeAsync);TraceHandoff("maintenance-returned-"+rc.ToString(System.Globalization.CultureInfo.InvariantCulture));return rc;'
[IO.File]::WriteAllText((Resolve-Path $programPath),$program,[Text.UTF8Encoding]::new($false))
$runner = [IO.File]::ReadAllText((Resolve-Path $runnerPath)).Replace("`r`n","`n")
$runner = Replace-Exact $runner '        $transformed = $original.Replace($needle,' ('        $transformed = $original.Replace($needle,') # explicitly assert source anchor below
$needle = '        $transformed = $original.Replace($needle,''using var client=global::Program.CreateHandoffClient();'')'
$runner = Replace-Exact $runner $needle ($needle + "`n" + '        $transformed = Add-PhaseMarkers $transformed')
$files = @'
    $traceSeen = @{}
    foreach($role in @('controller','app','maintenance')) {
        $trace = Join-Path $root ('qa-' + $role + '-phase.txt')
        [IO.File]::WriteAllText($trace,'')
        $fileAcl = [Security.AccessControl.FileSecurity]::new()
        $fileAcl.SetSecurityDescriptorSddlForm(('D:P(A;;FA;;;BA)(A;;FA;;;SY)(A;;0x13019f;;;' + $sid + ')'))
        Set-Acl -LiteralPath $trace -AclObject $fileAcl
        $traceSeen[$role] = 0
    }
    function Read-Phases {
        foreach($role in @('controller','app','maintenance')) {
            try {
                $f = [IO.File]::Open((Join-Path $root ('qa-' + $role + '-phase.txt')),[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::ReadWrite)
                try {
                    if ($f.Length -gt 16384) { throw 'Diagnostic phase file exceeds bounds.' }
                    $r = [IO.StreamReader]::new($f)
                    try { $lines = @($r.ReadToEnd().Split("`n",[StringSplitOptions]::RemoveEmptyEntries)) } finally { $r.Dispose() }
                } finally { $f.Dispose() }
                for($i=$traceSeen[$role];$i -lt $lines.Count;$i++) { if($lines[$i] -cmatch '^[a-z0-9-]{1,80}$') { Write-Host ('QA phase ' + $role + ': ' + $lines[$i]) } }
                $traceSeen[$role]=$lines.Count
            } catch [IO.IOException] {}
        }
    }
'@
$runner = Replace-Exact $runner '    $handoff = ' ($files + "`n" + '    $handoff = ')
$runner = Replace-Exact $runner '    try { $process = [Diagnostics.Process]::Start($psi) }' '    Write-Host "QA outer: before genuine standard-user process start"; try { $process = [Diagnostics.Process]::Start($psi); Write-Host "QA outer: actual controller started" }'
$old = @'
    if (-not $process.WaitForExit(600000)) { throw 'Actual portable QA timed out; leave uncertain operation untouched in disposable VM.' }
    Write-Host ($stdout.GetAwaiter().GetResult())
    Write-Host ($stderr.GetAwaiter().GetResult())
'@
$new = @'
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    while(-not $process.WaitForExit(250)) {
        Read-Phases
        if($deadline.Elapsed.TotalSeconds -ge 420) { Read-Phases; throw 'Diagnostic controller timeout; no force-close or warning bypass.' }
    }
    Write-Host 'QA outer: actual controller exited'
    Read-Phases
    if(-not $stdout.Wait(5000) -or -not $stderr.Wait(5000)) { throw 'Diagnostic redirected stream drain timeout; no further action.' }
    Write-Host ($stdout.GetAwaiter().GetResult())
    Write-Host ($stderr.GetAwaiter().GetResult())
'@
$runner = Replace-Exact $runner $old.TrimEnd("`n").TrimEnd("`r") $new.TrimEnd("`n").TrimEnd("`r")
# No account deletion during this single diagnostic: VM destroys the isolated
# private profile and uncertain processes after completion; no forced close.
$runner = Replace-Exact $runner '        if ($process.HasExited -and $created) { Remove-LocalUser -Name $user }' '        Write-Host "QA outer: leaving disposable account and process untouched for VM teardown"'
$runner = Replace-Exact $runner '    } elseif ($created) { Remove-LocalUser -Name $user }' '    } elseif ($created) { Write-Host "QA outer: leaving disposable account to VM teardown" }'
[IO.File]::WriteAllText((Resolve-Path $runnerPath),$runner,[Text.UTF8Encoding]::new($false))
foreach($p in @($programPath,$runnerPath)) { Write-Host ('QA diagnostic transformed source sha256=' + (Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash.ToLowerInvariant()) }
& $runnerPath -ConfirmDisposableHostedVm -AuthenticatedHandoff -Scenario success
