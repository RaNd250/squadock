using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using SquadDock.Core.Updates;
using SquadDock.Windows;
using SquadDock.Windows.Desktop;

internal static class Harness
{
    private const string Api="https://api.github.com/repos/RaNd250/squadock",Web="https://github.com/RaNd250/squadock";
    private const string Running="2099.1.1.0",Version="2099.1.2.0",Tag="v"+Version+"-beta.2";
    private const string Zip="Squadock-"+Version+"-Windows-x64-UNSIGNED-BETA.zip",Commit="1111111111111111111111111111111111111111";
    private static string Digest(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static void Require(bool good,string message){if(!good)throw new InvalidOperationException(message);}
    private static byte[] Package()
    {
        // Structurally valid x64 PE metadata only, never executable code.
        var metadata=new MetadataBuilder();
        metadata.AddModule(0,metadata.GetOrAddString("inert fixture"),metadata.GetOrAddGuid(Guid.NewGuid()),default,default);
        var builder=new ManagedPEBuilder(new PEHeaderBuilder(machine:Machine.Amd64,imageCharacteristics:Characteristics.ExecutableImage),new MetadataRootBuilder(metadata),new BlobBuilder());
        var bytes=new BlobBuilder();builder.Serialize(bytes);
        var members=new Dictionary<string,byte[]>(StringComparer.Ordinal)
        {
            [PortablePayloadArchive.ExecutableName]=bytes.ToArray(),
            [PortablePayloadArchive.BuildInfoName]=Encoding.UTF8.GetBytes("Squadock QA only\nVersion: "+Version+"\nCommit: "+Commit+"\n"),
            ["Assets/icon.ico"]=[1,2,3],["Squadock.Core.dll"]=[4,5,6]
        };
        members[PortablePayloadArchive.InventoryName]=Encoding.UTF8.GetBytes(string.Concat(members.OrderBy(x=>x.Key,StringComparer.Ordinal).Select(x=>Digest(x.Value)+"  "+x.Key+"\n")));
        using var output=new MemoryStream();
        using(var z=new ZipArchive(output,ZipArchiveMode.Create,true))
            foreach(var (name,content) in members){using var entry=z.CreateEntry(name).Open();entry.Write(content);}
        return output.ToArray();
    }
    private sealed class Fixture(byte[] payload):HttpMessageHandler
    {
        internal int BinaryRequests,MetadataRequests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Require(req.Headers.Authorization is null&&!req.Headers.Contains("Cookie"),"Unexpected credential.");
            HttpResponseMessage Reply(HttpContent content)=>new(HttpStatusCode.OK){Content=content,RequestMessage=req};
            HttpResponseMessage Json(JsonNode node)=>Reply(new StringContent(node.ToJsonString(),Encoding.UTF8,"application/json"));
            JsonObject Asset()=>new(){{"id",101},{"name",Zip},{"size",payload.Length},{"state","uploaded"},
                {"url",Api+"/releases/assets/101"},{"browser_download_url",Web+"/releases/download/"+Tag+"/"+Zip},{"digest","sha256:"+Digest(payload)}};
            JsonObject Release()=>new(){{"id",11},{"draft",false},{"prerelease",true},{"immutable",true},{"tag_name",Tag},
                {"url",Api+"/releases/11"},{"assets_url",Api+"/releases/11/assets"},{"html_url",Web+"/releases/tag/"+Tag},
                {"body","Synthetic offline staging fixture only"},{"assets",new JsonArray(Asset())}};
            JsonObject GitObject()=>new(){{"type","commit"},{"sha",Commit},{"url",Api+"/git/commits/"+Commit}};
            string url=req.RequestUri!.OriginalString;
            if(url==Api+"/releases/assets/101"&&req.Headers.Accept.ToString()=="application/octet-stream")
            {
                BinaryRequests++;var content=new ByteArrayContent(payload);
                content.Headers.ContentType=new MediaTypeHeaderValue("application/octet-stream");return Task.FromResult(Reply(content));
            }
            MetadataRequests++;
            if(url==Api)return Task.FromResult(Json(new JsonObject{{"id",InteractiveUpdateClient.RepositoryId},{"full_name",GitHubUpdate.Repository},{"private",false},{"visibility","public"},{"url",Api},{"html_url",Web}}));
            if(url==Api+"/releases?per_page=30")return Task.FromResult(Json(new JsonArray(Release())));
            if(url==Api+"/releases/11")return Task.FromResult(Json(Release()));
            if(url==Api+"/releases/assets/101")return Task.FromResult(Json(Asset()));
            if(url==Api+"/git/ref/tags/"+Tag)return Task.FromResult(Json(new JsonObject{{"ref","refs/tags/"+Tag},{"url",Api+"/git/refs/tags/"+Tag},{"object",GitObject()}}));
            if(url==Api+"/git/commits/"+Commit)return Task.FromResult(Json(new JsonObject{{"sha",Commit},{"url",Api+"/git/commits/"+Commit}}));
            throw new InvalidOperationException("Unexpected synthetic endpoint.");
        }
    }
    private static void CheckAcl(FileSystemSecurity acl,string sid)
    {
        Require(acl.AreAccessRulesProtected,"Private ACL not protected.");
        Require(acl.GetOwner(typeof(SecurityIdentifier))?.Value==sid,"Unexpected private object owner.");
        var rules=acl.GetAccessRules(true,true,typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        Require(rules.Length==2&&rules.All(x=>x.AccessControlType==AccessControlType.Allow&&!x.IsInherited&&x.FileSystemRights==FileSystemRights.FullControl),"Unexpected private ACL grants.");
        Require(rules.Select(r=>r.IdentityReference.Value).ToHashSet().SetEquals([sid,"S-1-5-18"]),"Unexpected private ACL principal.");
    }
    private static async Task<int> Main(string[] args)
    {
        try
        {
            if(args.Length!=1||!PortableNativeStorage.ValidOwnerSid(args[0]))return 2;
            using var identity=WindowsIdentity.GetCurrent();using var process=Process.GetCurrentProcess();
            if(identity.User?.Value!=args[0]||!Program.VerifiedUnelevatedToken()||!Environment.UserInteractive||process.SessionId==0)
            {Console.Error.WriteLine("BLOCKED: no genuine interactive non-elevated fixture account.");return 77;}
            string local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            Require(!string.IsNullOrWhiteSpace(local)&&Directory.Exists(local),"Fixture profile LocalAppData unavailable; no fallback.");
            byte[] package=Package();var fixture=new Fixture(package);
            var ctor=typeof(InteractiveUpdateClient).GetConstructor(BindingFlags.NonPublic|BindingFlags.Instance,null,[typeof(HttpMessageHandler)],null)!;
            using var client=(InteractiveUpdateClient)ctor.Invoke([fixture]);
            var notice=(await client.ProbeAsync(Running))!;
            Require(notice.CanDownload&&fixture.BinaryRequests==0,"Metadata-only probe failed.");
            try {using var rejected=await PortableUpdateStaging.StageAsync(client,notice,Running,false);throw new InvalidOperationException("No approval incorrectly accepted.");}
            catch(UnauthorizedAccessException){}
            Require(fixture.BinaryRequests==0,"Download without approval.");
            string stagedPath;
            using(var stage=await PortableUpdateStaging.StageAsync(client,notice,Running,true))
            {
                Require(!stage.CanApply&&!PortableUpdateStaging.IsSupportedInstalledPortable(),"Fixture unexpectedly enabled apply.");
                Require(stage.Notice==notice&&fixture.BinaryRequests==1&&fixture.MetadataRequests>=12,"Exact metadata reread missing.");
                stagedPath=stage.ArchivePath;
                string dir=Path.GetDirectoryName(stagedPath)!;
                Require(Path.GetDirectoryName(dir)==local&&Path.GetFileName(dir).StartsWith("Squadock-PortableDownload-",StringComparison.Ordinal)&&Path.GetFileName(stagedPath)==Zip,"Wrong profile storage.");
                CheckAcl(new DirectoryInfo(dir).GetAccessControl(),args[0]);CheckAcl(new FileInfo(stagedPath).GetAccessControl(),args[0]);
                Require(File.ReadAllBytes(stagedPath).SequenceEqual(package),"Held ZIP bytes differed.");
                string zone=File.ReadAllText(stagedPath+":Zone.Identifier");
                Require(zone=="[ZoneTransfer]\r\nZoneId=3\r\nHostUrl="+Web+"/releases/download/"+Tag+"/"+Zip+"\r\n","Internet zone mismatch.");
                Require(Directory.GetFileSystemEntries(dir).SequenceEqual([stagedPath]),"Unexpected extracted or staged members.");
                try{using var f=File.Open(stagedPath,FileMode.Open,FileAccess.Write,FileShare.ReadWrite);throw new InvalidOperationException("Live readonly lease allowed writes.");}
                catch(IOException){}
            }
            Require(File.Exists(stagedPath),"Staged approved ZIP did not remain for manual use.");
            Console.WriteLine("PASS: actual standard interactive user, mock-only transport, private ACL, exact held ZIP, ZoneId=3, no extraction/apply/execution.");
            return 0;
        }
        catch(Exception e){Console.Error.WriteLine("FAIL: "+e);return 1;}
    }
}
