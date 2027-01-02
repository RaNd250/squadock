// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Diagnostics;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using SquadDock.Core.Updates;
using SquadDock.Windows.Desktop;

if(!OperatingSystem.IsWindows())return 99;
// Do not accept an empty/fallback/caller working-directory root. The
// genuine newly loaded user profile supplies the actual Windows known folder.
string local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
string profile=Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
if(string.IsNullOrWhiteSpace(local)||string.IsNullOrWhiteSpace(profile)||!Path.IsPathFullyQualified(local)||
    !Path.IsPathFullyQualified(profile)||!Directory.Exists(local)||!Directory.Exists(profile)||
    !string.Equals(Path.GetFullPath(local),local,StringComparison.OrdinalIgnoreCase)||
    !local.StartsWith(Path.TrimEndingDirectorySeparator(profile)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
{
    Console.Error.WriteLine("BLOCKED: actual loaded fixture LocalAppData unavailable; no fallback.");
    return 77;
}
string root=Path.Combine(local,"SquadockPortable");
string app=Path.Combine(root,"App"),image=Path.Combine(app,"Squadock.Windows.exe");
string control=Path.Combine(root,"FixtureControl.txt");
bool exactChild=string.Equals(Environment.ProcessPath,image,StringComparison.OrdinalIgnoreCase);
if(exactChild)
{
    // This is a deliberately inert QA apphost, not a real Squadock payload.
    // No browser, PSN, audio, registry, installer or privileged actions.
    if(args is ["--fixture-drain"]) {await Task.Delay(1800);return 0;}
    if(args is ["--self-test"])return 0;
    if(args is ["--self-test-native"])
    {
        string mode=File.ReadAllText(control);
        if(mode=="fail")return 7;
        if(mode=="drain")
        {
            var start=new ProcessStartInfo(image){UseShellExecute=false};start.ArgumentList.Add("--fixture-drain");
            using var child=Process.Start(start)??throw new InvalidOperationException("Inert child unavailable.");
            return 0; // root exits before its job child
        }
        if(mode=="hold"){await Task.Delay(4000);return 0;}
        return mode=="success"?0:99;
    }
    if(args.Length==0)return 0; // inert voluntary relaunch
    return 99;
}
if(args.Length!=3||args[0]!="--disposable-test"||args[2]!="--confirm-disposable-vm")return 99;
using(var identity=WindowsIdentity.GetCurrent())
    if(identity.User?.Value!=args[1])return 77; // exact fresh fixture owner, never admin substitute
static void Require(bool good,string description)
{if(!good)throw new InvalidOperationException(description);Console.WriteLine("PASS "+description);}
Require(PortableHealthProcess.Argument(PortableHealthProcess.TestKind.Managed)=="--self-test","fixed managed offline command");
Require(PortableHealthProcess.Argument(PortableHealthProcess.TestKind.Native)=="--self-test-native","fixed native offline command");
bool unknownRejected=false;try{_=PortableHealthProcess.Argument((PortableHealthProcess.TestKind)99);}catch(UnauthorizedAccessException){unknownRejected=true;}
Require(unknownRejected,"arbitrary command rejected");
if(!PortableHealthProcess.CurrentNormalUserAvailable())
{
    Console.WriteLine("BLOCKED: actual interactive standard-user token required for positive portable process tests.");
    return 77;
}
Require(!Directory.Exists(root)&&!File.Exists(root),"disposable fixed portable root initially absent");
string self=Environment.ProcessPath??throw new InvalidOperationException("No QA apphost.");
if(Path.GetFileNameWithoutExtension(self).Equals("dotnet",StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("Run the generated QA apphost, not dotnet DLL.");
// A fresh disposable Windows profile may not yet have its ordinary
// per-user Temp folder. Create only that standard folder as its owner.
string temp=Path.Combine(local,"Temp");
Directory.CreateDirectory(temp);
Require((File.GetAttributes(temp)&FileAttributes.ReparsePoint)==0,"ordinary fixture profile Temp");
Directory.CreateDirectory(app);
var files=new List<(string Path,FileStream Lease,byte[] Hash)>();
try
{
    foreach(string file in Directory.EnumerateFiles(AppContext.BaseDirectory))
    {
        if(string.Equals(file,self,StringComparison.OrdinalIgnoreCase))continue;
        string dest=Path.Combine(app,Path.GetFileName(file));
        File.Copy(file,dest,overwrite:false);
    }
    File.Copy(self,image,overwrite:false);
    foreach(string file in Directory.EnumerateFiles(app))
    {
        var stream=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read);
        byte[] hash=SHA256.HashData(stream);stream.Position=0;files.Add((file,stream,hash));
    }
    var owner=new object();
    bool Boundary(Microsoft.Win32.SafeHandles.SafeProcessHandle? child,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(child is not null&&(child.IsClosed||child.IsInvalid))return false;
        foreach(var file in files)
        {
            file.Lease.Position=0;
            if(!SHA256.HashData(file.Lease).SequenceEqual(file.Hash))return false;
        }
        return Directory.EnumerateFiles(app).Count()==files.Count;
    }
    File.WriteAllText(control,"success");
    Require(await PortableHealthProcess.RunOfflineAsync(image,PortableHealthProcess.TestKind.Managed,owner,Boundary)==PortableHealthResult.Healthy,
        "actual fixed normal-user managed inert health ("+PortableHealthProcess.LastDiagnostic+")");
    Require(await PortableHealthProcess.RunOfflineAsync(image,PortableHealthProcess.TestKind.Native,owner,Boundary)==PortableHealthResult.Healthy,
        "actual fixed normal-user native inert health ("+PortableHealthProcess.LastDiagnostic+")");
    File.WriteAllText(control,"fail");
    Require(await PortableHealthProcess.RunOfflineAsync(image,PortableHealthProcess.TestKind.Native,owner,Boundary)==PortableHealthResult.FailedAndStopped,
        "nonzero root exit with drained job is failed-and-stopped ("+PortableHealthProcess.LastDiagnostic+")");
    File.WriteAllText(control,"drain");var watch=Stopwatch.StartNew();
    Require(await PortableHealthProcess.RunOfflineAsync(image,PortableHealthProcess.TestKind.Native,owner,Boundary)==PortableHealthResult.Healthy&&watch.Elapsed>=TimeSpan.FromSeconds(1),
        "root exit does not bypass complete child-job drain ("+PortableHealthProcess.LastDiagnostic+")");
    bool blockedChild=false;
    bool RejectSuspended(Microsoft.Win32.SafeHandles.SafeProcessHandle? child,CancellationToken ct)
    {if(child is not null){blockedChild=true;return false;}return Boundary(null,ct);}
    Require(await PortableHealthProcess.RunOfflineAsync(image,PortableHealthProcess.TestKind.Managed,owner,RejectSuspended)==PortableHealthResult.FailedAndStopped&&blockedChild,
        "pre-resume boundary rejection stops only the exact never-resumed fixture child ("+PortableHealthProcess.LastDiagnostic+")");
    Require(await PortableHealthProcess.RelaunchApprovedAsync(image,false,owner,Boundary)==PortableHealthProcess.RelaunchResult.Declined,
        "no explicit relaunch approval means no launch");
    SafeProcessHandle? relaunched=null;
    bool RelaunchBoundary(SafeProcessHandle? child,CancellationToken ct)
    {
        if(child is not null)relaunched=FixtureNative.Duplicate(child);
        return Boundary(child,ct);
    }
    try
    {
        Require(await PortableHealthProcess.RelaunchApprovedAsync(image,true,owner,RelaunchBoundary)==PortableHealthProcess.RelaunchResult.Launched,
            "explicit user-approved no-argument fixed inert relaunch");
        Require(relaunched is not null&&FixtureNative.WaitForExit(relaunched),"held exact inert relaunch exited normally");
    }
    finally{relaunched?.Dispose();}
    // Run last. Cancellation after actual resume must never kill the inert
    // child or pretend it stopped; fixture intentionally leaves test root.
    File.WriteAllText(control,"hold");
    using var cancel=new CancellationTokenSource();
    bool TriggerCancellation(Microsoft.Win32.SafeHandles.SafeProcessHandle? child,CancellationToken ct)
    {bool okay=Boundary(child,ct);if(child is not null&&okay)cancel.CancelAfter(TimeSpan.FromMilliseconds(1000));return okay;}
    Require(await PortableHealthProcess.RunOfflineAsync(image,PortableHealthProcess.TestKind.Native,owner,TriggerCancellation,cancel.Token)==PortableHealthResult.Unconfirmed,
        "resumed health cancellation is unconfirmed, no forced termination ("+PortableHealthProcess.LastDiagnostic+")");
    Require(PortableHealthProcess.HasUnconfirmed,"uncertain native handles retained");
    Require(await PortableHealthProcess.RunOfflineAsync(image,PortableHealthProcess.TestKind.Managed,owner,Boundary)==PortableHealthResult.Unconfirmed,
        "no retry while previous health child may be running");
    // Allow inert child to finish naturally; do not erase unknown state or
    // treat it as qualified rollback. Disposable fixture root stays intact.
    await Task.Delay(4300);
    return 0;
}
finally
{
    if(!PortableHealthProcess.HasUnconfirmed)
    {
        foreach(var file in files)file.Lease.Dispose();
        Directory.Delete(root,recursive:true); // isolated fixture-created root only
    }
}

internal static class FixtureNative
{
    internal static SafeProcessHandle Duplicate(SafeProcessHandle source)
    {
        IntPtr current=GetCurrentProcess();
        if(!DuplicateHandle(current,source,current,out var held,0,false,2))throw new InvalidOperationException("Could not hold exact inert relaunch.");
        return held;
    }
    internal static bool WaitForExit(SafeProcessHandle process)=>WaitForSingleObject(process,5000)==0&&GetExitCodeProcess(process,out var code)&&code==0;
    [DllImport("kernel32.dll")]private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll",SetLastError=true)]private static extern bool DuplicateHandle(IntPtr source,SafeProcessHandle process,IntPtr target,out SafeProcessHandle copy,uint access,[MarshalAs(UnmanagedType.Bool)]bool inherit,uint options);
    [DllImport("kernel32.dll",SetLastError=true)]private static extern uint WaitForSingleObject(SafeProcessHandle handle,uint ms);
    [DllImport("kernel32.dll",SetLastError=true)]private static extern bool GetExitCodeProcess(SafeProcessHandle handle,out uint code);
}
