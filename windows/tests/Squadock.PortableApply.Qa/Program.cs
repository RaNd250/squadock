// SPDX-License-Identifier: AGPL-3.0-or-later
// Disposable CI fixture: no production release identity, PSN, real network or installer.
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using SquadDock.Core.Updates;
using SquadDock.Windows.Desktop;
internal static class Program
{
    const string Api="https://api.github.com/repos/RaNd250/squadock",Web="https://github.com/RaNd250/squadock",Before="2099.1.0.0",A="2099.1.1.0",B="2099.1.2.0";
    static string Digest(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    static void Require(bool good,string message){if(!good)throw new InvalidOperationException(message);}
    static string Root()=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"SquadockPortable");
    static string App()=>Path.Combine(Root(),"App",PortablePayloadArchive.ExecutableName);
    static string Maintenance()=>Path.Combine(Root(),PortableFixedApplyStore.MaintenanceName,PortableFixedApplyStore.MaintenanceExe);
    static PortableApplyJournal Journal()=>PortableApplyJournalCodec.Decode(File.ReadAllBytes(Path.Combine(Root(),PortableFixedApplyStore.JournalName)));
    static PortableStartupAnchor Anchor()=>PortableStartupAnchorCodec.Decode(File.ReadAllBytes(Path.Combine(Root(),PortableFixedApplyStore.AnchorName)));
    static byte[] Package(string image,string version,string commit)
    {
        // Match actual production package layout: small x64 native apphost
        // plus complete self-contained runtime closure, not giant single-file
        // PE. Every emitted file is included; strict parser limits unchanged.
        string root=Path.GetDirectoryName(Path.GetFullPath(image))!;
        var members=new SortedDictionary<string,byte[]>(StringComparer.Ordinal);
        var aliases=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(string directory in Directory.EnumerateDirectories(root,"*",SearchOption.AllDirectories))
            Require((File.GetAttributes(directory)&FileAttributes.ReparsePoint)==0,"Fixture publish contains reparse directory.");
        foreach(string path in Directory.EnumerateFiles(root,"*",SearchOption.AllDirectories))
        {
            Require((File.GetAttributes(path)&FileAttributes.ReparsePoint)==0,"Fixture publish contains reparse file.");
            string name=Path.GetRelativePath(root,path).Replace(Path.DirectorySeparatorChar,'/');
            Require(aliases.Add(name),"Case-aliased published fixture path.");
            members.Add(name,File.ReadAllBytes(path));
        }
        Require(members.ContainsKey(PortablePayloadArchive.ExecutableName),"Native apphost missing.");
        foreach(string metadata in new[]{PortablePayloadArchive.BuildInfoName,PortablePayloadArchive.InventoryName,"Assets/inert-marker.txt"})
            Require(aliases.Add(metadata),"Fixture metadata would overwrite a published file.");
        members.Add(PortablePayloadArchive.BuildInfoName,Encoding.UTF8.GetBytes("SQUADOCK QA ONLY - NOT FOR DISTRIBUTION\nVersion: "+version+"\nCommit: "+commit+"\n"));
        members.Add("Assets/inert-marker.txt",Encoding.UTF8.GetBytes("Inert QA "+version+"\n"));
        members[PortablePayloadArchive.InventoryName]=Encoding.UTF8.GetBytes(string.Concat(members.OrderBy(x=>x.Key,StringComparer.Ordinal).Select(x=>Digest(x.Value)+"  "+x.Key+"\n")));
        using var output=new MemoryStream();
        using(var z=new ZipArchive(output,ZipArchiveMode.Create,true))
            foreach(var (name,content) in members)
            {var item=z.CreateEntry(name,CompressionLevel.NoCompression);item.LastWriteTime=new DateTimeOffset(2000,1,1,0,0,0,TimeSpan.Zero);using var entry=item.Open();entry.Write(content);}
        return output.ToArray();
    }
    sealed class Fixture:HttpMessageHandler
    {
        readonly byte[] payload;readonly string tag,zip,commit,digest;readonly int release,asset;
        internal int BinaryRequests;
        internal Fixture(string bundle,bool baseline)
        {
            string v=baseline?A:B;int beta=baseline?1:2;tag="v"+v+"-beta."+beta;zip="Squadock-"+v+"-Windows-x64-UNSIGNED-BETA.zip";
            commit=new string(baseline?'1':'2',40);release=baseline?11:12;asset=baseline?101:102;
            payload=Package(Path.Combine(bundle,baseline?"A":"B","Squadock.Windows.exe"),v,commit);digest=Digest(payload);
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();Require(req.Headers.Authorization is null&&!req.Headers.Contains("Cookie"),"Unexpected credential.");
            HttpResponseMessage Reply(HttpContent content)=>new(HttpStatusCode.OK){Content=content,RequestMessage=req};
            HttpResponseMessage Json(JsonNode node)=>Reply(new StringContent(node.ToJsonString(),Encoding.UTF8,"application/json"));
            JsonObject Asset()=>new(){{"id",asset},{"name",zip},{"size",payload.Length},{"state","uploaded"},{"url",Api+"/releases/assets/"+asset},{"browser_download_url",Web+"/releases/download/"+tag+"/"+zip},{"digest","sha256:"+digest}};
            JsonObject Release()=>new(){{"id",release},{"draft",false},{"prerelease",true},{"immutable",true},{"tag_name",tag},{"url",Api+"/releases/"+release},{"assets_url",Api+"/releases/"+release+"/assets"},{"html_url",Web+"/releases/tag/"+tag},{"body","Synthetic offline fixed-root fixture only"},{"assets",new JsonArray(Asset())}};
            JsonObject GitObject()=>new(){{"type","commit"},{"sha",commit},{"url",Api+"/git/commits/"+commit}};
            string url=req.RequestUri!.OriginalString;
            if(url==Api+"/releases/assets/"+asset&&req.Headers.Accept.ToString()=="application/octet-stream")
            {BinaryRequests++;var content=new ByteArrayContent(payload);content.Headers.ContentType=new MediaTypeHeaderValue("application/octet-stream");return Task.FromResult(Reply(content));}
            if(url==Api)return Task.FromResult(Json(new JsonObject{{"id",InteractiveUpdateClient.RepositoryId},{"full_name",GitHubUpdate.Repository},{"private",false},{"visibility","public"},{"url",Api},{"html_url",Web}}));
            if(url==Api+"/releases?per_page=30")return Task.FromResult(Json(new JsonArray(Release())));
            if(url==Api+"/releases/"+release)return Task.FromResult(Json(Release()));
            if(url==Api+"/releases/assets/"+asset)return Task.FromResult(Json(Asset()));
            if(url==Api+"/git/ref/tags/"+tag)return Task.FromResult(Json(new JsonObject{{"ref","refs/tags/"+tag},{"url",Api+"/git/refs/tags/"+tag},{"object",GitObject()}}));
            if(url==Api+"/git/commits/"+commit)return Task.FromResult(Json(new JsonObject{{"sha",commit},{"url",Api+"/git/commits/"+commit}}));
            throw new InvalidOperationException("Unexpected synthetic endpoint.");
        }
    }
    static InteractiveUpdateClient Client(Fixture fixture)=>(InteractiveUpdateClient)typeof(InteractiveUpdateClient).GetConstructor(BindingFlags.NonPublic|BindingFlags.Instance,null,[typeof(HttpMessageHandler)],null)!.Invoke([fixture]);
#if QA_AUTHENTICATED_HANDOFF
    // Only the disposable qualification assembly contains this source bridge.
    // The independently prepared CI bundle is fixed ProgramData + canonical
    // random fixture suffix, read-only to the real standard-user token.
    static string Marker()=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"SquadockPortable-QA-Handoff-source.txt");
    internal static string HandoffBundle()
    {
        Require(PortableNativeStorage.VerifiedNormalInteractiveToken(),"Actual standard-user fixture required.");
        using var owner=WindowsIdentity.GetCurrent();
        var lines=File.ReadAllLines(Marker());
        Require(lines.Length==2&&owner.User?.Value==lines[0],"Fixture marker owner differs.");
        string bundle=lines[1],parent=Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        string name=Path.GetFileName(bundle);
        Require(Path.IsPathFullyQualified(bundle)&&Path.GetFullPath(bundle)==bundle&&Path.GetDirectoryName(bundle)==parent&&
            name.StartsWith("Squadock-Apply-QA-",StringComparison.Ordinal)&&Guid.TryParseExact(name["Squadock-Apply-QA-".Length..],"N",out _)&&Directory.Exists(bundle),"Fixture mock source path differs.");
        return bundle;
    }
    internal static InteractiveUpdateClient CreateHandoffClient()=>Client(new Fixture(HandoffBundle(),false));
    internal static bool HandoffGate()
    {
        try
        {
            _=HandoffBundle();
            string image=Environment.ProcessPath??"";
            return string.Equals(image,App(),StringComparison.OrdinalIgnoreCase)||string.Equals(image,Maintenance(),StringComparison.OrdinalIgnoreCase);
        }
        catch(Exception){return false;}
    }
    static async Task WaitTerminalHandoff()
    {
        var deadline=DateTime.UtcNow.AddMinutes(6);
        while(DateTime.UtcNow<deadline)
        {
            try
            {
                var j=Journal();var a=Anchor();
                if(j.Terminal&&a.Phase!=PortableStartupPhase.Pending)
                {
                    bool running=false;
                    foreach(var proc in Process.GetProcessesByName("Squadock.PortableMaintenance"))
                    {
                        using(proc)
                        {
                            if(!proc.HasExited)
                            {
                                string? image=proc.MainModule?.FileName;
                                if(image is null||string.Equals(image,Maintenance(),StringComparison.OrdinalIgnoreCase))running=true;
                            }
                        }
                    }
                    if(!running)return;
                }
            }
            catch(IOException){} // atomic journal replacement in progress
            await Task.Delay(250);
        }
        throw new TimeoutException("Authenticated maintenance did not produce confirmed terminal journal/anchor and exit; leave disposable state untouched.");
    }
