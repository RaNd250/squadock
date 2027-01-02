// SPDX-License-Identifier: AGPL-3.0-or-later
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SquadDock.Core.Updates;

namespace SquadDock.Windows.Desktop;

/// <summary>Normal-user verified download only. No installer, archive execution,
/// elevation, app closure, arbitrary destination or changes to the install tree.
/// Program Files users may explicitly download/verify without applying.</summary>
internal static class PortableUpdateStaging
{
    internal static async Task<PortableStagedDownload> StageAsync(InteractiveUpdateClient client,InteractiveReleaseNotice notice,
        string runningVersion,bool explicitApproval,CancellationToken ct=default)
    {
        if(!explicitApproval||!notice.CanDownload||notice.BetaNumber is null||notice.Sha256 is null||notice.SourceCommit is null)
            throw new UnauthorizedAccessException("Explicit eligible immutable portable beta download approval required.");
        var release=new PortableReleaseIdentity(notice.Version.ToString(),notice.Tag,notice.ReleaseId,notice.AssetId,
            notice.ZipName,notice.Size,notice.Sha256,notice.SourceCommit);
        if(!PortableNativeStorage.VerifiedNormalInteractiveToken()||!Environment.UserInteractive||!OperatingSystem.IsWindows()||
            !Environment.Is64BitOperatingSystem||!Environment.Is64BitProcess)
            throw new UnauthorizedAccessException("Normal interactive x64 Windows user required.");
        using var identity=WindowsIdentity.GetCurrent();using var process=Process.GetCurrentProcess();
        string sid=identity.User?.Value??"";
        if(identity.IsSystem||process.SessionId==0||!PortableNativeStorage.ValidOwnerSid(sid))
            throw new UnauthorizedAccessException("Normal account identity unavailable.");
        var storage=PortableNativeStorage.CreateDownloadDirectory(sid);
        try
        {
            string partial=Path.Combine(storage.DirectoryPath,"download.partial");
            PortableNativeStorage.FileIdentity fileIdentity;PortablePayloadInspection inspection;
            using(var writer=storage.CreateNewFile(partial))
            {
                fileIdentity=storage.VerifyFile(writer.SafeFileHandle,partial);
                var actual=await client.DownloadApprovedAsync(notice,runningVersion,explicitApproval,writer,ct).ConfigureAwait(false);
                var n=actual.Notice;
                if(n.Version!=notice.Version||n.Tag!=notice.Tag||n.ReleaseId!=notice.ReleaseId||n.AssetId!=notice.AssetId||
                    n.ZipName!=notice.ZipName||n.Size!=notice.Size||n.Sha256!=notice.Sha256||n.SourceCommit!=notice.SourceCommit||!n.CanDownload)
                    throw new InvalidDataException("Approved portable release changed during download.");
                writer.Flush(flushToDisk:true);writer.Position=0;storage.RequireFileIdentity(writer.SafeFileHandle,partial,fileIdentity);
                inspection=await Task.Run(()=>PortablePayloadArchive.Inspect(writer,release,null,ct),ct).ConfigureAwait(false);
                storage.RequireFileIdentity(writer.SafeFileHandle,partial,fileIdentity);
            }
            storage.Verify();ct.ThrowIfCancellationRequested();
            string origin=$"https://github.com/{GitHubUpdate.Repository}/releases/download/{notice.Tag}/{notice.ZipName}";
            byte[] zone=Encoding.ASCII.GetBytes("[ZoneTransfer]\r\nZoneId=3\r\nHostUrl="+origin+"\r\n");
            // ADS writes only on our positively created exact verified file.
            // Recheck identity before and after the writer-to-read transition.
            using(var proof=storage.OpenRead(partial))
                storage.RequireFileIdentity(proof.SafeFileHandle,partial,fileIdentity);
            storage.CreateZone(partial,zone);
            using(var proof=storage.OpenRead(partial))
                storage.RequireFileIdentity(proof.SafeFileHandle,partial,fileIdentity);
            string final=Path.Combine(storage.DirectoryPath,release.ArchiveName);
            storage.Verify();File.Move(partial,final,overwrite:false);
            var held=storage.OpenRead(final);FileStream? heldZone=null;
            try
            {
                storage.RequireFileIdentity(held.SafeFileHandle,final,fileIdentity);
                heldZone=storage.OpenZoneRead(final);
                storage.VerifyZone(heldZone,final,fileIdentity,zone);
                var second=await Task.Run(()=>PortablePayloadArchive.Inspect(held,release,null,ct),ct).ConfigureAwait(false);
                if(second.Proof!=inspection.Proof||!second.Files.SequenceEqual(inspection.Files)||!second.Directories.SequenceEqual(inspection.Directories))
                    throw new CryptographicException("Portable archive changed after final name publication.");
                storage.RequireFileIdentity(held.SafeFileHandle,final,fileIdentity);storage.VerifyZone(heldZone,final,fileIdentity,zone);
                storage.Verify();ct.ThrowIfCancellationRequested();
                return new PortableStagedDownload(notice,second,storage,held,heldZone,fileIdentity,zone,final);
            }
            catch{heldZone?.Dispose();held.Dispose();throw;}
        }
        catch
        {
            // Unknown or incomplete residue is never returned, opened or
            // automatically deleted. Partial names are not executable.
            storage.Dispose();throw;
        }
    }

