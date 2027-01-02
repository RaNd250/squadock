// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SquadDock.Core.Updates;

/// <summary>Public release metadata only. The immutable GitHub asset digest is
/// independent of Authenticode/project signing; an explicit user download and
/// later separate installation approval are required. A record is not proof.</summary>
public sealed record InteractiveReleaseNotice(Version Version,int? BetaNumber,string Tag,long ReleaseId,long AssetId,
    string ZipName,long Size,string? Sha256,bool Immutable,Uri ReleasePage,string ReleaseNotes,string? SourceCommit)
{
    public bool CanDownload => Immutable && InteractiveUpdateClient.IsEligibleNotice(this);
}

/// <summary>Exact metadata and read-back hash from an approved download. The
/// Windows caller must retain the actual verified file and independently
/// recheck it before any separate user-approved portable payload application.</summary>
public sealed record InteractiveVerifiedDownload(InteractiveReleaseNotice Notice);

/// <summary>Separate interactive public release transport. No Authenticode
/// trust claim, project key, credential, network on declined approval, file
/// paths, payload execution, shutdown or automatic install. Existing stable
/// signed GitHubUpdate remains unchanged.</summary>
public sealed class InteractiveUpdateClient : IDisposable
{
    public const long RepositoryId=1517378011;
    public const string Repository=GitHubUpdate.Repository;
    public const long MaxZipBytes=512L*1024*1024;
    private const string ApiRoot="https://api.github.com/repos/"+Repository;
    private const string WebRoot="https://github.com/"+Repository;
    private const int MaxMetadataBytes=2*1024*1024,MaxNotes=4096,MaxAssets=1000;
    private static readonly TimeSpan MetadataTimeout=TimeSpan.FromSeconds(30),DownloadTimeout=TimeSpan.FromMinutes(10);
    private readonly HttpClient _http;
    private bool _disposed;
    public InteractiveUpdateClient():this(new HttpClientHandler
    {
        AllowAutoRedirect=false,UseCookies=false,UseDefaultCredentials=false,Credentials=null,
        PreAuthenticate=false,DefaultProxyCredentials=null,AutomaticDecompression=DecompressionMethods.None
    }){}
    internal InteractiveUpdateClient(HttpMessageHandler handler)
    {
        _http=new HttpClient(handler){Timeout=Timeout.InfiniteTimeSpan};
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Squadock-Interactive-Update/1.0");
    }
    private static Uri RepoUri()=>new(ApiRoot);
    private static Uri ListUri()=>new(ApiRoot+"/releases?per_page=30");
    private static Uri ReleaseUri(long id)=>new(ApiRoot+"/releases/"+id.ToString(CultureInfo.InvariantCulture));
    private static Uri AssetUri(long id)=>new(ApiRoot+"/releases/assets/"+id.ToString(CultureInfo.InvariantCulture));
    private static Uri PageUri(string tag)=>new(WebRoot+"/releases/tag/"+tag);
    private static Uri BrowserAssetUri(string tag,string name)=>new(WebRoot+"/releases/download/"+tag+"/"+name);
    private static bool IsDigest(string? hash)=>hash is {Length:64}&&hash.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f')&&hash.Any(c=>c!='0');
    private static bool CanonicalTag(string value,bool prerelease,out Version? version,out int? beta)
    {
        version=null;beta=null;
        if(value.Length is <3 or >64)return false;
        var match=Regex.Match(value,@"\Av([0-9]{4}\.[0-9]{1,2}\.[0-9]{1,3}\.0)(?:-beta\.([1-9][0-9]{0,5}))?\z",RegexOptions.CultureInvariant);
        if(!match.Success||prerelease!=match.Groups[2].Success)return false;
        try{version=GitHubUpdate.ParseVersion(match.Groups[1].Value);}
        catch(InvalidDataException){return false;}
        if(prerelease)beta=int.Parse(match.Groups[2].Value,CultureInfo.InvariantCulture);
        return true;
    }
    private static string CanonicalZip(Version version,bool prerelease)=>$"Squadock-{version}-Windows-x64{(prerelease?"-UNSIGNED-BETA":"")}.zip";
    private static bool IsCommit(string? value)=>value is {Length:40}&&value.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f')&&value.Any(c=>c!='0');
    internal static bool IsEligibleNotice(InteractiveReleaseNotice? notice)=>IsEligibleMetadata(notice)&&IsCommit(notice!.SourceCommit);
    private static bool IsEligibleMetadata(InteractiveReleaseNotice? notice)
    {
        if(notice is null||notice.Version is null||notice.Tag is null||notice.ReleaseId<=0||notice.AssetId<=0||
            notice.Size is <1 or >MaxZipBytes||!IsDigest(notice.Sha256)||!AreCanonicalReviewNotes(notice.ReleaseNotes)||notice.ReleasePage is null)return false;
        return CanonicalTag(notice.Tag,notice.BetaNumber.HasValue,out var version,out var beta)&&version==notice.Version&&beta==notice.BetaNumber&&
            notice.ZipName==CanonicalZip(notice.Version,notice.BetaNumber.HasValue)&&notice.ReleasePage.OriginalString==PageUri(notice.Tag).OriginalString;
    }