#endif
    static async Task<int> Child(string exe,params string[] args)
    {
        var psi=new ProcessStartInfo(exe){UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(exe)!,RedirectStandardOutput=true,RedirectStandardError=true};
        foreach(string arg in args)psi.ArgumentList.Add(arg);
        using var process=Process.Start(psi)??throw new InvalidOperationException("QA child failed to launch.");
        Task<string> stdout=process.StandardOutput.ReadToEndAsync(),stderr=process.StandardError.ReadToEndAsync();
        using var ct=new CancellationTokenSource(TimeSpan.FromMinutes(5));await process.WaitForExitAsync(ct.Token);Console.Write(await stdout);Console.Error.Write(await stderr);
        return process.ExitCode; // no force-close on uncertainty
    }
    static async Task<int> Main(string[] args)
    {
        try
        {
#if QA_APP_A || QA_APP_B
            if(args.SequenceEqual(["--self-test"]))return 0;
            if(args.SequenceEqual(["--self-test-native"]))
#if QA_HEALTH_FAILURE
                return 23;
#else
                return 0;
#endif
            if(args.SequenceEqual(["--qa-startup-check"]))return PortableQualificationPreparation.MayStartFixedPortable()?0:13;
#if QA_APP_A
            #if QA_AUTHENTICATED_HANDOFF
            if(args.SequenceEqual(["--qa-handoff"]))
            {
                Require(PortableInteractiveHandoff.MayOfferApply(),"Actual authenticated handoff gate not offered.");
                using var client=CreateHandoffClient();var notice=(await client.ProbeAsync(A))!;
                Require(notice.CanDownload&&!string.IsNullOrEmpty(notice.ReleaseNotes),"Exact nonempty approved release notes required.");
                using var stage=await PortableUpdateStaging.StageAsync(client,notice,A,true);
                Require(!await PortableInteractiveHandoff.PrepareAndLaunchAsync(client,stage,false,()=>true),"Handoff without second approval accepted.");
                Require(await PortableInteractiveHandoff.PrepareAndLaunchAsync(client,stage,true,()=>true),"Actual authenticated pipe handshake not accepted.");
                var journal=Journal();
                Require(journal.Phase==PortableApplyPhase.Prepared&&journal.ReviewedReleaseNotes==notice.ReleaseNotes&&Anchor().Phase==PortableStartupPhase.Pending&&!PortableQualificationPreparation.MayStartFixedPortable(),"Durable reviewed pending state differs.");
                Console.WriteLine("Authenticated same-user pipe accepted; actual A exits voluntarily.");return 0;
            }
#else
            if(args.Length==2&&args[0]=="--qa-prepare")
            {
                Require(PortableQualificationPreparation.MayStartFixedPortable(),"Exact initial app startup blocked.");
                var fixture=new Fixture(args[1],false);using var client=Client(fixture);var notice=(await client.ProbeAsync(A))!;
                Require(notice.CanDownload,"B metadata not eligible.");using var stage=await PortableUpdateStaging.StageAsync(client,notice,A,true);
                var journal=await PortableQualificationPreparation.PrepareReviewedAsync(client,stage,true);
                Require(journal.Phase==PortableApplyPhase.Prepared&&!PortableQualificationPreparation.MayStartFixedPortable(),"Pending startup gate not closed.");
                Console.WriteLine("Prepared exact B; app A exits voluntarily.");return 0;
            }
#endif
#endif
            return 2;
#elif QA_MAINTENANCE
#if QA_AUTHENTICATED_HANDOFF
            return await PortableInteractiveHandoff.RunMaintenanceAsync(args,PortableOfflineHealth.ProbeAsync);
#else
            if(args.Length!=2||args[0]!="--qa-apply")return 2;
            var reviewed=Journal();Require(reviewed.Phase==PortableApplyPhase.Prepared,"Expected durable Prepared transaction.");
            var target=new Fixture(args[1],false);using var transport=Client(target);var approved=(await transport.ProbeAsync(A))!;
            var result=await PortableFixedApplyStore.ApplyReviewedAsync(transport,approved,reviewed,true,PortableOfflineHealth.ProbeAsync);
            Require(target.BinaryRequests==0,"Maintenance unexpectedly downloaded another ZIP.");Console.WriteLine("Actual native fixed apply result: "+result+"; offline health phase="+PortableHealthProcess.LastDiagnostic);
            return result switch{PortableApplyResult.Completed=>0,PortableApplyResult.RolledBack=>10,_=>20};
#endif
#else
            if(args.Length!=4||args[0]!="--qa-scenario"||args[2] is not ("success" or "rollback"))return 2;
            using var user=WindowsIdentity.GetCurrent();
            if(!PortableNativeStorage.VerifiedNormalInteractiveToken()||user.IsSystem||user.User?.Value!=args[3])
            {Console.Error.WriteLine("BLOCKED: no genuine normal interactive user.");return 77;}
            string bundle=Path.GetFullPath(args[1]);
#if QA_AUTHENTICATED_HANDOFF
            using(var fs=new FileStream(Marker(),FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {using var writer=new StreamWriter(fs,new UTF8Encoding(false));writer.WriteLine(user.User!.Value);writer.WriteLine(bundle);}
            Require(HandoffBundle()==bundle,"Independent fixture input marker differs.");
#endif
            Require(!Directory.Exists(Root())&&!File.Exists(Root()),"Fixture root must be positively absent.");
            string maintenanceSource=Path.Combine(bundle,"Maintenance","Squadock.PortableMaintenance.exe");
            string independentDigest=File.ReadAllText(Path.Combine(bundle,"Maintenance.sha256")).Trim();
            var baseline=new Fixture(bundle,true);using var client=Client(baseline);var initial=(await client.ProbeAsync(Before))!;Require(initial.CanDownload,"A immutable fixture missing.");
            using(var stage=await PortableUpdateStaging.StageAsync(client,initial,Before,true))
            using(var exe=File.OpenRead(maintenanceSource))
            {var anchor=await PortableQualificationPreparation.BootstrapReviewedAsync(client,stage,Before,true,exe,independentDigest);Require(anchor.Phase==PortableStartupPhase.Enrolled&&anchor.Current==stage.Inspection.Proof,"Actual reviewed bootstrap differed.");}
            Require(Digest(File.ReadAllBytes(App()))==Digest(File.ReadAllBytes(Path.Combine(bundle,"A","Squadock.Windows.exe"))),"Baseline executable mismatch.");
            Require(await Child(App(),"--qa-startup-check")==0,"Initial startup gate blocked.");
#if QA_AUTHENTICATED_HANDOFF
            Require(await Child(App(),"--qa-handoff")==0,"Actual A authenticated handoff/voluntary exit failed.");
            await WaitTerminalHandoff();
            var pending=Journal();bool success=args[2]=="success";
            Require(!string.IsNullOrEmpty(pending.ReviewedReleaseNotes),"Approved nonempty release notes lost across exact IPC.");
#else
            Require(await Child(App(),"--qa-prepare",bundle)==0,"Actual A prepare did not exit successfully.");
            var pending=Journal();Require(pending.Phase==PortableApplyPhase.Prepared&&Anchor().Phase==PortableStartupPhase.Pending,"No durable pending transaction.");
            Require(await Child(App(),"--qa-startup-check")==13,"Pending startup did not reject.");
            int rc=await Child(Maintenance(),"--qa-apply",bundle);bool success=args[2]=="success";
            Require(rc==(success?0:10),"Actual maintenance outcome differed.");
#endif
            var final=Journal();Require(final.Phase==(success?PortableApplyPhase.Completed:PortableApplyPhase.RolledBack),"Wrong durable terminal journal.");
            var anchorFinal=Anchor();Require(anchorFinal.Current==(success?pending.Target:pending.Baseline)&&anchorFinal.Phase!=PortableStartupPhase.Pending,"Wrong durable terminal anchor.");
            Require(Digest(File.ReadAllBytes(App()))==Digest(File.ReadAllBytes(Path.Combine(bundle,success?"B":"A","Squadock.Windows.exe"))),"Published/rolled back exact executable differs.");
            string preserved=Path.Combine(Root(),(success?"Previous-":"Rejected-")+pending.TransactionId.ToString("N"));
            Require(Digest(File.ReadAllBytes(Path.Combine(preserved,PortablePayloadArchive.ExecutableName)))==Digest(File.ReadAllBytes(Path.Combine(bundle,success?"A":"B","Squadock.Windows.exe"))),"Prior/rejected full package retained incorrectly.");
            Require(File.ReadAllText(App()+":Zone.Identifier").Contains("ZoneId=3",StringComparison.Ordinal),"Internet zone lost.");
            Require(await Child(App(),"--qa-startup-check")==0,"Exact terminal startup gate blocked.");
            Require(await Child(Path.Combine(preserved,PortablePayloadArchive.ExecutableName),"--qa-startup-check")==13,"Historical/rejected app startup not blocked.");
            #if QA_AUTHENTICATED_HANDOFF
            Console.WriteLine("PASS actual same-user authenticated pipe dispatcher, nonempty release-note binding and exact voluntary app exit.");
#endif
            Console.WriteLine("PASS actual standard-user full-directory "+args[2]+": native prepare, exit, fixed maintenance, health, terminal journal/anchor, retained exact tree, startup gate.");return 0;
#endif
        }
        catch(Exception e){Console.Error.WriteLine("FAIL: "+e);return 1;}
    }
}
