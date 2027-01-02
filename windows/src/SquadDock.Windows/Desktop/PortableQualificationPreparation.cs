// SPDX-License-Identifier: AGPL-3.0-or-later
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;
using SquadDock.Core.Updates;

namespace SquadDock.Windows.Desktop;

/// <summary>Unwired normal-user manual portable bootstrap/preparation boundary.
/// No installer, external executable launch, UAC, Program Files or user-data
/// changes. No caller path: only verified held ZIP streams and explicitly
/// independently reviewed maintenance executable bytes for first bootstrap.
/// Existing root, unknown/mismatched receipt or any interrupted state refuses.
/// </summary>
internal static class PortableQualificationPreparation
{
    private static readonly JsonSerializerOptions Options=new(){MaxDepth=5,UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow};
    private static string Owner()
    {
        if(!PortableNativeStorage.VerifiedNormalInteractiveToken())throw new UnauthorizedAccessException("Normal interactive owner required.");
        using var identity=WindowsIdentity.GetCurrent();return identity.User?.Value??throw new UnauthorizedAccessException();
    }

    /// <summary>Qualification-only initial creation of a distinct fixed per-user
    /// portable app. Caller provides reviewed fixed maintenance *bytes* with
    /// independently communicated SHA256; never trust a feed or arbitrary path
    /// as component identity. No execution. Initial portable startup remains
    /// gated by actual receipt/anchor/whole tree; no fabricated transaction.</summary>
    internal static async Task<PortableStartupAnchor> BootstrapReviewedAsync(InteractiveUpdateClient client,PortableStagedDownload baseline,
        string runningVersion,bool explicitApproval,Stream separatelyReviewedMaintenanceExe,string reviewedMaintenanceSha256,
        CancellationToken ct=default)
    {
        if(!explicitApproval||!Digest(reviewedMaintenanceSha256)||!separatelyReviewedMaintenanceExe.CanRead||!separatelyReviewedMaintenanceExe.CanSeek||
            separatelyReviewedMaintenanceExe.Position!=0||separatelyReviewedMaintenanceExe.Length is <1 or >PortablePayloadArchive.MaxMemberBytes||
            !await client.ReverifyAsync(baseline.Notice,runningVersion,ct).ConfigureAwait(false))
            throw new UnauthorizedAccessException("Explicit reviewed portable bootstrap required.");
        string sid=Owner();var exact=baseline.Inspection.Proof;
        using var root=PortableNativeStorage.CreateFixedPortableRoot(sid);
        // No overwrite, no install/update of current Program Files client.
        ExtractExact(root,Path.Combine(root.DirectoryPath,"App"),baseline,sid,ct);
        using var app=PortableManagedClosure.Open(Path.Combine(root.DirectoryPath,"App"),exact,sid,ct);
        string maintenance=Path.Combine(root.DirectoryPath,PortableFixedApplyStore.MaintenanceName);
        using var dir=PortableNativeStorage.CreateOwnedSubdirectory(maintenance,sid,out var dirId);
        root.Verify();
        string exe=Path.Combine(maintenance,PortableFixedApplyStore.MaintenanceExe);PortableNativeStorage.FileIdentity exeId;
        using(var output=PortableNativeStorage.CreateOwnedTreeFile(exe,sid,out exeId))
        {
            long length=separatelyReviewedMaintenanceExe.Length;using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer=new byte[65536];long left=length;
            while(left>0){ct.ThrowIfCancellationRequested();int read=separatelyReviewedMaintenanceExe.Read(buffer,0,(int)Math.Min(left,buffer.Length));if(read<=0)throw new IOException("Reviewed maintenance bytes truncated.");hash.AppendData(buffer.AsSpan(0,read));output.Write(buffer,0,read);left-=read;}
            if(separatelyReviewedMaintenanceExe.ReadByte()!=-1||Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant()!=reviewedMaintenanceSha256)throw new CryptographicException("Reviewed maintenance bytes differ.");
            output.Flush(true);
        }
        PortableNativeStorage.MarkOwnedInternetZone(exe,sid,exeId,Encoding.ASCII.GetBytes("[ZoneTransfer]\r\nZoneId=3\r\n"));
        using var held=PortableNativeStorage.OpenOwnedTreeFile(exe,sid,out var actualId);
        if(actualId!=exeId||PortableFixedApplyStore.Hash(held,ct)!=reviewedMaintenanceSha256||!PortablePayloadArchive.IsX64Executable(held)||
            FileVersionInfo.GetVersionInfo(exe).ProductName!="Squadock Portable Maintenance")
            throw new CryptographicException("Reviewed maintenance component closure/PE differs.");
        PortableNativeStorage.VerifyOwnedDirectory(dir,maintenance,dirId,sid);
        if(!Directory.EnumerateFileSystemEntries(maintenance).Select(Path.GetFileName).SequenceEqual([PortableFixedApplyStore.MaintenanceExe]))
            throw new InvalidDataException("Unexpected maintenance content.");
        app.VerifyFresh(ct);
        if(!await client.ReverifyAsync(baseline.Notice,runningVersion,ct).ConfigureAwait(false))throw new CryptographicException("Reviewed immutable bootstrap release changed.");
        var receipt=new PortableFixedApplyStore.BootstrapReceipt(Guid.NewGuid(),sid,reviewedMaintenanceSha256,exact);
        var anchor=PortableStartupAnchor.Enroll(receipt.InstallId,exact);
        WriteNew(root,PortableFixedApplyStore.ReceiptName,JsonSerializer.SerializeToUtf8Bytes(receipt,Options));
        WriteNew(root,PortableFixedApplyStore.AnchorName,PortableStartupAnchorCodec.Encode(anchor));
        RequireNames(root,["App",PortableFixedApplyStore.MaintenanceName,PortableFixedApplyStore.ReceiptName,PortableFixedApplyStore.AnchorName]);
        return anchor;
    }