    // Ordinary Program Files/extracted clients are not an enrolled fixed
    // portable app. Applying requires a separately reviewed maintenance
    // component, exact baseline and tested normal-user transaction; not enabled.
    internal static bool IsSupportedInstalledPortable()=>false;
}

internal sealed class PortableStagedDownload:IDisposable
{
    private readonly PortableNativeStorage _storage;private readonly FileStream _archive,_zone;
    private readonly PortableNativeStorage.FileIdentity _identity;private readonly byte[] _zoneBytes;
    private readonly object _gate=new();private bool _disposed;
    internal InteractiveReleaseNotice Notice{get;}
    internal PortablePayloadInspection Inspection{get;}
    internal string ArchivePath{get;}
    internal bool CanApply=>false;
    internal PortableStagedDownload(InteractiveReleaseNotice notice,PortablePayloadInspection inspection,PortableNativeStorage storage,
        FileStream archive,FileStream zone,PortableNativeStorage.FileIdentity identity,byte[] zoneBytes,string path)
    {Notice=notice;Inspection=inspection;_storage=storage;_archive=archive;_zone=zone;_identity=identity;_zoneBytes=zoneBytes;ArchivePath=path;}
    // Only the already verified held ZIP, no caller source/remote path.
    // Qualification preparation supplies exclusive create-new output streams.
    internal PortablePayloadInspection ExtractVerified(Func<string,Stream> createNew,CancellationToken ct)
    {
        lock(_gate)
        {
            if(_disposed)throw new ObjectDisposedException(nameof(PortableStagedDownload));
            _storage.Verify();_storage.RequireFileIdentity(_archive.SafeFileHandle,ArchivePath,_identity);_storage.VerifyZone(_zone,ArchivePath,_identity,_zoneBytes);
            _archive.Position=0;var actual=PortablePayloadArchive.Inspect(_archive,Inspection.Proof.Release,createNew,ct);
            if(actual.Proof!=Inspection.Proof||!actual.Files.SequenceEqual(Inspection.Files)||!actual.Directories.SequenceEqual(Inspection.Directories))
                throw new CryptographicException("Held approved portable archive changed.");
            return actual;
        }
    }
    internal void RevealInExplorer()
    {
        lock(_gate)
        {
            if(_disposed)throw new ObjectDisposedException(nameof(PortableStagedDownload));
            _storage.Verify();_storage.RequireFileIdentity(_archive.SafeFileHandle,ArchivePath,_identity);_storage.VerifyZone(_zone,ArchivePath,_identity,_zoneBytes);
            // Explicit user action opens the containing folder, not the ZIP.
            string windows=Environment.GetFolderPath(Environment.SpecialFolder.Windows,Environment.SpecialFolderOption.DoNotVerify);
            if(string.IsNullOrWhiteSpace(windows)||!Path.IsPathFullyQualified(windows)||ArchivePath.Any(c=>char.IsControl(c)||c=='"'))
                throw new IOException("Explorer path unavailable.");
            string executable=Path.Combine(windows,"explorer.exe");
            using var process=Process.Start(new ProcessStartInfo(executable){UseShellExecute=false,Arguments="/select,\""+ArchivePath+"\""})
                ??throw new IOException("Explorer did not open.");
        }
    }
    public void Dispose()
    {
        lock(_gate)
        {
            if(_disposed)return;_disposed=true;_zone.Dispose();_archive.Dispose();_storage.Dispose();
            // The approved verified ZIP remains user-owned for manual use.
            // No launch/mutation of installed app and no automatic cache cleanup.
        }
    }
}

