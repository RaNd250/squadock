// SPDX-License-Identifier: AGPL-3.0-or-later
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;
using SquadDock.Core.Updates;

namespace SquadDock.Windows.Desktop;

/// <summary>Concrete fixed normal-user portable filesystem transaction adapter.
/// No production dispatch, bootstrap provisioning, automatic health execution or
/// activation. Only a separately reviewed already-installed standalone normal
/// maintenance component may open; QA/user must independently provision exact
/// initial portable closure and receipt. Program Files and user data excluded.</summary>
internal sealed class PortableFixedApplyStore:IPortableDirectoryApplyStore,IDisposable
{
    internal const string ReceiptName="PORTABLE-BOOTSTRAP.json",JournalName="ApplyJournal.json",AnchorName="StartupAnchor.json";
    internal const string MaintenanceName="Maintenance",MaintenanceExe="Squadock.PortableMaintenance.exe";
    internal sealed record BootstrapReceipt(Guid InstallId,string OwnerSid,string MaintenanceExeSha256,PortablePayloadProof Baseline);
    private static readonly JsonSerializerOptions JsonOptions=new(){UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow,MaxDepth=5};
    private readonly PortableNativeStorage _root;private readonly string _sid;
    private readonly Mutex _global,_local;private readonly SafeFileHandle _maintenanceDir;
    private readonly PortableNativeStorage.FileIdentity _maintenanceDirId,_maintenanceExeId;
    private readonly FileStream _maintenanceExe;private readonly BootstrapReceipt _receipt;
    private readonly PortableApplyJournal _reviewed;
    private readonly Func<PortableManagedClosure,Func<SafeProcessHandle?,CancellationToken,bool>,CancellationToken,Task<PortableHealthResult>> _health;
    private readonly PortableStartupAnchor _pendingAnchor;
    private PortableManagedClosure? _uncertainClosure;
    private bool _disposed,_unconfirmed;
    private static PortableFixedApplyStore? _heldUncertain;
    private string Root=>_root.DirectoryPath;
    private string JournalPath=>Path.Combine(Root,JournalName);
    private string MaintenancePath=>Path.Combine(Root,MaintenanceName);
    private PortableFixedApplyStore(PortableNativeStorage root,string sid,Mutex global,Mutex local,SafeFileHandle maintenanceDir,
        PortableNativeStorage.FileIdentity dirId,FileStream maintenanceExe,PortableNativeStorage.FileIdentity exeId,BootstrapReceipt receipt,
        PortableApplyJournal reviewed,PortableStartupAnchor pendingAnchor,
        Func<PortableManagedClosure,Func<SafeProcessHandle?,CancellationToken,bool>,CancellationToken,Task<PortableHealthResult>> health)
    {_root=root;_sid=sid;_global=global;_local=local;_maintenanceDir=maintenanceDir;_maintenanceDirId=dirId;_maintenanceExe=maintenanceExe;_maintenanceExeId=exeId;_receipt=receipt;_reviewed=reviewed;_pendingAnchor=pendingAnchor;_health=health;}

    // This is a fixed host port, not callable from app UI/IPC today. The health
    // callback belongs only to a separately reviewed bounded normal-user
    // offline test host which independently verifies complete process-tree exit.
    // Unknown or missing health proof MUST NOT start apply.
    internal static async Task<PortableApplyResult> ApplyReviewedAsync(InteractiveUpdateClient client,InteractiveReleaseNotice approved,
        PortableApplyJournal exactPrepared,bool explicitApproval,
        Func<PortableManagedClosure,Func<SafeProcessHandle?,CancellationToken,bool>,CancellationToken,Task<PortableHealthResult>> independentlyQualifiedHealth,
        CancellationToken ct=default)
    {
        if(!explicitApproval||independentlyQualifiedHealth is null||exactPrepared.Phase!=PortableApplyPhase.Prepared||
            !Matches(approved,exactPrepared.Target.Release)||!await client.ReverifyAsync(approved,exactPrepared.Baseline.Release.Version,ct).ConfigureAwait(false))
            return PortableApplyResult.Blocked;
        using var store=Open(exactPrepared,independentlyQualifiedHealth,ct);
        // Reconfirm immutable release after obtaining native ownership; no
        // remote instruction, arbitrary path or unapproved different version.
        if(!await client.ReverifyAsync(approved,exactPrepared.Baseline.Release.Version,ct).ConfigureAwait(false))return PortableApplyResult.Blocked;
        return await new PortableDirectoryTransaction(store).ApplyPreparedAsync(exactPrepared,true,ct).ConfigureAwait(false);
    }
    private static bool Matches(InteractiveReleaseNotice notice,PortableReleaseIdentity id)=>notice.CanDownload&&notice.BetaNumber is not null&&
        notice.Version.ToString()==id.Version&&notice.Tag==id.Tag&&notice.ReleaseId==id.ReleaseId&&notice.AssetId==id.AssetId&&
        notice.ZipName==id.ArchiveName&&notice.Size==id.ArchiveSize&&notice.Sha256==id.ArchiveSha256&&notice.SourceCommit==id.SourceCommit;

