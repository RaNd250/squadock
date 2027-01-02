// SPDX-License-Identifier: AGPL-3.0-or-later
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using SquadDock.Core.Updates;

namespace SquadDock.Windows.Desktop;

/// <summary>Gated ordinary normal-user fixed portable dispatcher. No caller path,
/// user-controlled key, installer, UAC, arbitrary command or process shutdown.
/// Only separately reviewed maintenance sibling, actual same-owner kernel peer
/// and exact prepared state. All callbacks internal trusted UI/host only.</summary>
internal static class PortableInteractiveHandoff
{
    /// <summary>Read-only eligibility; no network, writes, or elevation.
    /// Currently false for every installation, and future initial-enrollment
    /// preparation only (terminal transaction rotation is not qualified).</summary>
    internal static bool MayOfferApply()
    {
        if(!PortableRuntimeActivation.Enabled||!PortableNativeStorage.VerifiedNormalInteractiveToken())return false;
        try
        {
            using var identity=WindowsIdentity.GetCurrent();string sid=identity.User?.Value??throw new UnauthorizedAccessException();
            using var root=PortableNativeStorage.OpenFixedPortableRoot(sid);
            if(!string.Equals(Environment.ProcessPath,Path.Combine(root.DirectoryPath,"App",PortablePayloadArchive.ExecutableName),StringComparison.OrdinalIgnoreCase))return false;
            var receipt=PortableQualificationPreparation.ReadReceipt(root,sid);
            var anchor=PortableQualificationPreparation.ReadAnchor(root);
            return anchor.InstallId==receipt.InstallId&&anchor.Phase==PortableStartupPhase.Enrolled&&
                PortableQualificationPreparation.MayStartFixedPortable();
        }
        catch(Exception){return false;}
    }

    /// <summary>Requires distinct explicit apply approval in addition to prior
    /// download approval. On true, UI may voluntarily close only while still
    /// idle and known safe. False/ambiguous leaves pending state for explicit
    /// inspection; never silently retries or forces party/client exit.</summary>
    internal static async Task<bool> PrepareAndLaunchAsync(InteractiveUpdateClient client,PortableStagedDownload staged,
        bool explicitSecondApproval,Func<bool> stillIdle,CancellationToken ct=default)
    {
        if(!explicitSecondApproval||!stillIdle()||!MayOfferApply())return false;
        try
        {
            var prepared=await PortableQualificationPreparation.PrepareReviewedAsync(client,staged,true,ct).ConfigureAwait(false);
            if(!stillIdle())return false;
            using var context=PreparedContext.Open(requireApp:true,prepared,ct);
            using var process=Process.GetCurrentProcess();
            using var self=PeerProof.HoldCurrent(context.AppPath,context.OwnerSid,(uint)process.SessionId);
            string correlation=Correlation.Create(prepared.TransactionId,checked((uint)Environment.ProcessId));
            byte[] challenge=Challenge(correlation,prepared);
            using var listener=new NamedPipeServerStream(correlation,PipeDirection.InOut,1,PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
            if(!stillIdle()||!await client.ReverifyAsync(context.Notice,prepared.Baseline.Release.Version,ct).ConfigureAwait(false))return false;
            context.VerifyFresh(ct);
            // Ordinary normal-user shell open, preserves the Windows Internet
            // mark/normal warning. No runas verb or elevated fallback. Fixed
            // separately reviewed image, canonical correlation only.
            var start=new ProcessStartInfo(context.MaintenancePath){UseShellExecute=true,WorkingDirectory=Path.GetDirectoryName(context.MaintenancePath)!,
                Arguments="--portable-apply "+correlation};
            using var child=await Task.Run(()=>Process.Start(start),CancellationToken.None).ConfigureAwait(false)
                ??throw new IOException("Reviewed portable maintenance launch unavailable.");
            using var peer=PeerProof.HoldExpected(child.SafeHandle,context.MaintenancePath,context.OwnerSid,(uint)process.SessionId);
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromMinutes(3));var token=timeout.Token;
            await listener.WaitForConnectionAsync(token).ConfigureAwait(false);
            void Live()
            {
                token.ThrowIfCancellationRequested();context.VerifyFresh(token);
                if(!listener.IsConnected||!self.Verify(()=>checked((uint)Environment.ProcessId))||
                    !peer.Verify(()=>ClientPid(listener.SafePipeHandle))||!stillIdle())
                    throw new UnauthorizedAccessException("Portable app/maintenance/idle identity changed.");
            }
            Live();await WriteFrame(listener,challenge,1,token).ConfigureAwait(false); // confirm exact prepared apply
            if(await ReadFrame(listener,challenge,token).ConfigureAwait(false)!=2)return false; // accepted exact target
            Live();await WriteFrame(listener,challenge,3,token).ConfigureAwait(false); // final voluntary exit intent
            // Caller must still observe idle and voluntarily close. On any
            // ambiguity the maintenance process waits only this actual app and
            // requires clean EOF+exit zero; never closes it itself.
            return true;
        }
        catch(Exception){return false;}
    }

