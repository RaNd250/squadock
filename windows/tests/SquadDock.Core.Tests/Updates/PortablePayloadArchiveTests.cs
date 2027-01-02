// SPDX-License-Identifier: AGPL-3.0-or-later
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using SquadDock.Core.Updates;
using Xunit;

namespace SquadDock.Core.Tests.Updates;
public sealed class PortablePayloadArchiveTests
{
    private const string Version="2027.1.13.0",Tag="v"+Version+"-beta.7",Commit="0123456789abcdef0123456789abcdef01234567";
    private static string Digest(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static byte[] Pe(Machine machine=Machine.Amd64)
    {
        var metadata=new MetadataBuilder();
        metadata.AddModule(0,metadata.GetOrAddString("fixture"),metadata.GetOrAddGuid(Guid.NewGuid()),default,default);
        var builder=new ManagedPEBuilder(new PEHeaderBuilder(machine:machine,imageCharacteristics:Characteristics.ExecutableImage),
            new MetadataRootBuilder(metadata),new BlobBuilder());
        var bytes=new BlobBuilder();builder.Serialize(bytes);return bytes.ToArray();
    }
    private static Dictionary<string,byte[]> Members(Machine machine=Machine.Amd64)=>new(StringComparer.Ordinal)
    {
        [PortablePayloadArchive.ExecutableName]=Pe(machine),
        [PortablePayloadArchive.BuildInfoName]=Encoding.UTF8.GetBytes("Squadock\nVersion: "+Version+"\nCommit: "+Commit+"\n"),
        ["Assets/icon.ico"]=[1,2,3],["Squadock.Core.dll"]=[4,5,6]
    };
    private static byte[] Index(Dictionary<string,byte[]> members)=>Encoding.UTF8.GetBytes(string.Concat(members.OrderBy(x=>x.Key,StringComparer.Ordinal).Select(x=>Digest(x.Value)+"  "+x.Key+"\n")));
    private static (byte[] Bytes,PortableReleaseIdentity Release) Build(Dictionary<string,byte[]>? members=null,
        Action<ZipArchive>? extra=null,byte[]? index=null,bool includeIndex=true)
    {
        members??=Members();using var outp=new MemoryStream();
        using(var zip=new ZipArchive(outp,ZipArchiveMode.Create,true))
        {
            foreach(var (path,bytes) in members)Add(zip,path,bytes);
            if(includeIndex)Add(zip,PortablePayloadArchive.InventoryName,index??Index(members));
            extra?.Invoke(zip);
        }
        byte[] all=outp.ToArray();
        return(all,new(Version,Tag,123,456,$"Squadock-{Version}-Windows-x64-UNSIGNED-BETA.zip",all.LongLength,Digest(all),Commit));
    }
    private static void Add(ZipArchive zip,string path,byte[] bytes,int? attrs=null)
    {
        var e=zip.CreateEntry(path);if(attrs.HasValue)e.ExternalAttributes=attrs.Value;
        using var s=e.Open();s.Write(bytes);
    }
    private static void Reject((byte[] Bytes,PortableReleaseIdentity Release) package)
    {
        int writes=0;using var input=new MemoryStream(package.Bytes,false);
        Assert.ThrowsAny<Exception>(()=>PortablePayloadArchive.Inspect(input,package.Release,_=>{writes++;return new MemoryStream();}));
        // Layout/version/PE are rejected before creating any output.
        Assert.Equal(0,writes);
    }

    [Fact]
    public void CompleteVerifiedZipExtractsExactManagedMembers()
    {
        var members=Members();var p=Build(members);var outputs=new Dictionary<string,MemoryStream>();
        using var input=new MemoryStream(p.Bytes,false);
        var proof=PortablePayloadArchive.Inspect(input,p.Release,path=>{var s=new MemoryStream();outputs.Add(path,s);return s;});
        Assert.Equal(p.Release,proof.Proof.Release);Assert.Equal(Digest(Index(members)),proof.Proof.InventorySha256);
        Assert.Equal(["Assets"],proof.Directories);Assert.Equal(members.Count+1,proof.Files.Count);
        foreach(var (path,bytes) in members)Assert.Equal(bytes,outputs[path].ToArray());
        Assert.Equal(Index(members),outputs[PortablePayloadArchive.InventoryName].ToArray());
    }
    [Theory]
    [InlineData("../evil.exe")]
    [InlineData("Assets\\escape.dll")]
    [InlineData("/absolute.dll")]
    [InlineData("C:/absolute.dll")]
    [InlineData("COM1.dll")]
    [InlineData("payload.dll:evil")]
    [InlineData("foo/../evil.dll")]
    [InlineData("Assets/Icon.ico")]
    [InlineData("assets/second.ico")]
    [InlineData("Assets/file.")]
    public void RejectsTraversalAliasesAndUnexpectedMembers(string name)=>Reject(Build(extra:z=>Add(z,name,[1])));
    [Fact]
    public void RejectsDuplicateAndLinkAndUnexpectedDirectory()
    {
        Reject(Build(extra:z=>Add(z,PortablePayloadArchive.ExecutableName,[1])));
        Reject(Build(extra:z=>Add(z,"foreign-link",[(byte)'x'],unchecked((int)0xa0000000))));
        Reject(Build(extra:z=>Add(z,"foreign-device",[(byte)'x'],0x440)));
        Reject(Build(extra:z=>Add(z,"unknown/",[])));
    }
    [Fact]
    public void RejectsMissingInventoryOrCaseAliasBeforeWrite()
    {
        Reject(Build(includeIndex:false));
        var m=Members();m["assets/second.ico"]=[1];Reject(Build(m));
    }
    [Fact]
    public void RejectsMissingExpectedFileAndBuildMismatch()
    {
        var original=Members();var index=Index(original);original.Remove("Squadock.Core.dll");Reject(Build(original,index:index));
        var m=Members();m[PortablePayloadArchive.BuildInfoName]=Encoding.UTF8.GetBytes("Version: 2027.1.11.0\nCommit: "+Commit+"\n");Reject(Build(m));
        m=Members();m[PortablePayloadArchive.BuildInfoName]=Encoding.UTF8.GetBytes("Version: "+Version+"\nCommit: "+new string('a',40)+"\n");Reject(Build(m));
    }
    [Fact]
    public void RejectsWrongPeArchitectureAndWrongZipDigest()
    {
        Reject(Build(Members(Machine.I386)));
        var p=Build();Reject((p.Bytes,p.Release with {ArchiveSha256=new string('a',64)}));
    }
    [Fact]
    public void RejectsTamperedMemberAgainstCompleteInventory()
    {
        var m=Members();byte[] index=Index(m);m["Squadock.Core.dll"]=[8,9,10];
        var p=Build(m,index:index);using var input=new MemoryStream(p.Bytes,false);
        Assert.Throws<CryptographicException>(()=>PortablePayloadArchive.Inspect(input,p.Release));
    }
    [Fact]
    public void RejectsImmutableIdentityAliases()
    {
        var p=Build();
        Reject((p.Bytes,p.Release with {Tag="v2027.1.13.0-beta.07"}));
        Reject((p.Bytes,p.Release with {ArchiveName="SquadDock-2027.1.13.0-Windows-x64-UNSIGNED-BETA.zip"}));
        Reject((p.Bytes,p.Release with {SourceCommit=new string('0',40)}));
    }
}
