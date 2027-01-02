// SPDX-License-Identifier: AGPL-3.0-or-later
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SquadDock.Core.Updates;

namespace SquadDock.Windows.Desktop;

/// <summary>Fixed normal-user offline health process boundary. Never elevates,
/// executes an arbitrary path/command, inherits handles/environment, force-kills
/// a resumed process or treats root exit as whole-tree exit. The caller must
/// hold/reverify the exact managed closure and maintenance state independently.</summary>
internal static class PortableHealthProcess
{
    internal enum TestKind { Managed, Native }
    internal enum RelaunchResult { Declined,Launched,FailedAndStopped,Unconfirmed }
    private const uint WaitTimeout=258;
    private static readonly SemaphoreSlim Single=new(1,1);
    // Retain every uncertain native handle and caller's closure owner. No retry
    // or rollback may proceed while an actual health child might still run.
    private sealed record Uncertain(SafeProcessHandle Process,SafeWaitHandle Thread,SafeWaitHandle? Job,object ClosureOwner);
    private static Uncertain? _uncertain;
    // Safe QA category only: no identity, file path, token, process arguments
    // or exception message. Not emitted automatically in the app.
    private static string _lastDiagnostic="not-run",_childProofDiagnostic="not-checked";
    internal static string LastDiagnostic=>Volatile.Read(ref _lastDiagnostic);
    private static void Diagnostic(string phase,Exception? error=null)=>Volatile.Write(ref _lastDiagnostic,
        phase+(error is null?"":":"+error.GetType().Name+(error is Win32Exception w?":win32="+w.NativeErrorCode:"")));
    internal static bool HasUnconfirmed=>Volatile.Read(ref _uncertain) is not null;
    internal static string Argument(TestKind kind)=>kind switch
    {TestKind.Managed=>"--self-test",TestKind.Native=>"--self-test-native",_=>throw new UnauthorizedAccessException("Unknown offline health test.")};

    internal static string FixedExecutable()
    {
        if(!OperatingSystem.IsWindows()||!Environment.Is64BitOperatingSystem||!Environment.Is64BitProcess)
            throw new PlatformNotSupportedException("Native x64 Windows required.");
        string local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if(string.IsNullOrWhiteSpace(local)||!Directory.Exists(local)||!Path.IsPathFullyQualified(local)||local.StartsWith(@"\\",StringComparison.Ordinal)||
            !string.Equals(Path.GetFullPath(local),local,StringComparison.OrdinalIgnoreCase)||
            new DriveInfo(Path.GetPathRoot(local)!).DriveType!=DriveType.Fixed)
            throw new UnauthorizedAccessException("Fixed local application root unavailable.");
        string app=Path.Combine(local,"SquadockPortable","App");
        for(DirectoryInfo? d=new(app);d is not null;d=d.Parent)
            if(!d.Exists||(d.Attributes&FileAttributes.ReparsePoint)!=0)
                throw new UnauthorizedAccessException("Portable app path is not ordinary.");
        string image=Path.Combine(app,"Squadock.Windows.exe");
        var attributes=File.GetAttributes(image);
        if((attributes&(FileAttributes.Directory|FileAttributes.ReparsePoint))!=0)
            throw new UnauthorizedAccessException("Fixed portable app image is not ordinary.");
        return image;
    }