    /// <summary>Fixed standalone asInvoker dispatch. The caller supplies only
    /// fixed correlation, not release/path or args. Real immutable GitHub API
    /// verification, actual normal app exit proof, then exact native store.
    /// No positive production activation until reviewed qualification passes.</summary>
    internal static async Task<int> RunMaintenanceAsync(string[] args,
        Func<PortableManagedClosure,Func<SafeProcessHandle?,CancellationToken,bool>,CancellationToken,Task<PortableHealthResult>> qualifiedHealth,
        CancellationToken ct=default)
    {
        if(!PortableRuntimeActivation.Enabled||args is not ["--portable-apply",var name]||
            !Correlation.Parse(name,out uint expectedPid,out Guid transaction)||!PortableNativeStorage.VerifiedNormalInteractiveToken())return 5;
        try
        {
            using var context=PreparedContext.Open(requireApp:false,null,ct);
            if(context.Journal.TransactionId!=transaction)return 5;
            using var process=Process.GetCurrentProcess();
            using var self=PeerProof.HoldCurrent(context.MaintenancePath,context.OwnerSid,(uint)process.SessionId);
            using var client=new InteractiveUpdateClient();
            if(!await client.ReverifyAsync(context.Notice,context.Journal.Baseline.Release.Version,ct).ConfigureAwait(false))return 5;
            using var pipe=new NamedPipeClientStream(".",name,PipeDirection.InOut,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromMinutes(3));var token=timeout.Token;
            await pipe.ConnectAsync(15000,token).ConfigureAwait(false);
            uint pid=ServerPid(pipe.SafePipeHandle);
            if(pid!=expectedPid||pid==0)return 5;
            // Only kernel-owned actual local pipe peer PID, independently
            // rechecked against exact fixed app path/token/session and held
            // process before and after each frame. No arbitrary caller PID.
            using var peer=PeerProof.HoldKernelPeer(pipe.SafePipeHandle,expectedPid,context.AppPath,context.OwnerSid,(uint)process.SessionId);
            var journal=context.Journal;var notice=context.Notice;byte[] challenge=Challenge(name,journal);
            void Live()
            {
                token.ThrowIfCancellationRequested();context.VerifyFresh(token);
                if(!pipe.IsConnected||!self.Verify(()=>checked((uint)Environment.ProcessId))||
                    !peer.Verify(()=>ServerPid(pipe.SafePipeHandle)))throw new UnauthorizedAccessException("Exact portable handoff peer changed.");
            }
            Live();if(await ReadFrame(pipe,challenge,token).ConfigureAwait(false)!=1)return 5;Live();
            await WriteFrame(pipe,challenge,2,token).ConfigureAwait(false);
            using var exitWindow=CancellationTokenSource.CreateLinkedTokenSource(token);exitWindow.CancelAfter(TimeSpan.FromSeconds(45));
            if(await ReadFrame(pipe,challenge,exitWindow.Token).ConfigureAwait(false)!=3)return 5;
            byte[] eof=new byte[1];
            if(await pipe.ReadAsync(eof,exitWindow.Token).ConfigureAwait(false)!=0||!await peer.WaitExactExitZeroAsync(exitWindow.Token).ConfigureAwait(false))return 5;
            // All held App/target/maintenance source observation handles are
            // released before the transaction obtains its own native ownership.
            // Peer is the exact previously held process and known normal exit.
            context.Dispose();pipe.Dispose();
            if(!self.ExitIdentityStillCurrent()||!peer.CompletedExitZero())return 5;
            var result=await PortableFixedApplyStore.ApplyReviewedAsync(client,notice,journal,true,qualifiedHealth,ct).ConfigureAwait(false);
            return result switch{PortableApplyResult.Completed=>0,PortableApplyResult.RolledBack=>6,_=>5};
        }
        catch(Exception){return 5;}
    }

