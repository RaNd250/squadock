// SPDX-License-Identifier: AGPL-3.0-or-later
using System.IO.Compression;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace SquadDock.Core.Updates;

public sealed record PortableReleaseIdentity(string Version,string Tag,long ReleaseId,long AssetId,string ArchiveName,
    long ArchiveSize,string ArchiveSha256,string SourceCommit)
{
    internal void Validate()
    {
        var version=GitHubUpdate.ParseVersion(Version);
        if(!Regex.IsMatch(Tag,@"\Av"+Regex.Escape(version.ToString())+@"-beta\.[1-9][0-9]{0,5}\z",RegexOptions.CultureInvariant)||
            ReleaseId<=0||AssetId<=0||ArchiveName!=$"Squadock-{version}-Windows-x64-UNSIGNED-BETA.zip"||
            ArchiveSize is <1 or >PortablePayloadArchive.MaxArchiveBytes||!PortablePayloadArchive.IsDigest(ArchiveSha256)||
            SourceCommit is null||!Regex.IsMatch(SourceCommit,@"\A[0-9a-f]{40}\z",RegexOptions.CultureInvariant)||SourceCommit.All(c=>c=='0'))
            throw new InvalidDataException("Invalid immutable portable release identity.");
    }
}
public sealed record PortablePayloadFile(string RelativePath,long Size,string Sha256);
public sealed record PortablePayloadProof(PortableReleaseIdentity Release,string InventorySha256)
{
    internal void Validate(){Release.Validate();if(!PortablePayloadArchive.IsDigest(InventorySha256))throw new InvalidDataException("Invalid portable inventory identity.");}
}
public sealed record PortablePayloadInspection(PortablePayloadProof Proof,IReadOnlyList<PortablePayloadFile> Files,IReadOnlyList<string> Directories);