/// <summary>Local fixed normal-owner storage with actual ordinary file/directory
/// identities, no reparse/hardlink following, exact create-new private ACLs.
/// Same-user storage is not a security boundary against a compromised account;
/// no file from here is launched or elevated.</summary>
internal sealed class PortableNativeStorage:IDisposable
{
    internal readonly record struct FileIdentity(ulong Volume,ulong Low,ulong High);
    private sealed record HeldDir(string Path,SafeFileHandle Handle,FileIdentity Id,bool Private);
    private readonly List<HeldDir> _held;private readonly string _sid;private bool _disposed;
    internal string DirectoryPath{get;}
    private PortableNativeStorage(string directory,string sid,List<HeldDir> held){DirectoryPath=directory;_sid=sid;_held=held;}
    internal static bool VerifiedNormalInteractiveToken()
    {
        try
        {
            if(!OperatingSystem.IsWindows()||!Environment.Is64BitOperatingSystem||!Environment.Is64BitProcess||!Environment.UserInteractive)return false;
            using var identity=WindowsIdentity.GetCurrent();using var process=Process.GetCurrentProcess();
            return !identity.IsSystem&&process.SessionId!=0&&identity.User is not null&&ValidOwnerSid(identity.User.Value)&&
                GetTokenInformation(identity.AccessToken,20,out int elevated,sizeof(int),out int returned)&&returned==sizeof(int)&&elevated==0&&
                !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch(Exception){return false;}
    }
    [DllImport("advapi32.dll",SetLastError=true)]private static extern bool GetTokenInformation(SafeAccessTokenHandle token,int field,out int value,int size,out int returned);
    internal static bool ValidOwnerSid(string sid)
    {
        try{var s=new SecurityIdentifier(sid);return s.Value==sid&&s.IsAccountSid()&&!s.IsWellKnown(WellKnownSidType.LocalSystemSid)&&
            !s.IsWellKnown(WellKnownSidType.LocalServiceSid)&&!s.IsWellKnown(WellKnownSidType.NetworkServiceSid);}
        catch(Exception){return false;}
    }
    internal static PortableNativeStorage CreateDownloadDirectory(string sid)
    {
        string path=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,Environment.SpecialFolderOption.DoNotVerify);
        if(string.IsNullOrWhiteSpace(path)||!Path.IsPathFullyQualified(path)||path.StartsWith(@"\\",StringComparison.Ordinal))throw new IOException("Fixed local application data required.");
        path=Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));string drive=Path.GetPathRoot(path)??"";
        if(drive.Length==0||string.Equals(path,drive,StringComparison.OrdinalIgnoreCase)||new DriveInfo(drive).DriveType!=DriveType.Fixed)
            throw new IOException("Local download must use a fixed local volume.");
        var held=new List<HeldDir>();string directory=Path.Combine(path,"Squadock-PortableDownload-"+Guid.NewGuid().ToString("N"));
        try
        {
            var parents=new Stack<string>();for(DirectoryInfo? d=new(path);d is not null;d=d.Parent)parents.Push(d.FullName);
            foreach(string parent in parents)held.Add(Pin(parent,false));
            if(!TrustedParent(ReadAcl(held[^1].Handle),sid))throw new UnauthorizedAccessException("Local application data has unexpected write authority.");
            CreateDirectoryNew(directory,PrivateSddl(sid,true));
            var candidate=Pin(directory,true);held.Add(candidate);
            if(!ExactPrivate(ReadAcl(candidate.Handle),sid,true))throw new UnauthorizedAccessException("Private download directory ACL differs.");
            var result=new PortableNativeStorage(directory,sid,held);result.Verify();return result;
        }
        catch{foreach(var d in held.AsEnumerable().Reverse())d.Handle.Dispose();throw;}
    }
    // Only the fixed already-provisioned normal-owner portable root; never
    // adopt an arbitrary extracted folder, Program Files or Squadock user data.
    internal static PortableNativeStorage CreateFixedPortableRoot(string sid)=>OpenOrCreateFixedPortableRoot(sid,true);
    internal static PortableNativeStorage OpenFixedPortableRoot(string sid)=>OpenOrCreateFixedPortableRoot(sid,false);
    private static PortableNativeStorage OpenOrCreateFixedPortableRoot(string sid,bool createNew)
    {
        string local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,Environment.SpecialFolderOption.DoNotVerify);
        if(string.IsNullOrWhiteSpace(local)||!Path.IsPathFullyQualified(local)||local.StartsWith(@"\",StringComparison.Ordinal))
            throw new IOException("Fixed local application data required.");
        local=Path.TrimEndingDirectorySeparator(Path.GetFullPath(local));string drive=Path.GetPathRoot(local)??"";
        if(drive.Length==0||new DriveInfo(drive).DriveType!=DriveType.Fixed||string.Equals(local,drive,StringComparison.OrdinalIgnoreCase))
            throw new IOException("Portable root must be fixed local.");
        var held=new List<HeldDir>();string root=Path.Combine(local,"SquadockPortable");
        try
        {
            var parents=new Stack<string>();for(DirectoryInfo? d=new(local);d is not null;d=d.Parent)parents.Push(d.FullName);
            foreach(string parent in parents)held.Add(Pin(parent,false));
            if(!TrustedParent(ReadAcl(held[^1].Handle),sid))throw new UnauthorizedAccessException("Portable root parent has unexpected write authority.");
            if(createNew)CreateDirectoryNew(root,PrivateSddl(sid,true)); // positive native create-new; refuse pre-existing
            held.Add(Pin(root,true));
            var result=new PortableNativeStorage(root,sid,held);result.Verify();return result;
        }
        catch{foreach(var d in held.AsEnumerable().Reverse())d.Handle.Dispose();throw;}
    }
    internal static SafeFileHandle PinOwnedDirectory(string path,string sid,out FileIdentity identity)
    {
        var proof=Pin(path,true);
        try{identity=proof.Id;VerifyOwnedDirectory(proof.Handle,path,identity,sid);return proof.Handle;}
        catch{proof.Handle.Dispose();throw;}
    }
    internal static void VerifyOwnedDirectory(SafeFileHandle h,string path,FileIdentity id,string sid)
    {VerifyOrdinary(h,path,id,true,false);if(!ExactPrivate(ReadAcl(h),sid,true))throw new UnauthorizedAccessException("Portable directory ACL differs.");}
    internal static SafeFileHandle CreateOwnedSubdirectory(string path,string sid,out FileIdentity id)
    {CreateDirectoryNew(path,PrivateSddl(sid,true));return PinOwnedDirectory(path,sid,out id);}
    internal static FileStream CreateOwnedTreeFile(string path,string sid,out FileIdentity id)
    {
        IntPtr sd=Descriptor(PrivateSddl(sid,false));
        try
        {
            var sa=new SA{Length=Marshal.SizeOf<SA>(),Descriptor=sd};
            var h=CreateFileSecure(path,0xC0020000,0,ref sa,1,0x80200000,IntPtr.Zero);
            if(h.IsInvalid){int e=Marshal.GetLastWin32Error();h.Dispose();throw new Win32Exception(e,"Portable managed file create-new refused.");}
            try{id=Identity(h);VerifyOwnedTreeFile(h,path,id,sid);return new DurableOwnedFileStream(h);}catch{h.Dispose();throw;}
        }finally{_=LocalFree(sd);}
    }
    private sealed class DurableOwnedFileStream(SafeFileHandle h):FileStream(h,FileAccess.ReadWrite,65536,false)
    {
        protected override void Dispose(bool disposing)
        {try{if(disposing&&CanWrite)Flush(true);}finally{base.Dispose(disposing);}}
    }
    internal static void MarkOwnedInternetZone(string path,string sid,FileIdentity id,byte[] zone)
    {
        using(var file=OpenOwnedTreeFile(path,sid,out var before))
            if(before!=id)throw new UnauthorizedAccessException("Portable managed file changed before Internet mark.");
        using(var mark=new FileStream(path+":Zone.Identifier",FileMode.CreateNew,FileAccess.Write,FileShare.None))
        {mark.Write(zone);mark.Flush(true);}
        using var check=OpenOwnedTreeFile(path,sid,out var after);
        if(after!=id)throw new UnauthorizedAccessException("Portable managed file changed after Internet mark.");
        using var zoneRead=new FileStream(path+":Zone.Identifier",FileMode.Open,FileAccess.Read,FileShare.Read);
        VerifyOrdinary(zoneRead.SafeFileHandle,path+":Zone.Identifier",id,false,true);
        if(!ExactPrivate(ReadAcl(zoneRead.SafeFileHandle),sid,false)||zoneRead.Length!=zone.Length)throw new UnauthorizedAccessException("Portable managed Internet mark changed.");
        byte[] actual=new byte[zone.Length];zoneRead.ReadExactly(actual);
        if(!actual.AsSpan().SequenceEqual(zone))throw new UnauthorizedAccessException("Portable managed Internet mark changed.");
    }
    internal static FileStream OpenOwnedTreeFile(string path,string sid,out FileIdentity identity)
    {
        var h=CreateFileW(path,0x80020000,1,IntPtr.Zero,3,0x00200000,IntPtr.Zero);
        if(h.IsInvalid){int e=Marshal.GetLastWin32Error();h.Dispose();throw new Win32Exception(e,"Portable managed file unavailable.");}
        try{identity=Identity(h);VerifyOwnedTreeFile(h,path,identity,sid);return new FileStream(h,FileAccess.Read,65536,false);}
        catch{h.Dispose();throw;}
    }
    internal static void VerifyOwnedTreeFile(SafeFileHandle h,string path,FileIdentity id,string sid)
    {VerifyOrdinary(h,path,id,false,false);if(!ExactPrivate(ReadAcl(h),sid,false))throw new UnauthorizedAccessException("Portable managed file ACL differs.");}
    private static HeldDir Pin(string path,bool isPrivate)
    {
        var h=CreateFileW(path,0x00020080,3,IntPtr.Zero,3,0x02200000,IntPtr.Zero);
        if(h.IsInvalid){int e=Marshal.GetLastWin32Error();h.Dispose();throw new Win32Exception(e,"Local download ancestor unavailable.");}
        try{var id=Identity(h);VerifyOrdinary(h,path,id,true,false);return new(path,h,id,isPrivate);}catch{h.Dispose();throw;}
    }
    internal void Verify()
    {
        if(_disposed)throw new ObjectDisposedException(nameof(PortableNativeStorage));
        foreach(var d in _held)
        {
            VerifyOrdinary(d.Handle,d.Path,d.Id,true,false);
            if(d.Private&&!ExactPrivate(ReadAcl(d.Handle),_sid,true))throw new UnauthorizedAccessException("Private download directory ACL changed.");
        }
        if(!TrustedParent(ReadAcl(_held[^2].Handle),_sid))throw new UnauthorizedAccessException("Local download parent ACL changed.");
    }
    private void RequireMember(string path)
    {
        Verify();
        if(!string.Equals(Path.GetDirectoryName(path),DirectoryPath,StringComparison.Ordinal)||
            !string.Equals(path,Path.GetFullPath(path),StringComparison.Ordinal)||
            !PortablePayloadArchive.SafeRelativePath(Path.GetFileName(path)))throw new UnauthorizedAccessException("Noncanonical private download member.");
    }
    internal FileStream CreateNewFile(string path)
    {
        RequireMember(path);IntPtr sd=Descriptor(PrivateSddl(_sid,false));
        try
        {
            var sa=new SA{Length=Marshal.SizeOf<SA>(),Descriptor=sd};
            var h=CreateFileSecure(path,0xC0020000,0,ref sa,1,0xC0200000,IntPtr.Zero);
            if(h.IsInvalid){int e=Marshal.GetLastWin32Error();h.Dispose();throw new Win32Exception(e,"Private download create-new refused.");}
            try{_=VerifyFile(h,path);return new FileStream(h,FileAccess.ReadWrite,65536,isAsync:true);}catch{h.Dispose();throw;}
        }finally{_=LocalFree(sd);}
    }
    internal FileStream OpenRead(string path)
    {
        RequireMember(path);
        var h=CreateFileW(path,0x80020000,1,IntPtr.Zero,3,0x00200000,IntPtr.Zero);
        if(h.IsInvalid){int e=Marshal.GetLastWin32Error();h.Dispose();throw new Win32Exception(e,"Private downloaded file unavailable.");}
        try{_=VerifyFile(h,path);return new FileStream(h,FileAccess.Read,65536,false);}catch{h.Dispose();throw;}
    }
    internal FileIdentity VerifyFile(SafeFileHandle h,string path)
    {
        RequireMember(path);var id=Identity(h);VerifyOrdinary(h,path,id,false,false);
        if(!ExactPrivate(ReadAcl(h),_sid,false))throw new UnauthorizedAccessException("Private downloaded file ACL differs.");
        return id;
    }
    internal void RequireFileIdentity(SafeFileHandle h,string path,FileIdentity expected)
    {if(VerifyFile(h,path)!=expected)throw new UnauthorizedAccessException("Private downloaded file replaced.");}
    internal void CreateZone(string file,byte[] bytes)
    {
        RequireMember(file);
        // ADS is generated locally, never extracted from ZIP. CREATE_NEW means
        // unexpected pre-existing mark fails; no removal of a Windows zone.
        using var zone=new FileStream(file+":Zone.Identifier",FileMode.CreateNew,FileAccess.Write,FileShare.None);
        zone.Write(bytes);zone.Flush(flushToDisk:true);
    }
    internal FileStream OpenZoneRead(string file)
    {
        RequireMember(file);var h=CreateFileW(file+":Zone.Identifier",0x80020000,1,IntPtr.Zero,3,0x00200000,IntPtr.Zero);
        if(h.IsInvalid){int e=Marshal.GetLastWin32Error();h.Dispose();throw new Win32Exception(e,"Internet zone mark unavailable.");}
        return new FileStream(h,FileAccess.Read,65536,false);
    }
    internal void VerifyZone(FileStream zone,string file,FileIdentity expected,byte[] bytes)
    {
        RequireMember(file);VerifyOrdinary(zone.SafeFileHandle,file+":Zone.Identifier",expected,false,true);
        if(!ExactPrivate(ReadAcl(zone.SafeFileHandle),_sid,false)||zone.Length!=bytes.Length)throw new UnauthorizedAccessException("Internet zone mark changed.");
        zone.Position=0;byte[] read=new byte[bytes.Length];zone.ReadExactly(read);zone.Position=0;
        if(!read.AsSpan().SequenceEqual(bytes))throw new UnauthorizedAccessException("Internet zone mark changed.");
    }
    private static FileIdentity Identity(SafeFileHandle h)
    {
        if(!GetFileInformationByHandleEx(h,18,out NativeId id,(uint)Marshal.SizeOf<NativeId>()))throw new Win32Exception(Marshal.GetLastWin32Error(),"Full local file identity unavailable.");
        return new(id.Volume,id.Low,id.High);
    }
    private static void VerifyOrdinary(SafeFileHandle h,string path,FileIdentity id,bool directory,bool zone)
    {
        if(h.IsClosed||h.IsInvalid||GetFileType(h)!=1||!GetFileInformationByHandle(h,out var info)||(info.Attributes&0x450)!=(directory?0x10u:0u)||
            (!directory&&info.Links!=1)||Identity(h)!=id)throw new UnauthorizedAccessException("Nonordinary/multiply linked local download object.");
        var result=new StringBuilder(32768);uint size=GetFinalPathNameByHandleW(h,result,(uint)result.Capacity,0);
        if(size==0||size>=result.Capacity||!result.ToString().StartsWith(@"\\?\",StringComparison.Ordinal))throw new IOException("Local object final path unavailable.");
        string actual=result.ToString()[4..];
        bool match=string.Equals(directory?Path.TrimEndingDirectorySeparator(actual):actual,zone?path:Path.GetFullPath(path),StringComparison.OrdinalIgnoreCase);
        if(zone&&!match)match=string.Equals(actual,path+":$DATA",StringComparison.OrdinalIgnoreCase);
        if(!match)throw new UnauthorizedAccessException("Local object redirected.");
    }
    private static string PrivateSddl(string sid,bool directory){string flags=directory?"OICI":"";return "O:"+sid+"D:P(A;"+flags+";FA;;;"+sid+")(A;"+flags+";FA;;;SY)";}
    private static bool ExactPrivate(RawSecurityDescriptor sd,string sid,bool directory)
    {
        if(sd.Owner?.Value!=sid||!sd.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclPresent)||!sd.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected)||
            sd.DiscretionaryAcl is not {Count:2} acl)return false;
        AceFlags flags=directory?AceFlags.ObjectInherit|AceFlags.ContainerInherit:AceFlags.None;
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(GenericAce ace in acl)
            if(ace is not CommonAce {AceQualifier:AceQualifier.AccessAllowed,IsCallback:false} c||c.AceFlags!=flags||c.AccessMask!=0x1f01ff||
                !seen.Add(c.SecurityIdentifier.Value))return false;
        return seen.SetEquals([sid,"S-1-5-18"]);
    }
    private static bool TrustedParent(RawSecurityDescriptor sd,string sid)
    {
        string[] trusted=[sid,"S-1-5-18","S-1-5-32-544"];
        if(sd.Owner is null||!trusted.Contains(sd.Owner.Value,StringComparer.Ordinal)||!sd.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclPresent)||sd.DiscretionaryAcl is not {} acl)return false;
        foreach(GenericAce ace in acl)
        {
            if(ace.AceFlags.HasFlag(AceFlags.InheritOnly))continue;
            if(ace is not CommonAce {IsCallback:false} common)return false;
            if(common.AceQualifier==AceQualifier.AccessDenied)continue;
            if(common.AceQualifier!=AceQualifier.AccessAllowed||((unchecked((uint)common.AccessMask)&0x500d0156)!=0&&!trusted.Contains(common.SecurityIdentifier.Value,StringComparer.Ordinal)))return false;
        }
        return true;
    }
    private static RawSecurityDescriptor ReadAcl(SafeFileHandle h)
    {
        uint result=GetSecurityInfo(h,1,5,out _,out _,out _,out _,out IntPtr sd);
        try{if(result!=0||sd==IntPtr.Zero)throw new Win32Exception((int)result,"Local object ACL unavailable.");uint size=GetSecurityDescriptorLength(sd);if(size is <20 or >65536)throw new InvalidDataException("Local ACL bounds invalid.");byte[] bytes=new byte[size];Marshal.Copy(sd,bytes,0,(int)size);return new(bytes,0);}
        finally{if(sd!=IntPtr.Zero)_=LocalFree(sd);}
    }
    private static IntPtr Descriptor(string sddl){if(!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl,1,out var sd,out _))throw new Win32Exception(Marshal.GetLastWin32Error());return sd;}
    private static void CreateDirectoryNew(string path,string sddl)
    {IntPtr sd=Descriptor(sddl);try{var sa=new SA{Length=Marshal.SizeOf<SA>(),Descriptor=sd};if(!CreateDirectoryW(path,ref sa))throw new Win32Exception(Marshal.GetLastWin32Error(),"Private download directory create-new refused.");}finally{_=LocalFree(sd);}}
    public void Dispose(){if(_disposed)return;_disposed=true;foreach(var d in _held.AsEnumerable().Reverse())d.Handle.Dispose();}
    [StructLayout(LayoutKind.Sequential)] private struct SA{internal int Length;internal IntPtr Descriptor;internal int Inherit;}
    [StructLayout(LayoutKind.Sequential)] private struct NativeId{internal ulong Volume,Low,High;}
    [StructLayout(LayoutKind.Sequential)] private struct NativeInfo{internal uint Attributes;internal System.Runtime.InteropServices.ComTypes.FILETIME Creation,Access,Write;internal uint Volume,SizeHigh,SizeLow,Links,IndexHigh,IndexLow;}
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true,ExactSpelling=true)]private static extern SafeFileHandle CreateFileW(string path,uint access,uint share,IntPtr security,uint creation,uint flags,IntPtr template);
    [DllImport("kernel32.dll",EntryPoint="CreateFileW",CharSet=CharSet.Unicode,SetLastError=true,ExactSpelling=true)]private static extern SafeFileHandle CreateFileSecure(string path,uint access,uint share,ref SA security,uint creation,uint flags,IntPtr template);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true,ExactSpelling=true)]private static extern bool CreateDirectoryW(string path,ref SA security);
    [DllImport("kernel32.dll",SetLastError=true)]private static extern uint GetFileType(SafeFileHandle handle);
    [DllImport("kernel32.dll",SetLastError=true)]private static extern bool GetFileInformationByHandle(SafeFileHandle handle,out NativeInfo info);
    [DllImport("kernel32.dll",SetLastError=true)]private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle,int infoClass,out NativeId info,uint size);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true,ExactSpelling=true)]private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle,StringBuilder result,uint size,uint flags);
    [DllImport("advapi32.dll")]private static extern uint GetSecurityInfo(SafeFileHandle handle,uint type,uint sec,out IntPtr owner,out IntPtr group,out IntPtr dacl,out IntPtr sacl,out IntPtr descriptor);
    [DllImport("advapi32.dll")]private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true,ExactSpelling=true)]private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string descriptor,uint version,out IntPtr result,out uint length);
    [DllImport("kernel32.dll")]private static extern IntPtr LocalFree(IntPtr pointer);
}