    private static PortableFixedApplyStore Open(PortableApplyJournal reviewed,
        Func<PortableManagedClosure,Func<SafeProcessHandle?,CancellationToken,bool>,CancellationToken,Task<PortableHealthResult>> health,CancellationToken ct)
    {
        if(!OperatingSystem.IsWindows()||!Environment.Is64BitOperatingSystem||!Environment.Is64BitProcess||
            !PortableNativeStorage.VerifiedNormalInteractiveToken()||!Environment.UserInteractive||Volatile.Read(ref _heldUncertain) is not null)
            throw new UnauthorizedAccessException("Normal portable maintenance identity unavailable.");
        using var user=WindowsIdentity.GetCurrent();using var process=Process.GetCurrentProcess();string sid=user.User?.Value??"";
        if(user.IsSystem||process.SessionId==0||!PortableNativeStorage.ValidOwnerSid(sid))throw new UnauthorizedAccessException("Normal account unavailable.");
        var root=PortableNativeStorage.OpenFixedPortableRoot(sid);
        Mutex? global=null,local=null;SafeFileHandle? dir=null;FileStream? exe=null;
        try
        {
            string maintenance=Path.Combine(root.DirectoryPath,MaintenanceName),image=Path.Combine(maintenance,MaintenanceExe);
            if(!string.Equals(Environment.ProcessPath,image,StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("Only separately installed fixed normal portable maintenance process may apply.");
            byte[] receiptBytes;using(var r=root.OpenRead(Path.Combine(root.DirectoryPath,ReceiptName)))receiptBytes=ReadBounded(r,16384);
            var receipt=JsonSerializer.Deserialize<BootstrapReceipt>(receiptBytes,JsonOptions)??throw new InvalidDataException("Portable bootstrap receipt missing.");
            if(!receiptBytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(receipt,JsonOptions))||receipt.InstallId==Guid.Empty||
                receipt.OwnerSid!=sid||receipt.Baseline!=reviewed.Baseline||!Digest(receipt.MaintenanceExeSha256))
                throw new UnauthorizedAccessException("Exact independently reviewed portable bootstrap receipt unavailable.");
            PortableStartupAnchor pending;
            using(var a=root.OpenRead(Path.Combine(root.DirectoryPath,AnchorName)))pending=PortableStartupAnchorCodec.Decode(ReadBounded(a,PortableStartupAnchorCodec.MaxBytes));
            if(pending.InstallId!=receipt.InstallId||!pending.MatchesPending(reviewed))
                throw new UnauthorizedAccessException("Mandatory exact pending startup anchor unavailable.");
            dir=PortableNativeStorage.PinOwnedDirectory(maintenance,sid,out var dirId);
            if(!Directory.EnumerateFileSystemEntries(maintenance).Select(Path.GetFileName).SequenceEqual([MaintenanceExe]))
                throw new InvalidDataException("Portable maintenance must be exact separately reviewed standalone component.");
            exe=PortableNativeStorage.OpenOwnedTreeFile(image,sid,out var exeId);
            if(exe.Length is <1 or >PortablePayloadArchive.MaxMemberBytes||Hash(exe,ct)!=receipt.MaintenanceExeSha256||!PortablePayloadArchive.IsX64Executable(exe))
                throw new CryptographicException("Exact reviewed portable maintenance component differs.");
            var info=FileVersionInfo.GetVersionInfo(image);
            if(info.ProductName!="Squadock Portable Maintenance")throw new InvalidDataException("Portable maintenance product identity differs.");
            global=new Mutex(false,@"Global\SquadDock.Windows.MachineMaintenance",out bool globalNew);
            if(!globalNew)throw new IOException("Machine maintenance marker already active.");
            local=new Mutex(false,@"Local\SquadDock.Windows.Maintenance",out bool localNew);
            if(!localNew)throw new IOException("Local maintenance marker already active.");
            var store=new PortableFixedApplyStore(root,sid,global,local,dir,dirId,exe,exeId,receipt,reviewed,pending,health);
            if(!store.VerifyIdleMaintenance()||store.ReadJournal()!=reviewed)throw new InvalidDataException("Portable apply is not exactly prepared and idle.");
            store.VerifyRootNames();return store;
        }
        catch{exe?.Dispose();dir?.Dispose();local?.Dispose();global?.Dispose();root.Dispose();throw;}
    }
    private string PathFor(PortableTreeSlot slot)=>Path.Combine(Root,slot switch
    {
        PortableTreeSlot.App=>"App",PortableTreeSlot.PreparedTarget=>"Target-"+_reviewed.TransactionId.ToString("N"),
        PortableTreeSlot.Previous=>"Previous-"+_reviewed.TransactionId.ToString("N"),
        PortableTreeSlot.RejectedTarget=>"Rejected-"+_reviewed.TransactionId.ToString("N"),
        _=>throw new InvalidDataException("Unknown portable role.")
    });
    private void VerifyRootNames()
    {
        _root.Verify();var permitted=new HashSet<string>(StringComparer.Ordinal)
        {ReceiptName,JournalName,AnchorName,MaintenanceName,Path.GetFileName(PathFor(PortableTreeSlot.App)),
            Path.GetFileName(PathFor(PortableTreeSlot.PreparedTarget)),Path.GetFileName(PathFor(PortableTreeSlot.Previous)),Path.GetFileName(PathFor(PortableTreeSlot.RejectedTarget))};
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(string path in Directory.EnumerateFileSystemEntries(Root))
            if(!permitted.Contains(Path.GetFileName(path))||!seen.Add(Path.GetFileName(path)))
                throw new InvalidDataException("Unrecognized fixed portable root content; leave untouched.");
        if(!seen.Contains(ReceiptName)||!seen.Contains(JournalName)||!seen.Contains(AnchorName)||!seen.Contains(MaintenanceName))
            throw new InvalidDataException("Portable root enrollment incomplete.");
    }
    private void VerifyMaintenance()
    {
        if(_disposed||!PortableNativeStorage.VerifiedNormalInteractiveToken()||_global.SafeWaitHandle.IsClosed||_global.SafeWaitHandle.IsInvalid||
            _local.SafeWaitHandle.IsClosed||_local.SafeWaitHandle.IsInvalid)throw new UnauthorizedAccessException("Portable maintenance guard lost.");
        _root.Verify();PortableNativeStorage.VerifyOwnedDirectory(_maintenanceDir,MaintenancePath,_maintenanceDirId,_sid);
        PortableNativeStorage.VerifyOwnedTreeFile(_maintenanceExe.SafeFileHandle,Path.Combine(MaintenancePath,MaintenanceExe),_maintenanceExeId,_sid);
        using var r=_root.OpenRead(Path.Combine(Root,ReceiptName));
        if(!ReadBounded(r,16384).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(_receipt,JsonOptions)))
            throw new UnauthorizedAccessException("Portable bootstrap receipt changed.");
    }
    public bool VerifyIdleMaintenance()
    {
        try{VerifyMaintenance();return NoClientProcesses();}catch(Exception){return false;}
    }
    public PortableApplyJournal ReadJournal()
    {
        VerifyMaintenance();using var file=_root.OpenRead(JournalPath);
        var head=PortableApplyJournalCodec.Decode(ReadBounded(file,PortableApplyJournalCodec.MaxBytes));
        if(head.TransactionId!=_reviewed.TransactionId||head.Baseline!=_reviewed.Baseline||head.Target!=_reviewed.Target)
            throw new UnauthorizedAccessException("Portable journal identity changed.");
        var anchor=ReadAnchor();
        if(anchor!=_pendingAnchor&&(!head.Terminal||anchor!=_pendingAnchor.Complete(head)))
            throw new UnauthorizedAccessException("Portable startup anchor and journal diverged.");
        return head;
    }
    private PortableStartupAnchor ReadAnchor()
    {using var file=_root.OpenRead(Path.Combine(Root,AnchorName));return PortableStartupAnchorCodec.Decode(ReadBounded(file,PortableStartupAnchorCodec.MaxBytes));}
    public void CommitJournal(PortableApplyJournal expected,PortableApplyJournal next)
    {
        if(!VerifyIdleMaintenance()||ReadJournal()!=expected||ReadAnchor()!=_pendingAnchor||next.TransactionId!=expected.TransactionId||
            next.Baseline!=expected.Baseline||next.Target!=expected.Target||next.Revision!=expected.Revision+1)
            throw new UnauthorizedAccessException("Portable journal commit identity changed.");
        ReplaceState(JournalName,PortableApplyJournalCodec.Encode(next),PortableApplyJournalCodec.MaxBytes,
            ()=>ReadJournal()==expected&&ReadAnchor()==_pendingAnchor);
        // Terminal journal first, then atomically advance mandatory startup
        // anchor. Crash/failure in between leaves Pending, never starts App.
        if(next.Terminal)
            ReplaceState(AnchorName,PortableStartupAnchorCodec.Encode(_pendingAnchor.Complete(next)),PortableStartupAnchorCodec.MaxBytes,
                ()=>ReadJournal()==next&&ReadAnchor()==_pendingAnchor);
        VerifyRootNames();
    }
    private void ReplaceState(string fixedName,byte[] bytes,int maximum,Func<bool> expected)
    {
        VerifyRootNames();string temp=Path.Combine(Root,"StateNext-"+Guid.NewGuid().ToString("N")+".tmp");
        string destination=Path.Combine(Root,fixedName);PortableNativeStorage.FileIdentity id;
        using(var file=_root.CreateNewFile(temp))
        {id=_root.VerifyFile(file.SafeFileHandle,temp);file.Write(bytes);file.Flush(true);file.Position=0;if(!ReadBounded(file,maximum).AsSpan().SequenceEqual(bytes))throw new IOException("Portable state readback differs.");}
        if(!VerifyIdleMaintenance()||!expected())throw new UnauthorizedAccessException("Portable state changed before atomic replacement.");
        if(!MoveFileExW(temp,destination,0x9))throw new Win32Exception(Marshal.GetLastWin32Error(),"Portable state atomic replace failed.");
        using(var file=_root.OpenRead(destination))
        {_root.RequireFileIdentity(file.SafeFileHandle,destination,id);if(!ReadBounded(file,maximum).AsSpan().SequenceEqual(bytes))throw new IOException("Portable state replacement differs.");}
    }
    public bool PositivelyAbsent(PortableTreeSlot slot)
    {
        VerifyMaintenance();return !Directory.EnumerateFileSystemEntries(Root).Any(x=>string.Equals(x,PathFor(slot),StringComparison.OrdinalIgnoreCase));
    }
    public bool VerifyTree(PortableTreeSlot slot,PortablePayloadProof exact,CancellationToken ct)
    {
        try{VerifyMaintenance();VerifyRootNames();_=VerifyManagedTree(PathFor(slot),exact,_sid,ct);return true;}
        catch(Exception){return false;}
    }
    public void RenameExact(PortableTreeSlot source,PortableTreeSlot destination,PortablePayloadProof exact,CancellationToken ct)
    {
        if(!VerifyIdleMaintenance()||source==destination||!PositivelyAbsent(destination))throw new UnauthorizedAccessException("Portable rename guard unavailable.");
        VerifyRootNames();string from=PathFor(source),to=PathFor(destination);
        var id=VerifyManagedTree(from,exact,_sid,ct);
        using(var dir=PortableNativeStorage.PinOwnedDirectory(from,_sid,out var current))
            if(current!=id)throw new UnauthorizedAccessException("Portable source directory identity changed.");
        if(!VerifyIdleMaintenance()||!PositivelyAbsent(destination))throw new UnauthorizedAccessException("Portable rename destination changed.");
        _root.Verify();ct.ThrowIfCancellationRequested();
        // Sibling directories on the same fixed volume, no replace/copy.
        // Full closure and initial directory ID checked again after the move.
        if(!MoveFileExW(from,to,8))throw new Win32Exception(Marshal.GetLastWin32Error(),"Portable directory rename failed.");
        if(!PositivelyAbsent(source)||VerifyManagedTree(to,exact,_sid,ct)!=id)throw new UnauthorizedAccessException("Portable directory rename identity differs.");
        VerifyRootNames();
    }
    public async Task<PortableHealthResult> VerifyPublishedNormalHealthAsync(PortablePayloadProof exact,CancellationToken ct)
    {
        PortableManagedClosure? closure=null;
        if(!VerifyIdleMaintenance()||!VerifyTree(PortableTreeSlot.App,exact,ct))return PortableHealthResult.Unconfirmed;
        try
        {
            closure=PortableManagedClosure.Open(PathFor(PortableTreeSlot.App),exact,_sid,ct);
            bool Boundary(SafeProcessHandle? child,CancellationToken token)
            {
                try
                {
                    token.ThrowIfCancellationRequested();VerifyMaintenance();
                    var head=ReadJournal();
                    if(head.Phase!=PortableApplyPhase.TargetPublished||head.Target!=exact||ReadAnchor()!=_pendingAnchor)return false;
                    closure.VerifyFresh(token);
                    if(child is null)return NoClientProcesses();
                    uint? pid=VerifyExactNormalChild(child,closure.ExecutablePath,_sid);
                    return pid is not null&&NoClientProcesses(pid)&&VerifyExactNormalChild(child,closure.ExecutablePath,_sid)==pid;
                }
                catch(Exception){return false;}
            }
            if(!Boundary(null,ct))return PortableHealthResult.Unconfirmed;
            var health=await _health(closure,Boundary,ct).ConfigureAwait(false);
            if(health==PortableHealthResult.Unconfirmed||!Boundary(null,ct))
            {_unconfirmed=true;_uncertainClosure=closure;Interlocked.CompareExchange(ref _heldUncertain,this,null);return PortableHealthResult.Unconfirmed;}
            closure.VerifyFresh(ct);
            return health;
        }
        catch(Exception){_unconfirmed=true;_uncertainClosure=closure;Interlocked.CompareExchange(ref _heldUncertain,this,null);return PortableHealthResult.Unconfirmed;}
        finally{if(!_unconfirmed)closure?.Dispose();}
    }
    private static PortableNativeStorage.FileIdentity VerifyManagedTree(string path,PortablePayloadProof proof,string sid,CancellationToken ct)
    {using var closure=PortableManagedClosure.Open(path,proof,sid,ct);return closure.RootIdentity;}

