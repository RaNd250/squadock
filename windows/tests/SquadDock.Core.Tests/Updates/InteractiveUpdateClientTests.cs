// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using SquadDock.Core.Updates;
using Xunit;

namespace SquadDock.Core.Tests.Updates;

public sealed class InteractiveUpdateClientTests
{
    private const string Api="https://api.github.com/repos/RaNd250/squadock",Web="https://github.com/RaNd250/squadock";
    private const string Running="2027.1.12.0",VersionText="2027.1.13.0",Tag="v"+VersionText+"-beta.7";
    private const string Zip="Squadock-"+VersionText+"-Windows-x64-UNSIGNED-BETA.zip";
    private const string Commit="1111111111111111111111111111111111111111",OtherCommit="2222222222222222222222222222222222222222",
        Annotation="3333333333333333333333333333333333333333";
    private const string Cdn="https://release-assets.githubusercontent.com/github-production-release-asset/1517378011/11111111-2222-4333-8444-555555555555?sig=fixture";
    private static readonly byte[] Bytes=Encoding.ASCII.GetBytes("PK\x03\x04 synthetic exact zip transport bytes");
    private static string Hash=>Convert.ToHexString(SHA256.HashData(Bytes)).ToLowerInvariant();
    private static InteractiveReleaseNotice Candidate()=>new(new Version(2027,1,13,0),7,Tag,11,101,Zip,Bytes.Length,Hash,true,
        new Uri(Web+"/releases/tag/"+Tag),"Plain notes\nSecond line",Commit);
    private static JsonObject Repo()=>new(){{"id",InteractiveUpdateClient.RepositoryId},{"full_name",GitHubUpdate.Repository},
        {"private",false},{"visibility","public"},{"url",Api},{"html_url",Web}};
    private static JsonObject Asset(string version=VersionText,int? beta=7,long id=101,bool digest=true)
    {
        string tag="v"+version+(beta.HasValue?"-beta."+beta:"");
        string name="Squadock-"+version+"-Windows-x64"+(beta.HasValue?"-UNSIGNED-BETA":"")+".zip";
        var a=new JsonObject{{"id",id},{"name",name},{"size",Bytes.Length},{"state","uploaded"},
            {"url",Api+"/releases/assets/"+id},{"browser_download_url",Web+"/releases/download/"+tag+"/"+name}};
        if(digest)a["digest"]="sha256:"+Hash;return a;
    }
    private static JsonObject Release(string version=VersionText,int? beta=7,long id=11,long asset=101,bool immutable=true,bool digest=true)
    {
        string tag="v"+version+(beta.HasValue?"-beta."+beta:"");
        return new(){{"id",id},{"draft",false},{"prerelease",beta.HasValue},{"immutable",immutable},
            {"tag_name",tag},{"url",Api+"/releases/"+id},{"assets_url",Api+"/releases/"+id+"/assets"},{"html_url",Web+"/releases/tag/"+tag},
            {"body","Plain notes\r\nSecond line\u202e\u0001"},{"assets",new JsonArray(Asset(version,beta,asset,digest))}};
    }
    private static JsonObject GitObject(string type,string sha)=>new(){{"type",type},{"sha",sha},{"url",Api+"/git/"+(type=="tag"?"tags/":"commits/")+sha}};
    private sealed class Fixture : HttpMessageHandler
    {
        internal readonly List<(string Url,string? Accept)> Requests=[];
        internal int BinaryRequests,MetadataAfterDownload;
        internal JsonObject Repository=Repo();
        internal JsonArray Listing=new(Release());
        internal JsonObject ExactRelease=Release(),ExactAsset=Asset();
        internal bool Annotated,MissingTag,SecondRedirect,CancelBinary,ReturnJsonBinary,WrongOrigin;
        internal byte[] Payload=Bytes;
        internal string? Redirect;
        internal string? RawListing;
        internal Action<Fixture>? AfterBinary;
        internal string Source=Commit;
        internal long? ContentLengthOverride;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Assert.Null(request.Headers.Authorization);Assert.False(request.Headers.Contains("Cookie"));
            string url=request.RequestUri!.OriginalString,accept=request.Headers.Accept.ToString();
            Requests.Add((url,accept));
            HttpResponseMessage Reply(HttpStatusCode code,HttpContent content)
            {
                return new(code){Content=content,RequestMessage=WrongOrigin?new HttpRequestMessage(HttpMethod.Get,"https://wrong.example/"):request};
            }
            HttpResponseMessage Json(JsonNode node)=>Reply(HttpStatusCode.OK,new StringContent(node.ToJsonString(),Encoding.UTF8,"application/json"));
            if(url==Api+"/releases/assets/101"&&accept=="application/octet-stream")
            {
                BinaryRequests++;AfterBinary?.Invoke(this);
                if(CancelBinary)throw new OperationCanceledException(ct);
                if(Redirect is not null)
                {
                    var r=Reply(HttpStatusCode.Found,new ByteArrayContent([]));r.Headers.Location=new Uri(Redirect,UriKind.RelativeOrAbsolute);return Task.FromResult(r);
                }
                return Task.FromResult(Binary());
            }
            HttpResponseMessage Binary()
            {
                var content=new ByteArrayContent(Payload);
                content.Headers.ContentType=new MediaTypeHeaderValue(ReturnJsonBinary?"application/json":"application/octet-stream");
                if(ContentLengthOverride is long len)content.Headers.ContentLength=len;
                return Reply(HttpStatusCode.OK,content);
            }
            if(Redirect is not null&&url==Redirect)
            {
                if(SecondRedirect)
                {
                    var r=Reply(HttpStatusCode.Found,new ByteArrayContent([]));r.Headers.Location=new Uri("https://evil.example/");return Task.FromResult(r);
                }
                return Task.FromResult(Binary());
            }
            if(BinaryRequests>0)MetadataAfterDownload++;
            if(url==Api)return Task.FromResult(Json(Repository));
            if(url==Api+"/releases?per_page=30")return Task.FromResult(RawListing is null?Json(Listing):Reply(HttpStatusCode.OK,new StringContent(RawListing)));
            if(url==Api+"/releases/11")return Task.FromResult(Json(ExactRelease));
            if(url==Api+"/releases/assets/101")return Task.FromResult(Json(ExactAsset));
            if(url==Api+"/git/ref/tags/"+Tag)
            {
                if(MissingTag)return Task.FromResult(Reply(HttpStatusCode.NotFound,new ByteArrayContent([])));
                return Task.FromResult(Json(new JsonObject{{"ref","refs/tags/"+Tag},{"url",Api+"/git/refs/tags/"+Tag},
                    {"object",GitObject(Annotated?"tag":"commit",Annotated?Annotation:Source)}}));
            }
            if(url==Api+"/git/tags/"+Annotation)return Task.FromResult(Json(new JsonObject{{"sha",Annotation},{"tag",Tag},
                {"url",Api+"/git/tags/"+Annotation},{"object",GitObject("commit",Source)}}));
            if(url==Api+"/git/commits/"+Source)return Task.FromResult(Json(new JsonObject{{"sha",Source},{"url",Api+"/git/commits/"+Source}}));
            throw new InvalidOperationException("Unexpected HTTP request: "+url);
        }
    }

    [Theory]
    [InlineData(false)][InlineData(true)]
    public async Task DiscoveryVerifiesExactSourceAndPlainNotesWithoutBinaryRequest(bool annotated)
    {
        var f=new Fixture{Annotated=annotated};using var client=new InteractiveUpdateClient(f);
        var notice=await client.ProbeAsync(Running);
        Assert.Equal(Candidate(),notice);Assert.True(notice!.CanDownload);
        Assert.Equal(0,f.BinaryRequests);Assert.All(f.Requests,r=>Assert.Equal("application/vnd.github+json",r.Accept));
        Assert.Contains(f.Requests,r=>r.Url==Api+"/git/commits/"+Commit);
        if(annotated)Assert.Contains(f.Requests,r=>r.Url==Api+"/git/tags/"+Annotation);
    }

    [Theory]
    [InlineData(0)][InlineData(1)][InlineData(2)][InlineData(3)]
    public async Task MissingImmutableDigestOrSourceIsViewOnlyWithoutDownload(int reason)
    {
        var f=new Fixture();
        var release=Release(immutable:reason!=0,digest:reason!=1);
        if(reason==2)release.Remove("immutable");
        if(reason==3)f.MissingTag=true;
        f.Listing=new JsonArray(release);
        using var client=new InteractiveUpdateClient(f);
        var notice=await client.ProbeAsync(Running);
        Assert.NotNull(notice);Assert.False(notice!.CanDownload);Assert.Null(notice.SourceCommit);Assert.Equal(0,f.BinaryRequests);
        int before=f.Requests.Count;
        await Assert.ThrowsAsync<InvalidOperationException>(()=>client.DownloadApprovedAsync(notice,Running,true,new MemoryStream()));
        Assert.Equal(before,f.Requests.Count);
    }

    [Fact]
    public async Task NewestMutableWinsAndDoesNotFallbackToOlderEligibleZip()
    {
        var f=new Fixture{Listing=new JsonArray(Release("2027.1.14.0",1,12,102,false),Release())};
        using var client=new InteractiveUpdateClient(f);var n=await client.ProbeAsync(Running);
        Assert.Equal(new Version(2027,1,14,0),n!.Version);Assert.False(n.CanDownload);Assert.Equal(0,f.BinaryRequests);
    }
    [Theory]
    [InlineData(true)][InlineData(false)]
    public async Task SetupOnlyOrSameVersionAreNeverCandidates(bool setup)
    {
        var f=new Fixture();var r=Release(version:setup?VersionText:Running);
        if(setup)
        {
            var a=(JsonObject)r["assets"]!.AsArray()[0]!;a["name"]=Zip.Replace(".zip","-Setup.exe");
        }
        f.Listing=new JsonArray(r);using var client=new InteractiveUpdateClient(f);
        Assert.Null(await client.ProbeAsync(Running));Assert.Equal(0,f.BinaryRequests);
    }

    [Theory]
    [InlineData("repo-id")][InlineData("repo-name")][InlineData("repo-private")][InlineData("repo-url")]
    [InlineData("asset-url")][InlineData("size")][InlineData("state")][InlineData("digest")][InlineData("asset-duplicate")][InlineData("release-duplicate")]
    [InlineData("nested-duplicate")][InlineData("release-url")][InlineData("origin")]
    public async Task RejectMalformedOrForeignMetadata(string failure)
    {
        var f=new Fixture();var release=f.Listing[0]!.AsObject();var asset=release["assets"]!.AsArray()[0]!.AsObject();
        switch(failure)
        {
            case "repo-id":f.Repository["id"]=7;break;
            case "repo-name":f.Repository["full_name"]="other/squadock";break;
            case "repo-private":f.Repository["private"]=true;break;
            case "repo-url":f.Repository["url"]="https://evil.example/";break;
            case "asset-url":asset["browser_download_url"]="https://evil.example/"+Zip;break;
            case "size":asset["size"]=InteractiveUpdateClient.MaxZipBytes+1;break;
            case "state":asset["state"]="new";break;
            case "digest":asset["digest"]="sha1:abc";break;
            case "asset-duplicate":release["assets"]!.AsArray().Add(asset.DeepClone());break;
            case "release-duplicate":f.Listing.Add(release.DeepClone());break;
            case "nested-duplicate":f.RawListing="[{\"id\":1,\"author\":{\"x\":1,\"x\":2}}]";break;
            case "release-url":release["url"]="https://evil.example/";break;
            case "origin":f.WrongOrigin=true;break;
        }
        using var client=new InteractiveUpdateClient(f);
        await Assert.ThrowsAsync<InvalidDataException>(()=>client.ProbeAsync(Running));Assert.Equal(0,f.BinaryRequests);
    }

    [Fact]
    public async Task NoApprovalOrStaleOrInvalidStreamDoesNotContactNetwork()
    {
        var f=new Fixture();using var client=new InteractiveUpdateClient(f);using var stream=new MemoryStream();
        await Assert.ThrowsAsync<InvalidOperationException>(()=>client.DownloadApprovedAsync(Candidate(),Running,false,stream));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>client.DownloadApprovedAsync(Candidate(),VersionText,true,stream));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>client.DownloadApprovedAsync(Candidate() with {SourceCommit=null},Running,true,stream));
        stream.WriteByte(1);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>client.DownloadApprovedAsync(Candidate(),Running,true,stream));
        using var cancel=new CancellationTokenSource();cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>client.DownloadApprovedAsync(Candidate(),Running,true,new MemoryStream(),cancel.Token));
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData(false)][InlineData(true)]
    public async Task ApprovedExactZipIsReadBackAndMetadataReverifiedBeforeAndAfter(bool redirect)
    {
        var f=new Fixture{Redirect=redirect?Cdn:null};
        using var client=new InteractiveUpdateClient(f);using var stream=new MemoryStream();
        var download=await client.DownloadApprovedAsync(Candidate(),Running,true,stream);
        Assert.Equal(Candidate(),download.Notice);Assert.Equal(Bytes,stream.ToArray());Assert.Equal(0,stream.Position);Assert.Equal(1,f.BinaryRequests);
        Assert.True(f.MetadataAfterDownload>=5);
        Assert.Equal(2,f.Requests.Count(r=>r.Url==Api));
        Assert.Equal(2,f.Requests.Count(r=>r.Url==Api+"/releases/11"));
        Assert.Equal(2,f.Requests.Count(r=>r.Url==Api+"/releases/assets/101"&&r.Accept=="application/vnd.github+json"));
        Assert.Equal(2,f.Requests.Count(r=>r.Url==Api+"/git/ref/tags/"+Tag));
    }

    [Theory]
    [InlineData("release")][InlineData("asset")][InlineData("tag")][InlineData("repo")][InlineData("notes")]
    public async Task MetadataChangesAfterDownloadInvalidateAndClearStaging(string kind)
    {
        var f=new Fixture();
        f.AfterBinary=x=>
        {
            switch(kind)
            {
                case "release":x.ExactRelease["immutable"]=false;break;
                case "asset":x.ExactAsset["digest"]="sha256:"+new string('a',64);break;
                case "tag":x.Source=OtherCommit;break;
                case "repo":x.Repository["id"]=1;break;
                case "notes":x.ExactRelease["body"]="updated";break;
            }
        };
        using var client=new InteractiveUpdateClient(f);using var output=new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(()=>client.DownloadApprovedAsync(Candidate(),Running,true,output));
        Assert.Equal(0,output.Length);Assert.Equal(0,output.Position);
    }

    [Theory]
    [InlineData("http://release-assets.githubusercontent.com/github-production-release-asset/1517378011/11111111-2222-4333-8444-555555555555?x=1")]
    [InlineData("https://release-assets.githubusercontent.com.evil.example/github-production-release-asset/1517378011/11111111-2222-4333-8444-555555555555?x=1")]
    [InlineData("https://release-assets.githubusercontent.com/github-production-release-asset/999/11111111-2222-4333-8444-555555555555?x=1")]
    [InlineData("https://release-assets.githubusercontent.com/github-production-release-asset/1517378011/not-a-uuid?x=1")]
    [InlineData("https://user@release-assets.githubusercontent.com/github-production-release-asset/1517378011/11111111-2222-4333-8444-555555555555?x=1")]
    [InlineData("https://release-assets.githubusercontent.com/github-production-release-asset/1517378011/11111111-2222-4333-8444-555555555555?x=1#fragment")]
    [InlineData("https://release-assets.githubusercontent.com/github-production-release-asset/1517378011/junk/../11111111-2222-4333-8444-555555555555?x=1")]
    [InlineData("/relative")]
    public async Task UnsafeRedirectIsNeverFollowed(string redirect)
    {
        var f=new Fixture{Redirect=redirect};using var client=new InteractiveUpdateClient(f);using var output=new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(()=>client.DownloadApprovedAsync(Candidate(),Running,true,output));
        Assert.DoesNotContain(f.Requests,r=>r.Url==redirect);Assert.Equal(0,output.Length);
    }

    [Fact]
    public async Task SecondCdnRedirectIsNeverFollowed()
    {
        var f=new Fixture{Redirect=Cdn,SecondRedirect=true};using var client=new InteractiveUpdateClient(f);using var output=new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(()=>client.DownloadApprovedAsync(Candidate(),Running,true,output));
        Assert.DoesNotContain(f.Requests,r=>r.Url=="https://evil.example/");Assert.Equal(0,output.Length);
    }

    [Theory]
    [InlineData("short")][InlineData("extra")][InlineData("wrong-hash")][InlineData("content-length")][InlineData("json")][InlineData("cancel")]
    public async Task BadBytesOrCancellationNeverProduceVerifiedCandidate(string kind)
    {
        var f=new Fixture();
        switch(kind)
        {
            case "short":f.Payload=Bytes[..^1];f.ContentLengthOverride=Bytes.Length;break;
            case "extra":f.Payload=[..Bytes,0x00];f.ContentLengthOverride=Bytes.Length;break;
            case "wrong-hash":f.Payload=(byte[])Bytes.Clone();f.Payload[0]^=1;break;
            case "content-length":f.ContentLengthOverride=InteractiveUpdateClient.MaxZipBytes+1;break;
            case "json":f.ReturnJsonBinary=true;break;
            case "cancel":f.CancelBinary=true;break;
        }
        using var client=new InteractiveUpdateClient(f);using var output=new MemoryStream();
        await Assert.ThrowsAnyAsync<Exception>(()=>client.DownloadApprovedAsync(Candidate(),Running,true,output));
        Assert.Equal(0,output.Length);Assert.Equal(0,output.Position);Assert.Equal(0,f.MetadataAfterDownload);
    }

    [Fact]
    public async Task MetadataReverificationDoesNotDownloadAndDetectsChangedAsset()
    {
        var f=new Fixture();using var client=new InteractiveUpdateClient(f);
        Assert.True(await client.ReverifyAsync(Candidate(),Running));Assert.Equal(0,f.BinaryRequests);
        f.ExactAsset["state"]="new";
        Assert.False(await client.ReverifyAsync(Candidate(),Running));Assert.Equal(0,f.BinaryRequests);
    }
}