    /// <summary>Only a running exact fixed enrolled portable app may prepare a
    /// new complete target. No current path replacement or launch. Pending
    /// startup anchor is durably published before Prepared journal; an
    /// interrupted prepare leaves protected residue and startup must refuse.
    /// </summary>
    internal static async Task<PortableApplyJournal> PrepareReviewedAsync(InteractiveUpdateClient client,PortableStagedDownload target,
        bool explicitApproval,CancellationToken ct=default)
    {
        if(!explicitApproval)throw new UnauthorizedAccessException("Explicit portable apply preparation required.");
        string sid=Owner();
        // Serialize normal-owner preparations across sessions; any preexisting
        // marker fails closed, never acquires someone else's operation.
        string prepareName=@"Global\Squadock.PortablePreparation."+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sid))).ToLowerInvariant();
        using var prepare=new Mutex(false,prepareName,out bool created);
        if(!created)throw new IOException("Another portable preparation is active.");
        using var root=PortableNativeStorage.OpenFixedPortableRoot(sid);
        string app=Path.Combine(root.DirectoryPath,"App"),image=Path.Combine(app,PortablePayloadArchive.ExecutableName);
        if(!string.Equals(Environment.ProcessPath,image,StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Only exact enrolled fixed portable app can prepare; Program Files/other portable path not supported.");
        var receipt=ReadReceipt(root,sid);var initial=ReadAnchor(root);
        if(initial.InstallId!=receipt.InstallId||initial.Phase!=PortableStartupPhase.Enrolled||initial.Current!=receipt.Baseline)
            throw new UnauthorizedAccessException("Initial exact portable enrolled baseline required.");
        string[] initialNames=["App",PortableFixedApplyStore.MaintenanceName,PortableFixedApplyStore.ReceiptName,PortableFixedApplyStore.AnchorName];
        RequireNames(root,initialNames);
        using var current=PortableManagedClosure.Open(app,receipt.Baseline,sid,ct);
        using var maintenance=OpenMaintenance(root,receipt,sid,ct);
        if(!await client.ReverifyAsync(target.Notice,receipt.Baseline.Release.Version,ct).ConfigureAwait(false))throw new UnauthorizedAccessException("Approved immutable target changed.");
        var journal=PortableApplyJournal.Prepare(Guid.NewGuid(),receipt.Baseline,target.Inspection.Proof,target.Notice.ReleaseNotes);
        string targetName="Target-"+journal.TransactionId.ToString("N");string path=Path.Combine(root.DirectoryPath,targetName);
        ExtractExact(root,path,target,sid,ct);using var staged=PortableManagedClosure.Open(path,journal.Target,sid,ct);
        current.VerifyFresh(ct);maintenance.Verify();staged.VerifyFresh(ct);
        if(ReadReceipt(root,sid)!=receipt||ReadAnchor(root)!=initial||!await client.ReverifyAsync(target.Notice,receipt.Baseline.Release.Version,ct).ConfigureAwait(false))
            throw new UnauthorizedAccessException("Portable preparation identity changed.");
        RequireNames(root,[..initialNames,targetName]);
        // Pending anchor first, then journal. Unknown failure blocks next start.
        var pending=initial.Prepare(journal);
        ReplaceInitialAnchor(root,initial,pending);
        WriteNew(root,PortableFixedApplyStore.JournalName,PortableApplyJournalCodec.Encode(journal));
        RequireNames(root,[..initialNames,targetName,PortableFixedApplyStore.JournalName]);return journal;
    }

    /// <summary>Unwired startup gate only for a fixed portable path. A normal
    /// installed Program Files or unrelated extracted client is not adopted.
    /// Prepared/previous/rejected path must not run as the current portable app.
    /// Current app startup requires actual complete exact closure and the
    /// canonical mandatory enrolled/terminal anchor and journal relationship.
    /// </summary>
    internal static bool MayStartFixedPortable()
    {
        try
        {
            string local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,Environment.SpecialFolderOption.DoNotVerify);
            if(string.IsNullOrWhiteSpace(local)||!Path.IsPathFullyQualified(local))return false;
            string fixedRoot=Path.Combine(local,"SquadockPortable"),image=Environment.ProcessPath??"";
            if(!image.StartsWith(fixedRoot+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))return true;
            if(!string.Equals(image,Path.Combine(fixedRoot,"App",PortablePayloadArchive.ExecutableName),StringComparison.OrdinalIgnoreCase))return false;
            string sid=Owner();using var root=PortableNativeStorage.OpenFixedPortableRoot(sid);
            if(MarkerActive(@"Global\SquadDock.Windows.MachineMaintenance")||MarkerActive(@"Local\SquadDock.Windows.Maintenance"))return false;
            var receipt=ReadReceipt(root,sid);var anchor=ReadAnchor(root);
            if(anchor.InstallId!=receipt.InstallId||anchor.Phase==PortableStartupPhase.Pending)return false;
            bool absent=!Directory.EnumerateFileSystemEntries(root.DirectoryPath).Any(x=>Path.GetFileName(x).Equals(PortableFixedApplyStore.JournalName,StringComparison.OrdinalIgnoreCase));
            PortableApplyJournal? journal=null;
            if(!absent)using(var file=root.OpenRead(Path.Combine(root.DirectoryPath,PortableFixedApplyStore.JournalName)))
                journal=PortableApplyJournalCodec.Decode(PortableFixedApplyStore.ReadBounded(file,PortableApplyJournalCodec.MaxBytes));
            var expected=new List<string>{"App",PortableFixedApplyStore.MaintenanceName,PortableFixedApplyStore.ReceiptName,PortableFixedApplyStore.AnchorName};
            if(journal is not null)
            {
                expected.Add(PortableFixedApplyStore.JournalName);
                if(journal.Phase==PortableApplyPhase.Completed)expected.Add("Previous-"+journal.TransactionId.ToString("N"));
                else if(journal.Phase==PortableApplyPhase.RolledBack)expected.Add("Rejected-"+journal.TransactionId.ToString("N"));
                else return false;
            }
            RequireNames(root,expected);
            using var app=PortableManagedClosure.Open(Path.Combine(root.DirectoryPath,"App"),anchor.Current,sid,default);
            using var maintenance=OpenMaintenance(root,receipt,sid,default);
            return anchor.MayStart(receipt.Baseline,journal,absent,app.Proof,
                MarkerActive(@"Global\SquadDock.Windows.MachineMaintenance")||MarkerActive(@"Local\SquadDock.Windows.Maintenance"));
        }
        catch(Exception){return false;}
    }

    private static bool MarkerActive(string name)
    {try{if(!Mutex.TryOpenExisting(name,out var handle))return false;handle.Dispose();return true;}catch(Exception){return true;}}
    private static void ExtractExact(PortableNativeStorage root,string target,PortableStagedDownload archive,string sid,CancellationToken ct)
    {
        var dirs=new List<(string Path,SafeFileHandle Handle,PortableNativeStorage.FileIdentity Id)>();
        var files=new Dictionary<string,PortableNativeStorage.FileIdentity>(StringComparer.Ordinal);
        void PinNew(string path){root.Verify();var h=PortableNativeStorage.CreateOwnedSubdirectory(path,sid,out var id);dirs.Add((path,h,id));}
        void Guard(){ct.ThrowIfCancellationRequested();root.Verify();foreach(var d in dirs)PortableNativeStorage.VerifyOwnedDirectory(d.Handle,d.Path,d.Id,sid);}
        try
        {
            PinNew(target);
            foreach(string relative in archive.Inspection.Directories)
            {Guard();PinNew(Path.Combine(target,relative.Replace('/',Path.DirectorySeparatorChar)));}
            var inspected=archive.ExtractVerified(relative=>
            {
                Guard();string full=Path.Combine(target,relative.Replace('/',Path.DirectorySeparatorChar));
                var stream=PortableNativeStorage.CreateOwnedTreeFile(full,sid,out var id);files.Add(full,id);return stream;
            },ct);
            if(inspected.Proof!=archive.Inspection.Proof)throw new CryptographicException("Prepared target archive identity changed.");
            var release=archive.Inspection.Proof.Release;
            byte[] zone=Encoding.ASCII.GetBytes("[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=https://github.com/"+GitHubUpdate.Repository+"/releases/download/"+release.Tag+"/"+release.ArchiveName+"\r\n");
            foreach(var (file,id) in files){Guard();PortableNativeStorage.MarkOwnedInternetZone(file,sid,id,zone);}
            using var closure=PortableManagedClosure.Open(target,inspected.Proof,sid,ct);closure.VerifyFresh(ct);
        }
        finally{foreach(var d in dirs.AsEnumerable().Reverse())d.Handle.Dispose();}
    }
    internal static PortableFixedApplyStore.BootstrapReceipt ReadReceipt(PortableNativeStorage root,string sid)
    {
        using var file=root.OpenRead(Path.Combine(root.DirectoryPath,PortableFixedApplyStore.ReceiptName));byte[] bytes=PortableFixedApplyStore.ReadBounded(file,16384);
        var receipt=JsonSerializer.Deserialize<PortableFixedApplyStore.BootstrapReceipt>(bytes,Options)??throw new InvalidDataException("Portable receipt missing.");
        if(!bytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(receipt,Options))||receipt.InstallId==Guid.Empty||receipt.OwnerSid!=sid||!Digest(receipt.MaintenanceExeSha256))
            throw new UnauthorizedAccessException("Exact portable bootstrap receipt unavailable.");return receipt;
    }
    internal static PortableStartupAnchor ReadAnchor(PortableNativeStorage root)
    {using var file=root.OpenRead(Path.Combine(root.DirectoryPath,PortableFixedApplyStore.AnchorName));return PortableStartupAnchorCodec.Decode(PortableFixedApplyStore.ReadBounded(file,PortableStartupAnchorCodec.MaxBytes));}
    private static void WriteNew(PortableNativeStorage root,string name,byte[] bytes)
    {
        string path=Path.Combine(root.DirectoryPath,name);using var file=root.CreateNewFile(path);
        var id=root.VerifyFile(file.SafeFileHandle,path);file.Write(bytes);file.Flush(true);file.Position=0;byte[] read=new byte[bytes.Length];file.ReadExactly(read);
        if(file.Length!=bytes.Length||!read.AsSpan().SequenceEqual(bytes))throw new IOException("New portable state readback differs.");root.RequireFileIdentity(file.SafeFileHandle,path,id);
    }
    private static void ReplaceInitialAnchor(PortableNativeStorage root,PortableStartupAnchor initial,PortableStartupAnchor pending)
    {
        string temp="AnchorNext-"+Guid.NewGuid().ToString("N")+".tmp";
        WriteNew(root,temp,PortableStartupAnchorCodec.Encode(pending));root.Verify();
        if(ReadAnchor(root)!=initial)throw new UnauthorizedAccessException("Initial portable anchor changed.");
        if(!MoveFileExW(Path.Combine(root.DirectoryPath,temp),Path.Combine(root.DirectoryPath,PortableFixedApplyStore.AnchorName),9))
            throw new Win32Exception(Marshal.GetLastWin32Error(),"Portable pending anchor durable replacement failed.");
        if(ReadAnchor(root)!=pending)throw new IOException("Portable pending anchor readback differs.");
    }
    internal static void RequireNames(PortableNativeStorage root,IEnumerable<string> names)
    {
        root.Verify();var exact=names.ToHashSet(StringComparer.Ordinal);var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(string path in Directory.EnumerateFileSystemEntries(root.DirectoryPath))
            if(seen.Count>=exact.Count||!seen.Add(Path.GetFileName(path)))throw new InvalidDataException("Unexpected fixed portable root content.");
        if(!seen.SetEquals(exact))throw new InvalidDataException("Fixed portable root contains missing or unexpected entries.");
    }
    internal sealed class HeldMaintenance(string path,string sid,SafeFileHandle dir,PortableNativeStorage.FileIdentity dirId,FileStream file,PortableNativeStorage.FileIdentity fileId):IDisposable
    {
        internal string ExecutablePath=>Path.Combine(path,PortableFixedApplyStore.MaintenanceExe);
        internal void Verify(){PortableNativeStorage.VerifyOwnedDirectory(dir,path,dirId,sid);PortableNativeStorage.VerifyOwnedTreeFile(file.SafeFileHandle,ExecutablePath,fileId,sid);
            if(!Directory.EnumerateFileSystemEntries(path).Select(Path.GetFileName).SequenceEqual([PortableFixedApplyStore.MaintenanceExe]))throw new InvalidDataException("Portable maintenance closure changed.");}
        public void Dispose(){file.Dispose();dir.Dispose();}
    }
    internal static HeldMaintenance OpenMaintenance(PortableNativeStorage root,PortableFixedApplyStore.BootstrapReceipt receipt,string sid,CancellationToken ct)
    {
        string path=Path.Combine(root.DirectoryPath,PortableFixedApplyStore.MaintenanceName);
        var dir=PortableNativeStorage.PinOwnedDirectory(path,sid,out var dirId);FileStream? file=null;
        try
        {
            if(!Directory.EnumerateFileSystemEntries(path).Select(Path.GetFileName).SequenceEqual([PortableFixedApplyStore.MaintenanceExe]))throw new InvalidDataException("Unexpected portable maintenance closure.");
            string exe=Path.Combine(path,PortableFixedApplyStore.MaintenanceExe);file=PortableNativeStorage.OpenOwnedTreeFile(exe,sid,out var fileId);
            if(file.Length is <1 or >PortablePayloadArchive.MaxMemberBytes||PortableFixedApplyStore.Hash(file,ct)!=receipt.MaintenanceExeSha256||!PortablePayloadArchive.IsX64Executable(file)||
                FileVersionInfo.GetVersionInfo(exe).ProductName!="Squadock Portable Maintenance")throw new CryptographicException("Reviewed maintenance component differs.");
            var result=new HeldMaintenance(path,sid,dir,dirId,file,fileId);result.Verify();return result;
        }
        catch{file?.Dispose();dir.Dispose();throw;}
    }
    private static bool Digest(string? value)=>value is {Length:64}&&value.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]private static extern bool MoveFileExW(string source,string destination,uint flags);
}