    private static uint? VerifyExactNormalChild(SafeProcessHandle child,string exactImage,string sid)
    {
        if(child.IsInvalid||child.IsClosed||WaitForSingleObject(child,0)!=258)return null;
        uint pid=GetProcessId(child);using var current=Process.GetCurrentProcess();
        if(pid==0||!ProcessIdToSessionId(pid,out uint session)||session!=(uint)current.SessionId)return null;
        var path=new System.Text.StringBuilder(32768);uint size=(uint)path.Capacity;
        if(!QueryFullProcessImageNameW(child,0,path,ref size)||size==0||!string.Equals(path.ToString(),exactImage,StringComparison.OrdinalIgnoreCase)||
            !OpenProcessToken(child,8,out var token))return null;
        using(token)
        using(var identity=new WindowsIdentity(token.DangerousGetHandle()))
        {
            if(identity.User?.Value!=sid||identity.IsSystem||new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)||
                !GetTokenInformation(token,8,out int type,sizeof(int),out int n)||n!=sizeof(int)||type!=1||
                !GetTokenInformation(token,20,out int elevated,sizeof(int),out n)||n!=sizeof(int)||elevated!=0||
                !GetTokenInformation(token,12,out int tokenSession,sizeof(int),out n)||n!=sizeof(int)||tokenSession!=(int)session||
                !GetTokenInformation(token,29,out int container,sizeof(int),out n)||n!=sizeof(int)||container!=0)return null;
        }
        return GetProcessId(child)==pid&&WaitForSingleObject(child,0)==258?pid:null;
    }
    internal static byte[] ReadBounded(Stream file,int maximum){if(file.Length is <1||file.Length>maximum)throw new InvalidDataException("Portable state bounds invalid.");file.Position=0;byte[] b=new byte[(int)file.Length];file.ReadExactly(b);file.Position=0;return b;}
    internal static string Hash(Stream f,CancellationToken ct)
    {
        f.Position=0;using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);byte[] buffer=new byte[65536];long length=f.Length,left=length;
        while(left>0){ct.ThrowIfCancellationRequested();int read=f.Read(buffer,0,(int)Math.Min(left,buffer.Length));if(read<=0)throw new IOException("Portable managed file truncated.");hash.AppendData(buffer.AsSpan(0,read));left-=read;}
        if(f.ReadByte()!=-1||f.Length!=length)throw new IOException("Portable managed file grew.");f.Position=0;return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }
    private static bool Digest(string? value)=>value is {Length:64}&&value.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool NoClientProcesses(uint? exactSuspendedHealthPid=null)
    {
        using var snapshot=CreateToolhelp32Snapshot(2,0);
        if(snapshot.IsInvalid)return false;
        var row=new ProcessEntry{Size=(uint)Marshal.SizeOf<ProcessEntry>(),Exe=""};
        if(!Process32FirstW(snapshot,ref row))return false;
        int count=0;
        do
        {
            if(string.IsNullOrWhiteSpace(row.Exe)||row.Exe.Length>=259||++count>100000||
                row.Exe.Equals("Squadock.Windows.exe",StringComparison.OrdinalIgnoreCase)&&row.Pid!=exactSuspendedHealthPid||
                row.Exe.Equals("SquadDock.Windows.exe",StringComparison.OrdinalIgnoreCase)||
                row.Exe.Equals("Squadock.UpdateHelper.exe",StringComparison.OrdinalIgnoreCase)||
                row.Exe.Equals("SquadDock.exe",StringComparison.OrdinalIgnoreCase)||row.Exe.Equals("PcPSParty.exe",StringComparison.OrdinalIgnoreCase))return false;
            row.Size=(uint)Marshal.SizeOf<ProcessEntry>();
        }while(Process32NextW(snapshot,ref row));
        return count>0&&Marshal.GetLastWin32Error()==18;
    }
    public void Dispose()
    {
        if(_disposed||_unconfirmed)return;_disposed=true;_maintenanceExe.Dispose();_maintenanceDir.Dispose();_local.Dispose();_global.Dispose();_root.Dispose();
    }
    [DllImport("kernel32.dll")]private static extern uint GetProcessId(SafeProcessHandle process);
    [DllImport("kernel32.dll")]private static extern uint WaitForSingleObject(SafeProcessHandle process,uint milliseconds);
    [DllImport("kernel32.dll",SetLastError=true)]private static extern bool ProcessIdToSessionId(uint process,out uint session);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true,ExactSpelling=true)]private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process,uint flags,System.Text.StringBuilder path,ref uint size);
    [DllImport("advapi32.dll",SetLastError=true)]private static extern bool OpenProcessToken(SafeProcessHandle process,uint access,out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll",SetLastError=true)]private static extern bool GetTokenInformation(SafeAccessTokenHandle token,int field,out int value,int size,out int returned);
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]private struct ProcessEntry
    {public uint Size,Usage,Pid;public UIntPtr Heap;public uint ModuleId,Threads,ParentPid;public int BasePriority;public uint Flags;[MarshalAs(UnmanagedType.ByValTStr,SizeConst=260)]public string Exe;}
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true,ExactSpelling=true)]private static extern bool MoveFileExW(string source,string destination,uint flags);
    [DllImport("kernel32.dll",SetLastError=true)]private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags,uint processId);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true,ExactSpelling=true)]private static extern bool Process32FirstW(SafeFileHandle snapshot,ref ProcessEntry row);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true,ExactSpelling=true)]private static extern bool Process32NextW(SafeFileHandle snapshot,ref ProcessEntry row);
}