/// <summary>Exact full portable ZIP verification and stream-only extraction.
/// The caller provides a bounded exclusive create-new output per already
/// validated canonical relative member. No filesystem path, process launch,
/// platform elevation, or application data migration is performed here.</summary>
public static class PortablePayloadArchive
{
    public const string InventoryName="PACKAGE-FILES.SHA256",BuildInfoName="BUILD-INFO.txt",ExecutableName="Squadock.Windows.exe";
    public const long MaxArchiveBytes=512L*1024*1024,MaxExpandedBytes=4L*1024*1024*1024,MaxMemberBytes=1024L*1024*1024;
    public const int MaxFiles=4096,MaxDirectories=1024,MaxInventoryBytes=1024*1024,MaxBuildInfoBytes=16384;
    private static readonly UTF8Encoding StrictUtf8=new(false,true);
    private static readonly Regex Segment=new(@"\A[A-Za-z0-9._+\-]+\z",RegexOptions.CultureInvariant);
    private static readonly Regex Device=new(@"\A(?:CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])\z",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    internal static bool IsDigest(string? text)=>text is {Length:64}&&text.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
    public static bool SafeRelativePath(string? path)
    {
        if(path is null||path.Length is <1 or >240)return false;
        foreach(string part in path.Split('/'))
            if(!Segment.IsMatch(part)||part.Length>100||part is "." or ".."||part.EndsWith('.')||Device.IsMatch(part.Split('.')[0]))return false;
        return true;
    }
    private static string Digest(ReadOnlySpan<byte> bytes)=>Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    public static IReadOnlyDictionary<string,string> ReadInventory(ReadOnlySpan<byte> bytes)
    {
        if(bytes.Length is <1 or >MaxInventoryBytes)throw new InvalidDataException("Invalid portable inventory size.");
        string text;try{text=StrictUtf8.GetString(bytes);}catch(DecoderFallbackException e){throw new InvalidDataException("Invalid portable inventory encoding.",e);}
        if(!text.EndsWith('\n')||text.Contains('\r'))throw new InvalidDataException("Noncanonical portable inventory lines.");
        var result=new Dictionary<string,string>(StringComparer.Ordinal);var aliases=new HashSet<string>(StringComparer.OrdinalIgnoreCase);string? previous=null;
        foreach(string line in text[..^1].Split('\n'))
        {
            if(result.Count>=MaxFiles||line.Length<67||line[64]!=' '||line[65]!=' ')throw new InvalidDataException("Invalid portable inventory record.");
            string hash=line[..64],path=line[66..];
            if(!IsDigest(hash)||!SafeRelativePath(path)||path.Equals(InventoryName,StringComparison.OrdinalIgnoreCase)||
                !aliases.Add(path)||(previous is not null&&StringComparer.Ordinal.Compare(previous,path)>=0))
                throw new InvalidDataException("Duplicate, aliased or noncanonical portable inventory member.");
            result.Add(path,hash);previous=path;
        }
        if(!result.ContainsKey(BuildInfoName)||!result.ContainsKey(ExecutableName))throw new InvalidDataException("Portable app executable/build identity missing.");
        _=DirectoryNames(result.Keys.Append(InventoryName));
        return result;
    }
    public static IReadOnlyList<string> DirectoryNames(IEnumerable<string> names)
    {
        var fileNames=new HashSet<string>(names,StringComparer.OrdinalIgnoreCase);
        var directories=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach(string name in fileNames)
        {
            if(!SafeRelativePath(name))throw new InvalidDataException("Invalid portable member name.");
            int i=name.LastIndexOf('/');
            while(i>=0)
            {
                string dir=name[..i];
                if(fileNames.Contains(dir)||directories.Count>=MaxDirectories&&!directories.ContainsKey(dir)||
                    directories.TryGetValue(dir,out var prior)&&prior!=dir)throw new InvalidDataException("Portable file/directory conflict or alias.");
                directories.TryAdd(dir,dir);i=dir.LastIndexOf('/');
            }
        }
        return directories.Values.OrderBy(x=>x.Count(c=>c=='/')).ThenBy(x=>x,StringComparer.Ordinal).ToArray();
    }
    public static void VerifyBuildInfo(ReadOnlySpan<byte> content,PortableReleaseIdentity release)
    {
        if(content.Length is <1 or >MaxBuildInfoBytes)throw new InvalidDataException("Portable build identity exceeds bounds.");
        if(content.StartsWith(new byte[]{0xef,0xbb,0xbf}))content=content[3..];
        string text=StrictUtf8.GetString(content).Replace("\r\n","\n",StringComparison.Ordinal);
        if(text.Any(c=>char.IsControl(c)&&c is not '\n' and not '\t')||text.Contains('\ufeff'))throw new InvalidDataException("Invalid portable build identity.");
        string Field(string label)
        {
            string[] lines=text.Split('\n').Where(x=>x.TrimStart().StartsWith(label+":",StringComparison.OrdinalIgnoreCase)).ToArray();
            if(lines.Length!=1||!lines[0].StartsWith(label+": ",StringComparison.Ordinal))throw new InvalidDataException("Invalid portable build field.");
            return lines[0][(label.Length+2)..];
        }
        if(Field("Version")!=release.Version||Field("Commit")!=release.SourceCommit)throw new InvalidDataException("Portable version/source differs from immutable release.");
    }
    public static bool IsX64Executable(Stream input)
    {
        if(!input.CanSeek)return false;input.Position=0;
        try
        {
            using var pe=new PEReader(input,PEStreamOptions.LeaveOpen);
            return pe.PEHeaders.PEHeader?.Magic==PEMagic.PE32Plus&&pe.PEHeaders.CoffHeader.Machine==Machine.Amd64&&
                pe.PEHeaders.CoffHeader.Characteristics.HasFlag(Characteristics.ExecutableImage)&&
                !pe.PEHeaders.CoffHeader.Characteristics.HasFlag(Characteristics.Dll);
        }
        catch(BadImageFormatException){return false;}
        finally{input.Position=0;}
    }
    /// <summary>Independently hash the exact authenticated complete ZIP, reject
    /// aliases/traversal/device/link/reparse metadata and every unexpected file,
    /// then verify every member digest while writing exclusive fresh streams.
    /// No ZIP attributes, symlink targets, executable or metadata instructions
    /// are ever applied. Optional null output validates without materializing.</summary>
    public static PortablePayloadInspection Inspect(Stream archive,PortableReleaseIdentity release,
        Func<string,Stream>? createNewOutput=null,CancellationToken ct=default)
    {
        release.Validate();
        if(!archive.CanRead||!archive.CanSeek||archive.Position!=0||archive.Length!=release.ArchiveSize)
            throw new InvalidDataException("Exact portable ZIP stream unavailable.");
        string measured=HashExact(archive,release.ArchiveSize,null,ct);
        if(measured!=release.ArchiveSha256)throw new CryptographicException("Portable ZIP digest differs from approved immutable release.");
        archive.Position=0;
        using var zip=new ZipArchive(archive,ZipArchiveMode.Read,leaveOpen:true);
        if(zip.Entries.Count is <1 or >MaxFiles+MaxDirectories+1)throw new InvalidDataException("Portable ZIP count invalid.");
        var files=new Dictionary<string,ZipArchiveEntry>(StringComparer.Ordinal);
        var dirs=new HashSet<string>(StringComparer.Ordinal);var aliases=new HashSet<string>(StringComparer.OrdinalIgnoreCase);long total=0;
        foreach(var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();bool directory=entry.FullName.EndsWith('/');
            string relative=directory?entry.FullName[..^1]:entry.FullName;
            if(!SafeRelativePath(relative)||!aliases.Add(relative))throw new InvalidDataException("Invalid or aliased portable ZIP member.");
            int raw=entry.ExternalAttributes,unixType=(raw>>16)&0xf000;
            if((raw&0x440)!=0||unixType!=0&&unixType!=(directory?0x4000:0x8000)||!directory&&(raw&0x10)!=0)
                throw new InvalidDataException("Nonregular, link/reparse/device portable ZIP member.");
            if(directory)
            {
                if(entry.Length!=0||entry.CompressedLength>128||dirs.Count>=MaxDirectories)throw new InvalidDataException("Invalid portable directory entry.");
                dirs.Add(relative);continue;
            }
            if(files.Count>=MaxFiles+1||entry.Length<0||entry.Length>MaxMemberBytes||entry.Length>MaxExpandedBytes-total||
                entry.CompressedLength<0||entry.CompressedLength>release.ArchiveSize||entry.Length>0&&entry.CompressedLength==0)
                throw new InvalidDataException("Portable ZIP expanded size invalid.");
            total+=entry.Length;files.Add(relative,entry);
        }
        if(!files.TryGetValue(InventoryName,out var index)||index.Length is <1 or >MaxInventoryBytes)throw new InvalidDataException("Exact portable inventory missing.");
        byte[] inventory=ReadEntry(index,MaxInventoryBytes,ct);
        var expected=ReadInventory(inventory);
        if(!files.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(expected.Keys.Append(InventoryName)))
            throw new InvalidDataException("Portable ZIP contains missing or unexpected members.");
        var wantedDirs=DirectoryNames(files.Keys);
        if(!dirs.IsSubsetOf(wantedDirs.ToHashSet(StringComparer.Ordinal)))throw new InvalidDataException("Portable ZIP contains unexpected directory.");
        VerifyBuildInfo(ReadEntry(files[BuildInfoName],MaxBuildInfoBytes,ct),release);
        // The Windows adapter independently verifies native EXE+PE version
        // resources after extraction. Pure parser also checks architecture.
        byte[] exe=ReadEntry(files[ExecutableName],16*1024*1024,ct);
        using(var executable=new MemoryStream(exe,false))
            if(!IsX64Executable(executable))throw new InvalidDataException("Portable app is not native x64 PE.");
        var proof=new PortablePayloadProof(release,Digest(inventory));var observed=new List<PortablePayloadFile>();
        foreach(var (path,entry) in files.OrderBy(x=>x.Key,StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();string digest=path==InventoryName?proof.InventorySha256:expected[path];
            using var input=entry.Open();using var output=createNewOutput?.Invoke(path);
            if(createNewOutput is not null&&(output is null||!output.CanWrite||!output.CanSeek||output.Position!=0||output.Length!=0))
                throw new IOException("Fresh exclusive portable member stream required.");
            string actual=HashExact(input,entry.Length,output,ct);
            if(actual!=digest)throw new CryptographicException("Portable ZIP member digest differs.");
            output?.Flush();observed.Add(new(path,entry.Length,digest));
        }
        archive.Position=0;
        if(HashExact(archive,release.ArchiveSize,null,ct)!=release.ArchiveSha256)
            throw new CryptographicException("Portable ZIP changed during inspection.");
        archive.Position=0;return new(proof,observed.AsReadOnly(),wantedDirs);
    }
    private static byte[] ReadEntry(ZipArchiveEntry entry,int maximum,CancellationToken ct)
    {
        if(entry.Length is <1||entry.Length>maximum)throw new InvalidDataException("Portable metadata/entry size invalid.");
        byte[] bytes=new byte[(int)entry.Length];using var input=entry.Open();ct.ThrowIfCancellationRequested();input.ReadExactly(bytes);
        if(input.ReadByte()!=-1)throw new InvalidDataException("Portable ZIP entry changed length.");ct.ThrowIfCancellationRequested();return bytes;
    }
    internal static string HashExact(Stream input,long size,Stream? output,CancellationToken ct)
    {
        if(size<0)throw new InvalidDataException("Invalid byte length.");
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);byte[] buffer=new byte[65536];long left=size;
        while(left>0){ct.ThrowIfCancellationRequested();int read=input.Read(buffer,0,(int)Math.Min(left,buffer.Length));if(read<=0)throw new InvalidDataException("Truncated portable bytes.");hash.AppendData(buffer.AsSpan(0,read));output?.Write(buffer,0,read);left-=read;}
        if(input.ReadByte()!=-1)throw new InvalidDataException("Portable byte length exceeds declared size.");
        ct.ThrowIfCancellationRequested();return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }
}