    internal static bool CurrentNormalUserAvailable()
    {try{_=CurrentNormalOwner();return true;}catch(Exception){return false;}}
    private sealed record Owner(string Sid,uint Session);
    private static Owner CurrentNormalOwner()
    {
        if(!Environment.UserInteractive)throw new UnauthorizedAccessException("Interactive normal user required.");
        using var identity=WindowsIdentity.GetCurrent();using var process=Process.GetCurrentProcess();
        string sid=identity.User?.Value??"";uint session=checked((uint)process.SessionId);
        if(session==0||!NormalToken(identity.AccessToken,sid,session))
            throw new UnauthorizedAccessException("Current primary normal owner unavailable.");
        return new Owner(sid,session);
    }
    private static bool NormalToken(SafeAccessTokenHandle token,string sid,uint session)
    {
        try
        {
            if(token.IsClosed||token.IsInvalid||session==0||!CanonicalOwnerSid(sid))return false;
            using var identity=new WindowsIdentity(token.DangerousGetHandle());
            return identity.User?.Value==sid&&!identity.IsSystem&&!identity.IsAnonymous&&identity.IsAuthenticated&&
                !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)&&
                TokenValue(token,8)==1&&TokenValue(token,12)==session&&TokenValue(token,20)==0&&TokenValue(token,29)==0;
        }
        catch(Exception){return false;}
    }
    private static bool CanonicalOwnerSid(string sid)
    {
        var fields=sid.Split('-');
        return fields.Length==8&&fields[0]=="S"&&fields[1]=="1"&&
            ((fields[2]=="5"&&fields[3]=="21")||(fields[2]=="12"&&fields[3]=="1"))&&
            fields.Skip(4).All(x=>uint.TryParse(x,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var n)&&
                x==n.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }
    private static uint TokenValue(SafeAccessTokenHandle token,int field)
    {
        if(!GetTokenInformation(token,field,out uint value,4,out uint bytes)||bytes!=4)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return value;
    }
    private static bool ExactChild(SafeProcessHandle process,uint expectedPid,string image,Owner owner)
    {
        try
        {
            _childProofDiagnostic="process-object";
            if(process.IsInvalid||process.IsClosed||GetProcessId(process)!=expectedPid||WaitForSingleObject(process,0)!=WaitTimeout)return false;
            _childProofDiagnostic="process-session";
            if(!ProcessIdToSessionId(expectedPid,out uint session)||session!=owner.Session)return false;
            _childProofDiagnostic="process-image";
            var name=new StringBuilder(32768);uint size=(uint)name.Capacity;
            if(!QueryFullProcessImageNameW(process,0,name,ref size)||!string.Equals(name.ToString(),image,StringComparison.OrdinalIgnoreCase))return false;
            _childProofDiagnostic="process-token-open";
            if(!OpenProcessToken(process,8,out var token)){_childProofDiagnostic+=":win32="+Marshal.GetLastWin32Error();return false;}
            using(token)
            {
                _childProofDiagnostic="process-normal-owner-token";
                if(!NormalToken(token,owner.Sid,owner.Session))return false;
                _childProofDiagnostic="verified";return true;
            }
        }
        catch(Exception ex){_childProofDiagnostic=ex.GetType().Name;return false;}
    }
    private static string CleanEnvironment()
    {
        string system=Environment.GetFolderPath(Environment.SpecialFolder.System,Environment.SpecialFolderOption.DoNotVerify);
        string windows=Path.GetDirectoryName(system)??throw new IOException("System path unavailable.");
        string local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string profile=Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string roaming=Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string temp=Path.Combine(local,"Temp");
        if(string.IsNullOrWhiteSpace(profile)||!Path.IsPathFullyQualified(profile)||!Directory.Exists(profile)||
            string.IsNullOrWhiteSpace(local)||!Path.IsPathFullyQualified(local)||!Directory.Exists(local)||
            !Path.IsPathFullyQualified(system)||!Path.IsPathFullyQualified(windows)||!Directory.Exists(temp)||
            (File.GetAttributes(temp)&FileAttributes.ReparsePoint)!=0)throw new IOException("Ordinary local temp unavailable.");
        var vars=new SortedDictionary<string,string>(StringComparer.OrdinalIgnoreCase)
        {["SystemRoot"]=windows,["WINDIR"]=windows,["PATH"]=system,["TEMP"]=temp,["TMP"]=temp,
            ["SystemDrive"]=Path.GetPathRoot(windows)!.TrimEnd('\\'),["LOCALAPPDATA"]=local,["USERPROFILE"]=profile};
        // Actual known-folder values only, no inherited arbitrary environment.
        if(!string.IsNullOrWhiteSpace(roaming)&&Path.IsPathFullyQualified(roaming)&&Directory.Exists(roaming))vars["APPDATA"]=roaming;
        return string.Join("\0",vars.Select(v=>v.Key+"="+v.Value))+"\0\0";
    }
    private static ProcessInfo CreateSuspended(string image,string? fixedArgument,bool offline)
    {
        var si=new StartupInfo{Cb=Marshal.SizeOf<StartupInfo>()};
        IntPtr env=Marshal.StringToHGlobalUni(CleanEnvironment());
        try
        {
            // Fixed lpApplicationName, no shell, no argument substitution.
            var command=new StringBuilder("\""+image+"\""+(fixedArgument is null?"":" "+fixedArgument));
            uint flags=0x00000404u|(offline?0x08000000u:0u); // SUSPENDED | UNICODE_ENVIRONMENT | optional NO_WINDOW
            if(!CreateProcessW(image,command,IntPtr.Zero,IntPtr.Zero,false,flags,env,Path.GetDirectoryName(image)!,ref si,out var pi))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return pi;
        }
        finally{Marshal.FreeHGlobal(env);}
    }
    private static bool RequireBoundary(string image,Func<SafeProcessHandle?,CancellationToken,bool> boundary,SafeProcessHandle? child,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return string.Equals(FixedExecutable(),image,StringComparison.OrdinalIgnoreCase)&&boundary(child,ct);
    }
    internal static async Task<PortableHealthResult> RunOfflineAsync(string exactClosureImage,TestKind kind,
        object closureOwner,Func<SafeProcessHandle?,CancellationToken,bool> boundary,CancellationToken ct=default)
    {
        if(!await Single.WaitAsync(0,ct).ConfigureAwait(false)){Diagnostic("busy");return PortableHealthResult.Unconfirmed;}
        SafeProcessHandle? process=null;SafeWaitHandle? thread=null,job=null;
        uint pid=0;bool resumed=false,stopped=false,assigned=false;
        string phase="resolve-fixed-image";
        try
        {
            if(HasUnconfirmed){Diagnostic("prior-unconfirmed");return PortableHealthResult.Unconfirmed;}
            string image=FixedExecutable();phase="current-normal-owner";var owner=CurrentNormalOwner();
            phase="pre-create-boundary";
            if(!string.Equals(image,exactClosureImage,StringComparison.OrdinalIgnoreCase)||
                !RequireBoundary(image,boundary,null,ct)){Diagnostic(phase);return PortableHealthResult.FailedAndStopped;}
            phase="create-private-job";job=CreateJobObjectW(IntPtr.Zero,null);
            if(job.IsInvalid)throw new Win32Exception(Marshal.GetLastWin32Error());
            VerifyJob(job);if(ActiveCount(job)!=0)throw new UnauthorizedAccessException("Private health job not empty.");
            phase="create-suspended-child";var pi=CreateSuspended(image,Argument(kind),offline:true);pid=pi.ProcessId;
            process=new SafeProcessHandle(pi.Process,true);thread=new SafeWaitHandle(pi.Thread,true);
            phase="suspended-child-handle";
            if(thread.IsInvalid||!Uninherited(process)||!Uninherited(thread))throw new UnauthorizedAccessException("Suspended offline health handles changed.");
            phase="suspended-child-proof";
            if(!ExactChild(process,pid,image,owner)){phase+=":"+_childProofDiagnostic;throw new UnauthorizedAccessException("Suspended offline health identity changed.");}
            phase="assign-private-job";if(!AssignProcessToJobObject(job,process))throw new Win32Exception(Marshal.GetLastWin32Error());
            assigned=true;phase="suspended-boundary";
            if(!RequireBoundary(image,boundary,process,ct))throw new UnauthorizedAccessException("Offline health boundary changed.");
            phase="suspended-child-reverify";
            if(!ExactChild(process,pid,image,owner)){phase+=":"+_childProofDiagnostic;throw new UnauthorizedAccessException("Offline health child changed.");}
            phase="job-membership";
            if(!IsProcessInJob(process,job,out bool member)||!member||ActiveCount(job)!=1)throw new UnauthorizedAccessException("Offline health job changed.");
            VerifyJob(job);ct.ThrowIfCancellationRequested();
            phase="resume-fixed-child";resumed=true; // attempt itself means no later forced termination
            if(ResumeThread(thread)!=1)throw new Win32Exception(Marshal.GetLastWin32Error());
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromSeconds(60));
            phase="wait-complete-job";
            while(true)
            {
                timeout.Token.ThrowIfCancellationRequested();
                uint wait=WaitForSingleObject(process,0);
                if(wait==0&&ActiveCount(job)==0)
                {
                    VerifyJob(job);stopped=true;
                    phase="root-exit-code";
                    if(!GetExitCodeProcess(process,out uint exit)){Diagnostic(phase,new Win32Exception(Marshal.GetLastWin32Error()));return PortableHealthResult.FailedAndStopped;}
                    if(exit!=0){Diagnostic(phase+":"+exit);return PortableHealthResult.FailedAndStopped;}
                    phase="post-drain-boundary";
                    bool healthy=RequireBoundary(image,boundary,null,timeout.Token);
                    Diagnostic(healthy?"healthy":phase);
                    return healthy?PortableHealthResult.Healthy:PortableHealthResult.FailedAndStopped;
                }
                if(wait is not (0 or WaitTimeout))throw new IOException("Offline health process state unknown.");
                await Task.Delay(100,timeout.Token).ConfigureAwait(false);
            }
        }
        catch(Exception error)
        {
            Diagnostic(phase,error);
            if(process is not null&&!process.IsInvalid)
            {
                try
                {
                    if(WaitForSingleObject(process,0)==0&&(!assigned||ActiveCount(job!)==0))stopped=true;
                    // Only the exact child this invocation created, never
                    // resumed, can be safely stopped on pre-resume rejection.
                    if(!stopped&&!resumed&&pid!=0&&GetProcessId(process)==pid&&TerminateProcess(process,1)&&
                        WaitForSingleObject(process,5000)==0&&(!assigned||ActiveCount(job!)==0))stopped=true;
                }
                catch(Exception){}
                if(!stopped&&thread is not null&&job is not null)
                {
                    Volatile.Write(ref _uncertain,new Uncertain(process,thread,job,closureOwner));
                    process=null;thread=null;job=null;
                    return PortableHealthResult.Unconfirmed;
                }
                if(!stopped)return PortableHealthResult.Unconfirmed;
            }
            return PortableHealthResult.FailedAndStopped;
        }
        finally{process?.Dispose();thread?.Dispose();job?.Dispose();Single.Release();}
    }

    // Ordinary same-normal-user relaunch after durable successful transaction
    // and released maintenance, explicit separate user approval only. No
    // arguments, no health/job substitution, no automatic retry/elevation.
    internal static async Task<RelaunchResult> RelaunchApprovedAsync(string exactClosureImage,bool explicitApproval,
        object closureOwner,Func<SafeProcessHandle?,CancellationToken,bool> committedBoundary,CancellationToken ct=default)
    {
        if(!explicitApproval)return RelaunchResult.Declined;
        if(!await Single.WaitAsync(0,ct).ConfigureAwait(false))return RelaunchResult.Unconfirmed;
        SafeProcessHandle? process=null;SafeWaitHandle? thread=null;uint pid=0;bool resumed=false;
        try
        {
            if(HasUnconfirmed)return RelaunchResult.Unconfirmed;
            string image=FixedExecutable();var owner=CurrentNormalOwner();
            if(!string.Equals(image,exactClosureImage,StringComparison.OrdinalIgnoreCase)||!RequireBoundary(image,committedBoundary,null,ct))
                return RelaunchResult.FailedAndStopped;
            var pi=CreateSuspended(image,null,offline:false);pid=pi.ProcessId;
            process=new SafeProcessHandle(pi.Process,true);thread=new SafeWaitHandle(pi.Thread,true);
            if(thread.IsInvalid||!Uninherited(process)||!Uninherited(thread)||!ExactChild(process,pid,image,owner)||!RequireBoundary(image,committedBoundary,process,ct)||
                !ExactChild(process,pid,image,owner))throw new UnauthorizedAccessException("Relaunch boundary changed.");
            ct.ThrowIfCancellationRequested();resumed=true;
            if(ResumeThread(thread)!=1)throw new Win32Exception(Marshal.GetLastWin32Error());
            // Launched does not mean login/voice or UI health verified.
            return RelaunchResult.Launched;
        }
        catch(Exception)
        {
            if(process is null||process.IsInvalid)return RelaunchResult.FailedAndStopped;
            bool stopped=false;
            try
            {
                stopped=WaitForSingleObject(process,0)==0;
                if(!stopped&&!resumed&&pid!=0&&GetProcessId(process)==pid&&TerminateProcess(process,1))
                    stopped=WaitForSingleObject(process,5000)==0;
            }catch(Exception){}
            if(stopped)return RelaunchResult.FailedAndStopped;
            if(thread is not null){Volatile.Write(ref _uncertain,new Uncertain(process,thread,null,closureOwner));process=null;thread=null;}
            return RelaunchResult.Unconfirmed;
        }
        finally{process?.Dispose();thread?.Dispose();Single.Release();}
    }

    private static uint ActiveCount(SafeWaitHandle job)
    {if(!QueryAccounting(job,1,out var data,(uint)Marshal.SizeOf<JobAccounting>(),out _))throw new Win32Exception(Marshal.GetLastWin32Error());return data.Active;}
    private static bool Uninherited(SafeHandle handle)=>GetHandleInformation(handle,out uint flags)&&(flags&1)==0;
    private static void VerifyJob(SafeWaitHandle job)
    {
        if(!Uninherited(job)||
            !QueryLimits(job,9,out var data,(uint)Marshal.SizeOf<JobExtendedLimits>(),out _)||data.Basic.Flags!=0)
            throw new UnauthorizedAccessException("Private non-inherited no-breakaway health job unavailable.");
    }

    [StructLayout(LayoutKind.Sequential)] private struct StartupInfo
    {public int Cb;public IntPtr Reserved,Desktop,Title;public uint X,Y,XSize,YSize,XCountChars,YCountChars,FillAttribute,Flags;public ushort ShowWindow,Reserved2;public IntPtr Reserved2Ptr,StdInput,StdOutput,StdError;}
    [StructLayout(LayoutKind.Sequential)] private struct ProcessInfo{public IntPtr Process,Thread;public uint ProcessId,ThreadId;}
    [StructLayout(LayoutKind.Sequential)] private struct JobAccounting{public long User,Kernel,PeriodUser,PeriodKernel;public uint Faults,Total,Active,Terminated;}
    [StructLayout(LayoutKind.Sequential)] private struct JobBasicLimits{public long PerProcess,PerJob;public uint Flags;public UIntPtr Min,Max;public uint Active;public UIntPtr Affinity;public uint Priority,Scheduling;}
    [StructLayout(LayoutKind.Sequential)] private struct JobIo{public ulong ReadCount,WriteCount,OtherCount,ReadBytes,WriteBytes,OtherBytes;}
    [StructLayout(LayoutKind.Sequential)] private struct JobExtendedLimits{public JobBasicLimits Basic;public JobIo Io;public UIntPtr ProcessMem,JobMem,PeakProcess,PeakJob;}
    [DllImport("advapi32.dll",SetLastError=true)]private static extern bool GetTokenInformation(SafeAccessTokenHandle token,int info,out uint value,uint size,out uint returned);
    [DllImport("advapi32.dll",SetLastError=true)]private static extern bool OpenProcessToken(SafeProcessHandle process,uint access,out SafeAccessTokenHandle token);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]private static extern bool CreateProcessW(string app,StringBuilder command,IntPtr processAttrs,IntPtr threadAttrs,[MarshalAs(UnmanagedType.Bool)]bool inherit,uint flags,IntPtr env,string cwd,ref StartupInfo startup,out ProcessInfo process);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process,uint flags,StringBuilder name,ref uint size);
    [DllImport("kernel32.dll",SetLastError=true)]private static extern uint GetProcessId(SafeProcessHandle handle);
    [DllImport("kernel32.dll",SetLastError=true)]private static extern bool ProcessIdToSessionId(uint pid,out uint session);
    [DllImport("kernel32.dll",SetLastError=true)]private static extern uint WaitForSingleObject(SafeProcessHandle handle,uint ms);
    [DllImport("kernel32.dll",SetLastError=true)]private static extern bool GetExitCodeProcess(SafeProcessHandle handle,out uint code);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]private static extern SafeWaitHandle CreateJobObjectW(IntPtr attrs,string? name);
    [DllImport("kernel32.dll",SetLastError=true)]private static extern bool AssignProcessToJobObject(SafeWaitHandle job,SafeProcessHandle process);
    [DllImport("kernel32.dll",SetLastError=true)]private static extern bool IsProcessInJob(SafeProcessHandle process,SafeWaitHandle job,[MarshalAs(UnmanagedType.Bool)]out bool member);
    [DllImport("kernel32.dll",EntryPoint="QueryInformationJobObject",SetLastError=true)]private static extern bool QueryAccounting(SafeWaitHandle job,int info,out JobAccounting data,uint size,out uint returned);
    [DllImport("kernel32.dll",EntryPoint="QueryInformationJobObject",SetLastError=true)]private static extern bool QueryLimits(SafeWaitHandle job,int info,out JobExtendedLimits data,uint size,out uint returned);
    [DllImport("kernel32.dll",SetLastError=true)]private static extern bool GetHandleInformation(SafeHandle handle,out uint flags);
    [DllImport("kernel32.dll",SetLastError=true)]private static extern uint ResumeThread(SafeWaitHandle thread);
    [DllImport("kernel32.dll",SetLastError=true)]private static extern bool TerminateProcess(SafeProcessHandle process,uint exit);
}