/// <summary>Held exact ordinary full portable payload closure. Not a generic
/// executable or path authority: fixed store constructs from one validated role,
/// retains all files and folders through offline health, verifies actual bytes,
/// PE metadata and names/ACL/IDs. Same-account normal-user threat boundary only.</summary>
internal sealed class PortableManagedClosure:IDisposable
{
    internal PortablePayloadProof Proof{get;}
    internal string RootPath{get;}
    internal string ExecutablePath=>Path.Combine(RootPath,PortablePayloadArchive.ExecutableName);
    internal PortableNativeStorage.FileIdentity RootIdentity=>_dirs[0].Id;
    private readonly string _sid;
    private readonly List<(string Path,SafeFileHandle Handle,PortableNativeStorage.FileIdentity Id)> _dirs=new();
    private readonly List<(string Path,FileStream Stream,PortableNativeStorage.FileIdentity Id,string Digest)> _files=new();
    private bool _disposed;
    private PortableManagedClosure(string path,PortablePayloadProof proof,string sid){RootPath=path;Proof=proof;_sid=sid;}
    internal static PortableManagedClosure Open(string path,PortablePayloadProof proof,string sid,CancellationToken ct)
    {
        var result=new PortableManagedClosure(path,proof,sid);
        try
        {
            result.PinDir(path);
            string indexPath=Path.Combine(path,PortablePayloadArchive.InventoryName);
            var index=PortableNativeStorage.OpenOwnedTreeFile(indexPath,sid,out var indexId);
            result._files.Add((indexPath,index,indexId,proof.InventorySha256));
            byte[] bytes=PortableFixedApplyStore.ReadBounded(index,PortablePayloadArchive.MaxInventoryBytes);
            if(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()!=proof.InventorySha256)throw new CryptographicException("Portable managed inventory differs.");
            var expected=PortablePayloadArchive.ReadInventory(bytes);
            foreach(string relative in PortablePayloadArchive.DirectoryNames(expected.Keys.Append(PortablePayloadArchive.InventoryName)))
                result.PinDir(Path.Combine(path,relative.Replace('/',Path.DirectorySeparatorChar)));
            long total=index.Length;
            foreach(var (relative,digest) in expected)
            {
                ct.ThrowIfCancellationRequested();string full=Path.Combine(path,relative.Replace('/',Path.DirectorySeparatorChar));
                var f=PortableNativeStorage.OpenOwnedTreeFile(full,sid,out var id);result._files.Add((full,f,id,digest));
                if(f.Length<0||f.Length>PortablePayloadArchive.MaxMemberBytes||f.Length>PortablePayloadArchive.MaxExpandedBytes-total)
                    throw new InvalidDataException("Portable managed tree size invalid.");
                total+=f.Length;
            }
            result.VerifyFresh(ct);return result;
        }
        catch{result.Dispose();throw;}
    }
    private void PinDir(string path){var h=PortableNativeStorage.PinOwnedDirectory(path,_sid,out var id);_dirs.Add((path,h,id));}
    internal void VerifyFresh(CancellationToken ct=default)
    {
        if(_disposed)throw new ObjectDisposedException(nameof(PortableManagedClosure));
        foreach(var d in _dirs)
        {
            ct.ThrowIfCancellationRequested();PortableNativeStorage.VerifyOwnedDirectory(d.Handle,d.Path,d.Id,_sid);
            var wanted=_dirs.Where(x=>string.Equals(Path.GetDirectoryName(x.Path),d.Path,StringComparison.Ordinal)).Select(x=>Path.GetFileName(x.Path))
                .Concat(_files.Where(x=>string.Equals(Path.GetDirectoryName(x.Path),d.Path,StringComparison.Ordinal)).Select(x=>Path.GetFileName(x.Path))).ToHashSet(StringComparer.Ordinal);
            var actual=new HashSet<string>(StringComparer.Ordinal);
            foreach(var name in Directory.EnumerateFileSystemEntries(d.Path))
                if(actual.Count>=wanted.Count||!actual.Add(Path.GetFileName(name)))throw new InvalidDataException("Portable managed tree has foreign content.");
            if(!wanted.SetEquals(actual))throw new InvalidDataException("Portable managed tree missing/extra content.");
        }
        foreach(var f in _files)
        {
            ct.ThrowIfCancellationRequested();PortableNativeStorage.VerifyOwnedTreeFile(f.Stream.SafeFileHandle,f.Path,f.Id,_sid);
            if(PortableFixedApplyStore.Hash(f.Stream,ct)!=f.Digest)throw new CryptographicException("Portable managed file bytes differ.");
            if(f.Path==Path.Combine(RootPath,PortablePayloadArchive.BuildInfoName))
                PortablePayloadArchive.VerifyBuildInfo(PortableFixedApplyStore.ReadBounded(f.Stream,PortablePayloadArchive.MaxBuildInfoBytes),Proof.Release);
            if(f.Path==ExecutablePath)
            {
                var version=FileVersionInfo.GetVersionInfo(f.Path);
                if(!PortablePayloadArchive.IsX64Executable(f.Stream)||version.ProductName!="Squadock"||version.FileVersion!=Proof.Release.Version||version.ProductVersion!=Proof.Release.Version)
                    throw new InvalidDataException("Portable app executable version/product/architecture differs.");
            }
        }
    }
    public void Dispose(){if(_disposed)return;_disposed=true;foreach(var f in _files)f.Stream.Dispose();foreach(var d in _dirs.AsEnumerable().Reverse())d.Handle.Dispose();}
}