    /// <summary>Read-only notice for the newest canonical Windows release,
    /// strictly newer than the running numeric version. Missing immutability or
    /// absent SHA-256 digest remains a view-only release notice, never fallback
    /// to an older downloadable release. No ZIP bytes are requested.</summary>
    public async Task<InteractiveReleaseNotice?> ProbeAsync(string runningVersion,CancellationToken ct=default)
    {
        ObjectDisposedException.ThrowIf(_disposed,this);
        Version current=GitHubUpdate.ParseVersion(runningVersion);
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(ct);lifetime.CancelAfter(MetadataTimeout);
        var token=lifetime.Token;token.ThrowIfCancellationRequested();
        await RequireRepositoryAsync(token).ConfigureAwait(false);
        using var doc=await FetchJsonAsync(ListUri(),token).ConfigureAwait(false);
        if(doc.RootElement.ValueKind!=JsonValueKind.Array||doc.RootElement.GetArrayLength()>30)throw new InvalidDataException("Invalid bounded public release listing.");
        var ids=new HashSet<long>();var tags=new HashSet<string>(StringComparer.Ordinal);var assetIds=new HashSet<long>();
        InteractiveReleaseNotice? best=null;
        foreach(var release in doc.RootElement.EnumerateArray())
        {
            long id=Positive(release,"id");string tag=Text(release,"tag_name",128);
            if(!ids.Add(id)||!tags.Add(tag))throw new InvalidDataException("Duplicate public release identity.");
            var notice=ParseRelease(release,assetIds);
            if(notice is null||notice.Version<=current)continue;
            if(best is null||notice.Version>best.Version||notice.Version==best.Version&&
                (notice.BetaNumber??int.MaxValue)>(best.BetaNumber??int.MaxValue))best=notice;
        }
        // Eligible candidate must also match exact ID-specific release and
        // asset metadata before displaying a download button. No binary request.
        if(best is {Immutable:true}&&IsEligibleMetadata(best))
        {
            // Immutable tag must independently resolve to a full commit.
            // A missing tag remains view-only, never an older release fallback.
            string source;
            try{source=await ResolveTagCommitAsync(best.Tag,token).ConfigureAwait(false);}
            catch(HttpRequestException ex) when(ex.StatusCode==HttpStatusCode.NotFound){return best;}
            best=best with {SourceCommit=source};
            await RequireExactReleaseAndAssetAsync(best,token).ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();return best;
    }

    public async Task<InteractiveVerifiedDownload> DownloadApprovedAsync(InteractiveReleaseNotice notice,string runningVersion,
        bool explicitApproval,Stream exclusiveDestination,CancellationToken ct=default)
    {
        ObjectDisposedException.ThrowIf(_disposed,this);
        // No request of any kind on missing approval, view-only or stale input.
        if(!explicitApproval||notice?.CanDownload!=true||notice.Version<=GitHubUpdate.ParseVersion(runningVersion))
            throw new InvalidOperationException("Explicit approval of an eligible newer immutable release is required.");
        if(exclusiveDestination is null||!exclusiveDestination.CanRead||!exclusiveDestination.CanWrite||!exclusiveDestination.CanSeek||
            exclusiveDestination.Position!=0||exclusiveDestination.Length!=0)
            throw new InvalidOperationException("Fresh, exclusively owned staging stream required.");
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(ct);lifetime.CancelAfter(DownloadTimeout);
        var token=lifetime.Token;token.ThrowIfCancellationRequested();
        try
        {
            await RequireFreshAsync(notice,token).ConfigureAwait(false);
            using(var response=await OpenAssetAsync(notice.AssetId,token).ConfigureAwait(false))
            {
                RequireBinary(response,notice.Size);
                await using var source=await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[] buffer=new byte[65536];long remaining=notice.Size;
                while(remaining>0)
                {
                    int read=await source.ReadAsync(buffer.AsMemory(0,(int)Math.Min(remaining,buffer.Length)),token).ConfigureAwait(false);
                    if(read<=0)throw new InvalidDataException("Incomplete immutable release asset.");
                    hash.AppendData(buffer.AsSpan(0,read));
                    await exclusiveDestination.WriteAsync(buffer.AsMemory(0,read),token).ConfigureAwait(false);
                    remaining-=read;
                }
                if(await source.ReadAsync(buffer.AsMemory(0,1),token).ConfigureAwait(false)!=0)
                    throw new InvalidDataException("Release asset exceeds approved size.");
                if(!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(notice.Sha256!),hash.GetHashAndReset()))
                    throw new CryptographicException("GitHub release asset SHA-256 differs.");
            }
            await exclusiveDestination.FlushAsync(token).ConfigureAwait(false);
            // After the complete bytes, independently reread pinned repo,
            // exact release and exact asset metadata. No stale mutable asset.
            await RequireFreshAsync(notice,token).ConfigureAwait(false);
            if(exclusiveDestination.Length!=notice.Size)throw new InvalidDataException("Staged ZIP length differs.");
            exclusiveDestination.Position=0;
            byte[] actual=await SHA256.HashDataAsync(exclusiveDestination,token).ConfigureAwait(false);
            if(exclusiveDestination.Length!=notice.Size||
                !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(notice.Sha256!),actual))
                throw new CryptographicException("Staged ZIP readback SHA-256 differs.");
            token.ThrowIfCancellationRequested();exclusiveDestination.Position=0;return new(notice);
        }
        catch
        {
            // Caller must abandon the incomplete/unverified lease; never expose
            // candidate on failure, even if its own stream fails to truncate.
            try{exclusiveDestination.SetLength(0);exclusiveDestination.Position=0;}catch(Exception){}
            throw;
        }
    }

    /// <summary>Again require exact immutable release metadata immediately
    /// before separate user-approved installation. No asset content request.</summary>
    public async Task<bool> ReverifyAsync(InteractiveReleaseNotice notice,string runningVersion,CancellationToken ct=default)
    {
        ObjectDisposedException.ThrowIf(_disposed,this);
        if(notice?.CanDownload!=true||notice.Version<=GitHubUpdate.ParseVersion(runningVersion))return false;
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(ct);lifetime.CancelAfter(MetadataTimeout);
        try{await RequireFreshAsync(notice,lifetime.Token).ConfigureAwait(false);lifetime.Token.ThrowIfCancellationRequested();return true;}
        catch(OperationCanceledException){throw;}
        catch(Exception){return false;}
    }
    private async Task RequireFreshAsync(InteractiveReleaseNotice notice,CancellationToken token)
    {
        await RequireRepositoryAsync(token).ConfigureAwait(false);
        await RequireExactReleaseAndAssetAsync(notice,token).ConfigureAwait(false);
    }
    private async Task RequireRepositoryAsync(CancellationToken token)
    {
        using var doc=await FetchJsonAsync(RepoUri(),token).ConfigureAwait(false);
        var repo=doc.RootElement;
        if(Positive(repo,"id")!=RepositoryId||Text(repo,"full_name",256)!=Repository||
            Boolean(repo,"private")||Text(repo,"visibility",32)!="public"||Text(repo,"url",256)!=ApiRoot||
            Text(repo,"html_url",256)!=WebRoot)
            throw new InvalidDataException("Pinned canonical public repository identity differs.");
    }
    private async Task RequireExactReleaseAndAssetAsync(InteractiveReleaseNotice notice,CancellationToken token)
    {
        if(!notice.CanDownload)throw new InvalidOperationException("No eligible immutable release.");
        using(var doc=await FetchJsonAsync(ReleaseUri(notice.ReleaseId),token).ConfigureAwait(false))
        {
            var current=ParseRelease(doc.RootElement,new HashSet<long>());
            if(current is null||!current.Immutable||current with {SourceCommit=notice.SourceCommit}!=notice)
                throw new InvalidDataException("Exact approved immutable release metadata changed.");
        }
        using(var doc=await FetchJsonAsync(AssetUri(notice.AssetId),token).ConfigureAwait(false))
        {
            var current=ParseZip(doc.RootElement,notice.Tag,notice.Version,notice.BetaNumber.HasValue);
            if(current.Id!=notice.AssetId||current.Name!=notice.ZipName||current.Size!=notice.Size||current.Sha256!=notice.Sha256)
                throw new InvalidDataException("Exact approved asset metadata changed.");
        }
        if(await ResolveTagCommitAsync(notice.Tag,token).ConfigureAwait(false)!=notice.SourceCommit)
            throw new InvalidDataException("Exact immutable release source commit changed.");
    }

    private async Task<string> ResolveTagCommitAsync(string tag,CancellationToken token)
    {
        string refEndpoint=ApiRoot+"/git/ref/tags/"+tag;
        string type,sha;
        using(var doc=await FetchJsonAsync(new Uri(refEndpoint),token).ConfigureAwait(false))
        {
            var root=doc.RootElement;
            if(Text(root,"ref",128)!="refs/tags/"+tag||Text(root,"url",512)!=ApiRoot+"/git/refs/tags/"+tag)
                throw new InvalidDataException("Exact immutable release tag reference differs.");
            (type,sha)=GitObject(root);
        }
        var seen=new HashSet<string>(StringComparer.Ordinal);
        for(int depth=0;type=="tag";depth++)
        {
            if(depth>=3||!seen.Add(sha))throw new InvalidDataException("Invalid annotated release tag chain.");
            using var doc=await FetchJsonAsync(new Uri(ApiRoot+"/git/tags/"+sha),token).ConfigureAwait(false);
            var root=doc.RootElement;
            if(Text(root,"sha",40)!=sha||Text(root,"url",512)!=ApiRoot+"/git/tags/"+sha||
                depth==0&&Text(root,"tag",128)!=tag)
                throw new InvalidDataException("Exact annotated release tag differs.");
            (type,sha)=GitObject(root);
        }
        if(type!="commit"||!IsCommit(sha))throw new InvalidDataException("Immutable release tag does not identify a commit.");
        using(var doc=await FetchJsonAsync(new Uri(ApiRoot+"/git/commits/"+sha),token).ConfigureAwait(false))
        {
            var root=doc.RootElement;
            if(Text(root,"sha",40)!=sha||Text(root,"url",512)!=ApiRoot+"/git/commits/"+sha)
                throw new InvalidDataException("Exact release source commit differs.");
        }
        return sha;
    }
    private static (string Type,string Sha) GitObject(JsonElement parent)
    {
        if(!parent.TryGetProperty("object",out var value)||value.ValueKind!=JsonValueKind.Object)
            throw new InvalidDataException("Missing release tag object.");
        string type=Text(value,"type",16),sha=Text(value,"sha",40);
        if(type is not ("tag" or "commit")||!IsCommit(sha)||
            Text(value,"url",512)!=ApiRoot+"/git/"+(type=="tag"?"tags/":"commits/")+sha)
            throw new InvalidDataException("Invalid release tag object identity.");
        return(type,sha);
    }

    private static InteractiveReleaseNotice? ParseRelease(JsonElement release,HashSet<long> allAssetIds)
    {
        long id=Positive(release,"id");
        if(Boolean(release,"draft"))return null;
        bool prerelease=Boolean(release,"prerelease");
        string tag=Text(release,"tag_name",128);
        if(!CanonicalTag(tag,prerelease,out var version,out var beta))return null;
        if(Text(release,"url",512)!=ReleaseUri(id).OriginalString||
            Text(release,"assets_url",512)!=ReleaseUri(id).OriginalString+"/assets"||
            Text(release,"html_url",512)!=PageUri(tag).OriginalString)
            throw new InvalidDataException("Release endpoint/tag identity differs.");
        bool immutable=false;
        if(release.TryGetProperty("immutable",out var locked))
        {
            if(locked.ValueKind is not (JsonValueKind.True or JsonValueKind.False))throw new InvalidDataException("Invalid immutable release state.");
            immutable=locked.GetBoolean();
        }
        if(!release.TryGetProperty("assets",out var assets)||assets.ValueKind!=JsonValueKind.Array||assets.GetArrayLength()>MaxAssets)
            throw new InvalidDataException("Invalid bounded release assets.");
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        (long Id,string Name,long Size,string? Sha256)? zip=null;
        string expectedName=CanonicalZip(version!,prerelease);
        foreach(var asset in assets.EnumerateArray())
        {
            string name=Text(asset,"name",256);long assetId=Positive(asset,"id");
            if(!names.Add(name)||!allAssetIds.Add(assetId))throw new InvalidDataException("Duplicate release asset identity.");
            if(name==expectedName)zip=ParseZip(asset,tag,version!,prerelease);
            else if(string.Equals(name,expectedName,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Noncanonical portable ZIP filename alias.");
        }
        if(zip is not {} a)return null;
        string notes="";
        if(release.TryGetProperty("body",out var body)&&body.ValueKind!=JsonValueKind.Null)
        {
            if(body.ValueKind!=JsonValueKind.String)throw new InvalidDataException("Invalid release notes.");
            notes=PlainNotes(body.GetString()??"");
        }
        return new(version!,beta,tag,id,a.Id,a.Name,a.Size,a.Sha256,immutable,PageUri(tag),notes,null);
    }
    private static (long Id,string Name,long Size,string? Sha256) ParseZip(JsonElement asset,string tag,Version version,bool prerelease)
    {
        long id=Positive(asset,"id"),size=Positive(asset,"size");
        string name=Text(asset,"name",256);
        if(name!=CanonicalZip(version,prerelease)||size>MaxZipBytes||
            Text(asset,"state",32)!="uploaded"||Text(asset,"url",512)!=AssetUri(id).OriginalString||
            Text(asset,"browser_download_url",512)!=BrowserAssetUri(tag,name).OriginalString)
            throw new InvalidDataException("Canonical Windows portable ZIP metadata differs.");
        string? sha=null;
        if(asset.TryGetProperty("digest",out var digest)&&digest.ValueKind!=JsonValueKind.Null)
        {
            if(digest.ValueKind!=JsonValueKind.String)throw new InvalidDataException("Invalid asset digest.");
            string? value=digest.GetString();
            if(value is null||!value.StartsWith("sha256:",StringComparison.Ordinal)||!IsDigest(value[7..]))
                throw new InvalidDataException("Invalid SHA-256 asset digest.");
            sha=value[7..];
        }
        return(id,name,size,sha);
    }
    internal static bool AreCanonicalReviewNotes(string? notes)=>notes is not null&&notes.Length<=MaxNotes&&PlainNotes(notes)==notes;
    private static string PlainNotes(string raw)
    {
        var result=new StringBuilder(Math.Min(raw.Length,MaxNotes));
        foreach(Rune rune in raw.Replace("\r\n","\n",StringComparison.Ordinal).Replace('\r','\n').EnumerateRunes())
        {
            if(rune.Value is not ('\n' or '\t')&&Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format)continue;
            if(result.Length+rune.Utf16SequenceLength>MaxNotes)break;
            result.Append(rune.ToString());
        }
        return result.ToString();
    }

    private async Task<JsonDocument> FetchJsonAsync(Uri uri,CancellationToken token)
    {
        using var request=CreateRequest(uri,json:true);
        using var response=await _http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,token).ConfigureAwait(false);
        RequireExactResponse(response,uri);
        if(response.StatusCode!=HttpStatusCode.OK)throw new HttpRequestException("GitHub metadata unavailable.",null,response.StatusCode);
        if(response.Content.Headers.ContentEncoding.Count!=0||
            response.Content.Headers.ContentLength is long length&&(length<1||length>MaxMetadataBytes))
            throw new InvalidDataException("GitHub metadata size/encoding invalid.");
        await using var input=await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var memory=new MemoryStream();byte[] buffer=new byte[65536];
        while(true)
        {
            int read=await input.ReadAsync(buffer,token).ConfigureAwait(false);if(read==0)break;
            if(memory.Length+read>MaxMetadataBytes)throw new InvalidDataException("GitHub metadata exceeds bounds.");
            await memory.WriteAsync(buffer.AsMemory(0,read),token).ConfigureAwait(false);
        }
        if(response.Content.Headers.ContentLength is long expected&&memory.Length!=expected)
            throw new InvalidDataException("Incomplete GitHub metadata.");
        var doc=JsonDocument.Parse(memory.ToArray(),new JsonDocumentOptions{MaxDepth=32});
        try{RejectDuplicates(doc.RootElement);return doc;}catch{doc.Dispose();throw;}
    }
    private static HttpRequestMessage CreateRequest(Uri uri,bool json)
    {
        var request=new HttpRequestMessage(HttpMethod.Get,uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(json?"application/vnd.github+json":"application/octet-stream"));
        request.Headers.CacheControl=new CacheControlHeaderValue{NoCache=true,NoStore=true};
        if(uri.Host=="api.github.com")request.Headers.Add("X-GitHub-Api-Version","2022-11-28");
        return request;
    }
    private async Task<HttpResponseMessage> OpenAssetAsync(long id,CancellationToken token)
    {
        Uri api=AssetUri(id);
        using var request=CreateRequest(api,json:false);
        var response=await _http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,token).ConfigureAwait(false);
        try
        {
            RequireExactResponse(response,api);
            if(response.StatusCode==HttpStatusCode.OK)return response;
            if(response.StatusCode!=HttpStatusCode.Found||!AllowedCdn(response.Headers.Location))
                throw new InvalidDataException("Unexpected release asset redirect.");
            Uri cdn=response.Headers.Location!;
            response.Dispose();
            using var redirected=CreateRequest(cdn,json:false);
            response=await _http.SendAsync(redirected,HttpCompletionOption.ResponseHeadersRead,token).ConfigureAwait(false);
            RequireExactResponse(response,cdn);
            // Only a single vetted API->GitHub CDN hop; never follow another.
            if(response.StatusCode!=HttpStatusCode.OK)throw new InvalidDataException("Unexpected CDN release response.");
            return response;
        }
        catch{response.Dispose();throw;}
    }
    internal static bool AllowedCdn(Uri? uri)
    {
        if(uri is null||!uri.IsAbsoluteUri||uri.Scheme!="https"||!uri.IsDefaultPort||uri.UserInfo.Length!=0||
            uri.Fragment.Length!=0||uri.AbsoluteUri.Length>8192||uri.Host is not ("release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
            return false;
        // Exact repository-scoped GitHub production release asset path with
        // canonical UUID component. Arbitrary CDN paths are not accepted.
        string prefix=uri.Host=="release-assets.githubusercontent.com"?"/github-production-release-asset/":"/github-production-release-asset-2e65be/";
        string path=uri.AbsolutePath;
        string expected=prefix+RepositoryId.ToString(CultureInfo.InvariantCulture)+"/";
        if(!path.StartsWith(expected,StringComparison.Ordinal)||!uri.OriginalString.StartsWith("https://"+uri.Host+path+"?",StringComparison.Ordinal))return false;
        string suffix=path[expected.Length..];
        return Guid.TryParseExact(suffix,"D",out var uuid)&&uuid!=Guid.Empty&&
            suffix.Equals(uuid.ToString("D"),StringComparison.OrdinalIgnoreCase)&&uri.Query.Length>1;
    }
    private static void RequireExactResponse(HttpResponseMessage response,Uri expected)
    {
        if(response.RequestMessage?.RequestUri?.OriginalString!=expected.OriginalString||expected.Scheme!="https"||
            !expected.IsDefaultPort||expected.UserInfo.Length!=0||expected.Fragment.Length!=0)
            throw new InvalidDataException("Unexpected HTTP response origin.");
    }
    private static void RequireBinary(HttpResponseMessage response,long size)
    {
        string? type=response.Content.Headers.ContentType?.MediaType;
        if(response.Content.Headers.ContentEncoding.Count!=0||
            response.Content.Headers.ContentLength is long length&&length!=size||
            type is not null&&(type.StartsWith("text/",StringComparison.OrdinalIgnoreCase)||type.Contains("json",StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Unexpected release binary response.");
    }
    private static void RejectDuplicates(JsonElement element)
    {
        if(element.ValueKind==JsonValueKind.Object)
        {
            var names=new HashSet<string>(StringComparer.Ordinal);
            foreach(var item in element.EnumerateObject())
            {if(!names.Add(item.Name))throw new InvalidDataException("Duplicate JSON metadata field.");RejectDuplicates(item.Value);}
        }
        else if(element.ValueKind==JsonValueKind.Array)
            foreach(var item in element.EnumerateArray())RejectDuplicates(item);
    }
    private static string Text(JsonElement element,string name,int max)
    {
        if(element.ValueKind!=JsonValueKind.Object||!element.TryGetProperty(name,out var value)||value.ValueKind!=JsonValueKind.String||
            value.GetString() is not string text||text.Length<1||text.Length>max)
            throw new InvalidDataException("Required GitHub metadata text unavailable.");
        return text;
    }
    private static long Positive(JsonElement element,string name)
    {
        if(element.ValueKind!=JsonValueKind.Object||!element.TryGetProperty(name,out var value)||value.ValueKind!=JsonValueKind.Number||
            !value.TryGetInt64(out long id)||id<=0)throw new InvalidDataException("Invalid GitHub metadata integer.");
        return id;
    }
    private static bool Boolean(JsonElement element,string name)
    {
        if(element.ValueKind!=JsonValueKind.Object||!element.TryGetProperty(name,out var value)||value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("Invalid GitHub metadata state.");
        return value.GetBoolean();
    }
    public void Dispose(){if(_disposed)return;_disposed=true;_http.Dispose();}
}