    private sealed class PreparedContext:IDisposable
    {
        private readonly PortableNativeStorage _root;private readonly PortableManagedClosure _app,_target;
        private readonly PortableQualificationPreparation.HeldMaintenance _maintenance;
        private readonly PortableFixedApplyStore.BootstrapReceipt _receipt;private readonly PortableStartupAnchor _anchor;private bool _disposed;
        internal PortableApplyJournal Journal{get;}
        internal InteractiveReleaseNotice Notice{get;}
        internal string OwnerSid=>_receipt.OwnerSid;internal string AppPath=>_app.ExecutablePath;internal string MaintenancePath=>_maintenance.ExecutablePath;
        private PreparedContext(PortableNativeStorage root,PortableManagedClosure app,PortableManagedClosure target,
            PortableQualificationPreparation.HeldMaintenance maintenance,PortableFixedApplyStore.BootstrapReceipt receipt,
            PortableStartupAnchor anchor,PortableApplyJournal journal)
        {_root=root;_app=app;_target=target;_maintenance=maintenance;_receipt=receipt;_anchor=anchor;Journal=journal;Notice=ToNotice(journal.Target.Release);}
        internal static PreparedContext Open(bool requireApp,PortableApplyJournal? exact,CancellationToken ct)
        {
            if(!PortableNativeStorage.VerifiedNormalInteractiveToken())throw new UnauthorizedAccessException();
            using var identity=WindowsIdentity.GetCurrent();string sid=identity.User?.Value??throw new UnauthorizedAccessException();
            var root=PortableNativeStorage.OpenFixedPortableRoot(sid);
            PortableManagedClosure? app=null,target=null;PortableQualificationPreparation.HeldMaintenance? maintenance=null;
            try
            {
                var receipt=PortableQualificationPreparation.ReadReceipt(root,sid);
                var anchor=PortableQualificationPreparation.ReadAnchor(root);
                var journal=ReadJournal(root);
                if(journal.Phase!=PortableApplyPhase.Prepared||journal.Revision!=0||exact is not null&&journal!=exact||
                    anchor.InstallId!=receipt.InstallId||!anchor.MatchesPending(journal)||receipt.Baseline!=journal.Baseline)
                    throw new UnauthorizedAccessException("Exact prepared portable handoff unavailable.");
                string targetName="Target-"+journal.TransactionId.ToString("N");
                PortableQualificationPreparation.RequireNames(root,["App",PortableFixedApplyStore.MaintenanceName,PortableFixedApplyStore.ReceiptName,
                    PortableFixedApplyStore.AnchorName,PortableFixedApplyStore.JournalName,targetName]);
                app=PortableManagedClosure.Open(Path.Combine(root.DirectoryPath,"App"),journal.Baseline,sid,ct);
                target=PortableManagedClosure.Open(Path.Combine(root.DirectoryPath,targetName),journal.Target,sid,ct);
                maintenance=PortableQualificationPreparation.OpenMaintenance(root,receipt,sid,ct);
                string expected=requireApp?app.ExecutablePath:maintenance.ExecutablePath;
                if(!string.Equals(Environment.ProcessPath,expected,StringComparison.OrdinalIgnoreCase))
                    throw new UnauthorizedAccessException("Only actual fixed app/maintenance process may enter handoff.");
                var result=new PreparedContext(root,app,target,maintenance,receipt,anchor,journal);result.VerifyFresh(ct);return result;
            }
            catch{maintenance?.Dispose();target?.Dispose();app?.Dispose();root.Dispose();throw;}
        }
        internal void VerifyFresh(CancellationToken ct)
        {
            if(_disposed)throw new ObjectDisposedException(nameof(PreparedContext));ct.ThrowIfCancellationRequested();_root.Verify();
            if(PortableQualificationPreparation.ReadReceipt(_root,OwnerSid)!=_receipt||PortableQualificationPreparation.ReadAnchor(_root)!=_anchor||ReadJournal(_root)!=Journal)
                throw new UnauthorizedAccessException("Portable handoff receipt/anchor/journal changed.");
            _maintenance.Verify();_app.VerifyFresh(ct);_target.VerifyFresh(ct);
        }
        private static PortableApplyJournal ReadJournal(PortableNativeStorage root)
        {using var file=root.OpenRead(Path.Combine(root.DirectoryPath,PortableFixedApplyStore.JournalName));return PortableApplyJournalCodec.Decode(PortableFixedApplyStore.ReadBounded(file,PortableApplyJournalCodec.MaxBytes));}
        private static InteractiveReleaseNotice ToNotice(PortableReleaseIdentity id)
        {
            int beta=int.Parse(id.Tag[(id.Tag.LastIndexOf('.')+1)..],System.Globalization.CultureInfo.InvariantCulture);
            return new(GitHubUpdate.ParseVersion(id.Version),beta,id.Tag,id.ReleaseId,id.AssetId,id.ArchiveName,id.ArchiveSize,id.ArchiveSha256,true,
                new Uri($"https://github.com/{GitHubUpdate.Repository}/releases/tag/{id.Tag}"),"",id.SourceCommit);
        }
        public void Dispose(){if(_disposed)return;_disposed=true;_maintenance.Dispose();_target.Dispose();_app.Dispose();_root.Dispose();}
    }

    private static class Correlation
    {
        private const string Prefix="Squadock.PortableHandoff.v1.";
        internal static string Create(Guid transaction,uint pid)
        {if(transaction==Guid.Empty||pid==0)throw new InvalidDataException();return Prefix+pid.ToString(System.Globalization.CultureInfo.InvariantCulture)+"."+transaction.ToString("N")+"."+Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();}
        internal static bool Parse(string name,out uint pid,out Guid transaction)
        {
            pid=0;transaction=Guid.Empty;
            var match=Regex.Match(name,@"\ASquadock\.PortableHandoff\.v1\.([1-9][0-9]{0,9})\.([0-9a-f]{32})\.([0-9a-f]{64})\z",RegexOptions.CultureInvariant);
            return match.Success&&uint.TryParse(match.Groups[1].Value,out pid)&&pid>0&&Guid.TryParseExact(match.Groups[2].Value,"N",out transaction)&&transaction!=Guid.Empty&&match.Groups[3].Value.Any(c=>c!='0');
        }
    }
    private static byte[] Challenge(string correlation,PortableApplyJournal journal)=>SHA256.HashData([.."SPH1"u8,..Encoding.ASCII.GetBytes(correlation),..PortableApplyJournalCodec.Encode(journal)]);
    private static async Task WriteFrame(PipeStream pipe,byte[] challenge,byte code,CancellationToken ct)
    {
        if(code is <1 or >3||challenge.Length!=32)throw new InvalidDataException("Invalid portable handoff frame.");
        byte[] frame=[.."SPH1"u8,..challenge,code];await pipe.WriteAsync(frame,ct).ConfigureAwait(false);await pipe.FlushAsync(ct).ConfigureAwait(false);
    }
    private static async Task<byte> ReadFrame(PipeStream pipe,byte[] challenge,CancellationToken ct)
    {
        byte[] frame=new byte[37];await pipe.ReadExactlyAsync(frame,ct).ConfigureAwait(false);
        if(!frame.AsSpan(0,4).SequenceEqual("SPH1"u8)||!CryptographicOperations.FixedTimeEquals(frame.AsSpan(4,32),challenge)||frame[^1] is <1 or >3)
            throw new InvalidDataException("Invalid portable handoff frame.");return frame[^1];
    }
    private static uint ClientPid(SafePipeHandle pipe)=>GetNamedPipeClientProcessId(pipe,out uint pid)?pid:0;
    private static uint ServerPid(SafePipeHandle pipe)=>GetNamedPipeServerProcessId(pipe,out uint pid)?pid:0;
    [DllImport("kernel32.dll")]private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe,out uint processId);
    [DllImport("kernel32.dll")]private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe,out uint processId);

    private sealed class PeerProof:IDisposable
    {
        private readonly SafeProcessHandle _process;private readonly string _image,_sid;private readonly uint _session,_pid;private bool _disposed;
        private PeerProof(SafeProcessHandle process,string image,string sid,uint session)
        {_process=process;_image=image;_sid=sid;_session=session;_pid=GetProcessId(process);if(!Verify(()=>_pid)){_process.Dispose();throw new UnauthorizedAccessException("Exact normal portable peer unavailable.");}}
        internal static PeerProof HoldCurrent(string path,string sid,uint session)
        {
            var handle=OpenProcess(0x00101000,false,checked((uint)Environment.ProcessId));
            if(handle.IsInvalid){int e=Marshal.GetLastWin32Error();handle.Dispose();throw new Win32Exception(e);}
            return new(handle,path,sid,session);
        }
        internal static PeerProof HoldExpected(SafeProcessHandle actual,string path,string sid,uint session)
        {
            if(actual.IsInvalid||actual.IsClosed||!DuplicateHandle(GetCurrentProcess(),actual,GetCurrentProcess(),out SafeProcessHandle copy,0,false,2))
                throw new UnauthorizedAccessException("Actual launched portable maintenance process unavailable.");
            return new(copy,path,sid,session);
        }
        internal static PeerProof HoldKernelPeer(SafePipeHandle pipe,uint expected,string path,string sid,uint session)
        {
            uint pid=ServerPid(pipe);if(pid==0||pid!=expected)throw new UnauthorizedAccessException();
            var handle=OpenProcess(0x00101000,false,pid);
            if(handle.IsInvalid){int e=Marshal.GetLastWin32Error();handle.Dispose();throw new Win32Exception(e);}
            var proof=new PeerProof(handle,path,sid,session);
            if(!proof.Verify(()=>ServerPid(pipe))){proof.Dispose();throw new UnauthorizedAccessException("Kernel portable app peer changed.");}
            return proof;
        }
        internal bool Verify(Func<uint> kernelPid)
        {
            try
            {
                if(_disposed||_pid==0||_session==0||kernelPid()!=_pid||GetProcessId(_process)!=_pid||WaitForSingleObject(_process,0)!=258||
                    !ProcessIdToSessionId(_pid,out uint session)||session!=_session)return false;
                var path=new StringBuilder(32768);uint size=(uint)path.Capacity;
                if(!QueryFullProcessImageNameW(_process,0,path,ref size)||size==0||!string.Equals(path.ToString(),_image,StringComparison.OrdinalIgnoreCase)||
                    !OpenProcessToken(_process,8,out var token))return false;
                using(token)
                using(var identity=new WindowsIdentity(token.DangerousGetHandle()))
                {
                    if(identity.User?.Value!=_sid||identity.IsSystem||new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)||
                        !Int(token,8,1)||!Int(token,20,0)||!Int(token,12,(int)_session)||!Int(token,29,0))return false;
                }
                return kernelPid()==_pid&&GetProcessId(_process)==_pid&&WaitForSingleObject(_process,0)==258;
            }
            catch(Exception){return false;}
        }
        private static bool Int(SafeAccessTokenHandle token,int field,int expected)=>GetTokenInformation(token,field,out int got,sizeof(int),out int n)&&n==sizeof(int)&&got==expected;
        internal bool CompletedExitZero()=>!_disposed&&!_process.IsInvalid&&!_process.IsClosed&&GetProcessId(_process)==_pid&&
            WaitForSingleObject(_process,0)==0&&GetExitCodeProcess(_process,out uint code)&&code==0;
        internal bool ExitIdentityStillCurrent()=>Verify(()=>checked((uint)Environment.ProcessId));
        internal async Task<bool> WaitExactExitZeroAsync(CancellationToken ct)
        {while(true){ct.ThrowIfCancellationRequested();if(_disposed||GetProcessId(_process)!=_pid)return false;uint wait=WaitForSingleObject(_process,0);if(wait==0)return CompletedExitZero();if(wait!=258)return false;await Task.Delay(100,ct).ConfigureAwait(false);}}
        public void Dispose(){if(!_disposed){_disposed=true;_process.Dispose();}}
        [DllImport("kernel32.dll",SetLastError=true)]private static extern SafeProcessHandle OpenProcess(uint access,bool inherit,uint pid);
        [DllImport("kernel32.dll")]private static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll",SetLastError=true)]private static extern bool DuplicateHandle(IntPtr source,SafeProcessHandle handle,IntPtr target,out SafeProcessHandle copy,uint access,bool inherit,uint options);
        [DllImport("kernel32.dll")]private static extern uint GetProcessId(SafeProcessHandle process);
        [DllImport("kernel32.dll")]private static extern uint WaitForSingleObject(SafeProcessHandle process,uint milliseconds);
        [DllImport("kernel32.dll",SetLastError=true)]private static extern bool GetExitCodeProcess(SafeProcessHandle process,out uint code);
        [DllImport("kernel32.dll",SetLastError=true)]private static extern bool ProcessIdToSessionId(uint process,out uint session);
        [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true,ExactSpelling=true)]private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process,uint flags,StringBuilder path,ref uint size);
        [DllImport("advapi32.dll",SetLastError=true)]private static extern bool OpenProcessToken(SafeProcessHandle process,uint access,out SafeAccessTokenHandle token);
        [DllImport("advapi32.dll",SetLastError=true)]private static extern bool GetTokenInformation(SafeAccessTokenHandle token,int field,out int value,int size,out int returned);
    }
}
