using AppRoute.Contracts;
using AppRoute.Desktop;
using AppRoute.Service;

internal static class PathUpdateChecks
{
    internal static async Task Run(string scratch,string owner,ServiceSnapshot.Config seed,Action<bool,string> check){
        string root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"WindowsApps");
        string a=Path.Combine(root,"Tailspin.Studio_1.9.0.0_x64__8wekyb3d8bbwe");
        string b=Path.Combine(root,"Fabrikam.Reader_1.9.0.0_x86__8wekyb3d8bbwe");
        string A(string version)=>a.Replace("1.9.0.0",version);
        string B(string version)=>b.Replace("1.9.0.0",version);
        string version="1.10.0.0";
        string[] Lookup(string family)=>family.StartsWith("Tailspin.",StringComparison.Ordinal)?[A(version)]:[B(version)];
        AppProcesses.Application[] apps=[];
        var detector=new AppPathUpdates(Lookup,_=>true,p=>p==seed.rules[0].app||p.Contains("_"+version+"_"),()=>apps,
            _=>[@"app\a.exe",@"app\standalone.exe"]);
        var first=seed.rules[0] with {app=a+@"\app\a.exe"};
        var second=new ServiceSnapshot.Rule(Guid.NewGuid().ToString(),a+@"\app\lib\worker.exe",seed.proxies[1].id,true);
        var reader=new ServiceSnapshot.Rule(Guid.NewGuid().ToString(),b+@"\app\worker.exe","block",false);
        var original=ServiceEditor.ConvertDraft(new(seed.proxies,[first,second,reader,seed.rules[0] with{id=Guid.NewGuid().ToString(),route="direct"}]),null,true);
        var plan=detector.Scan(original);
        var updated=plan.Replace(original);
        check(plan.updates.Length==3&&plan.missing.Length==0&&updated.Rules[0].Executable==A(version)+@"\app\a.exe"&&
            updated.Rules[1].Executable==A(version)+@"\app\lib\worker.exe"&&updated.Rules[2].Executable==B(version)+@"\app\worker.exe"&&
            updated.Rules.Select((r,i)=>r with{Executable=original.Rules[i].Executable}).SequenceEqual(original.Rules)&&
            updated.Upstreams==original.Upstreams&&updated.Acknowledge==original.Acknowledge&&detector.Scan(updated).updates.Length==0,
            $"two packages retain relative paths, routes, IDs, disabled state and consent ({plan.updates.Length} moves, {plan.missing.Length} missing)");
        var pair=original with{Rules=original.Rules.Take(2).ToArray()};
        // Simulated process relationships, real signed desktop binaries if present.
        // Do not launch the browser or connect it to the broker.
        var edge=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),@"Microsoft\Edge\Application");
        var desktopHelper=Path.Combine(edge,"pwahelper.exe");
        // Edge ships several executables with the same product version. During
        // certificate rotation only some of them share the helper's signer.
        foreach (var executable in new[] { "msedge.exe", "msedge_proxy.exe" })
        {
            var desktopMain = Path.Combine(edge, executable);
            if (!File.Exists(desktopMain) || !File.Exists(desktopHelper)) continue;
            var mainInfo = System.Diagnostics.FileVersionInfo.GetVersionInfo(desktopMain);
            var helperInfo = System.Diagnostics.FileVersionInfo.GetVersionInfo(desktopHelper);
            if (mainInfo.ProductVersion != helperInfo.ProductVersion ||
                mainInfo.ProductName != helperInfo.ProductName || mainInfo.CompanyName != helperInfo.CompanyName) continue;
            // Read embedded PE signatures only to classify the test fixture.
            // The production code independently validates trust with WinVerifyTrust.
#pragma warning disable SYSLIB0057
            using var mainCert = System.Security.Cryptography.X509Certificates.X509Certificate.CreateFromSignedFile(desktopMain);
            using var helperCert = System.Security.Cryptography.X509Certificates.X509Certificate.CreateFromSignedFile(desktopHelper);
#pragma warning restore SYSLIB0057
            var signed=new AppPathUpdates(running:()=>[new(desktopHelper,true,[desktopMain]),
                new(Environment.ProcessPath!,true,[desktopMain]),new(Path.Combine(edge,"unknown.exe"),true,[desktopMain])]);
            var source=pair with{Rules=[pair.Rules[0] with{Executable=desktopMain}]};
            var expanded=signed.WithHelpers(source);
            if (mainCert.GetRawCertData().AsSpan().SequenceEqual(helperCert.GetRawCertData()))
                check(expanded.Rules.Count==2&&expanded.Rules[1].Executable==desktopHelper&&expanded.Rules[1].FollowRuleId==source.Rules[0].Id,
                    "matching installed product, version and trusted signer confirm a conventional helper without executing it");
            else
                check(expanded.Rules.SequenceEqual(source.Rules),
                    "same product and version with a different signer does not automatically follow");
        }
        var partial=new AppPathUpdates(Lookup,p=>!p.EndsWith("worker.exe"),_=>true);
        check(partial.Scan(pair) is {updates.Length:0,missing.Length:2},"no split migration when an enabled helper is unavailable even if old files remain");
        var collision=pair with{Rules=[..pair.Rules,updated.Rules[1] with{Id=Guid.NewGuid()}]};
        check(detector.Scan(collision).updates.Length==0,"existing target rule prevents a partial move or duplicate route");
        foreach(var (reason,roots) in new (string,string[])[]{
            ("no registration",[]),("two registrations",[A(version),A("1.11.0.0")]),("older package",[A("1.8.0.0")]),
            ("changed architecture",[A(version).Replace("x64","x86")]),("different publisher",[A(version).Replace("8wekyb3d8bbwe","2p2nqsd0c76g0")]),
            ("different package",[B(version)]),("unexpected subfolder",[A(version)+@"\other"])})
            check(new AppPathUpdates(_=>roots,_=>true,_=>false).Scan(pair).updates.Length==0,"refuse automatic move for "+reason);
        var suspicious=new[]{@"C:\Temp\WindowsApps\Tailspin.Studio_1.9.0.0_x64__8wekyb3d8bbwe\app\a.exe",
            a+@"\..\a.exe",a+@"\app\a.exe:extra.exe",a+@"\app\a.lnk",@"\\host\share\app-1.9\app.exe"};
        check(detector.Scan(pair with{Rules=suspicious.Select(p=>pair.Rules[0] with{Executable=p,Id=Guid.NewGuid()}).ToArray()})
            is {updates.Length:0,suggestions.Length:0},"no untrusted paths, aliases, streams, network shares or shortcuts");
        var work=Directory.CreateDirectory(Path.Combine(scratch,"version-"+Guid.NewGuid().ToString("N"))).FullName;
        var newer=Path.Combine(work,"app-1.10.0");
        var another=Path.Combine(work,"app-2.0.1");
        try{
            var standalone=pair with{Rules=[pair.Rules[0] with{Executable=Path.Combine(work,@"app-1.9.2\bin\helper.exe")}]};
            var regular=new AppPathUpdates(_=>[],p=>p.EndsWith(@"\bin\helper.exe"),_=>false);
            Directory.CreateDirectory(newer);
            check(regular.Scan(standalone) is {updates.Length:0,missing.Length:1,suggestions:[var candidate]}&&
                candidate.to==Path.Combine(newer,@"bin\helper.exe")&&regular.Scan(standalone,false).suggestions.Length==0,
                "unique versioned sibling is offered only for explicit review");
            Directory.CreateDirectory(another);
            check(regular.Scan(standalone).suggestions.Length==0,"multiple desktop candidates require manual selection");
        }finally{
            foreach(var d in new[]{newer,another,work})if(Directory.Exists(d))Directory.Delete(d);
        }

        string file=Path.Combine(scratch,"path-check-"+Guid.NewGuid()+".db");
        try{
            var store=RoutingStore.CreateOffline(file,owner);
            var lifecycle=new DailyApplyIntegrationChecks.Lifecycle();
            DailyApplyIntegrationChecks.Worker? worker=null;
            var runtime=new WorkerRoutingRuntime(lifecycle,(start,observe,_)=>{
                worker=new(start,store,observe,null,false,15u);
                return Task.FromResult<IBrokerWorker>(worker);
            },store.VerifyReady,()=>{
                if(worker?.ConfirmedNormalExit!=true||!worker.Native.Disposed||worker.Host.OpenSocketCount!=0)throw new InvalidDataException();
            },()=>new(50,100),store.VerifyTerminal,publications:new(store,owner,DailyApplyIntegrationChecks.Resolve));
            var broker=new RoutingBroker(owner,store,runtime);
            try{
                var transport=new EditorChecks.Transport(broker);
                var client=new RoutingClient(transport);
                var control=new ServiceControl(client,detector);
                var save=await new ServiceEditor(client).Execute(new("daily.save",Guid.NewGuid(),"0",new(seed.proxies,[first,second]),true));
                var start=new ServiceEditor.Command("daily.start",Guid.NewGuid(),"1");
                check(save.status=="saved"&&(await control.Execute(start with{revision="0"})).status=="conflict"&&transport.Saves==1,
                    "stale start cannot replace paths");
                check((await new ServiceControl(client,partial).Execute(start)).status=="startPath"&&transport.Saves==1,
                    "missing package helper leaves saved rules untouched");
                var result=await control.Execute(start);
                var active=await control.Read();
                check(result.status=="started"&&active.ActiveSavedRevision==2&&transport.Saves==2&&
                    ServiceEditor.Same(active.ActiveConfiguration,detector.Scan(pair).Replace(pair)),
                    "single verified save before Start for two paths and two proxies: "+result.status);
                check(result.pathNotice is {} notice&&notice.Contains("已更新 2 个程序路径")&&!notice.Contains('\\'),
                    "one concise notice after verified Start without exposing installation paths");
                version="1.11.0.0";
                var v=result.view!;
                ServiceEditor.Command Preview(){
                    var latest=detector.Scan(active.ActiveConfiguration);
                    var draft=ServiceSnapshot.Project(active with{ActiveConfiguration=latest.Replace(active.ActiveConfiguration!)},null);
                    return new("daily.apply",Guid.NewGuid(),v.revision,draft.config,runId:v.runId,activeRevision:v.activeRevision,
                        publication:v.publication,pathUpdates:latest.updates);
                }
                var stale=Preview();
                version="1.12.0.0";
                check((await control.Execute(stale)).status=="pathChanged"&&store.Read().SavedRevision==2,
                    "newer registration invalidates an older preview without a write");
                var apply=await control.Execute(Preview());
                check(apply.status=="applied"&&apply.view?.applied==1&&store.Read().SavedRevision==3&&
                    ServiceEditor.Same(store.Read().ActiveConfiguration,detector.Scan(pair).Replace(pair)),
                    "one online Apply replaces both paths while retaining their individual routes: "+apply.status);
                version="1.13.0.0";
                Task<bool> Ready()=>Task.FromResult(true);
                var followed=await control.FollowApps(Ready);
                var now=await control.Read();
                check(followed?.status=="applied"&&now.RunId==active.RunId&&now.ActiveSavedRevision==4&&
                    now.NativeRevision==3&&now.ActiveConfiguration!.Rules[0]==pair.Rules[0] with{Executable=A(version)+@"\app\a.exe"}&&
                    now.ActiveConfiguration.Rules[1]==pair.Rules[1] with{Executable=A(version)+@"\app\lib\worker.exe"},
                    "running package update applies automatically in one revision with both user-selected routes intact");
                check(followed?.pathNotice?.Contains("已更新 2 个程序路径")==true&&apply.pathNotice==null&&
                    await control.FollowApps(Ready)==null,"verified automatic moves notify once, manual Apply and repeated checks are silent");
                string main=A(version)+@"\app\a.exe";
                string helper=A(version)+@"\app\resources\network.exe";
                apps=[
                    new(helper,true,[main]),
                    new(A(version)+@"\app\lib\worker.exe",true,[main]),
                    new(A(version)+@"\app\another-window.exe",false,[main]),
                    new(B(version)+@"\app\resources\network.exe",true,[main]),
                    new(@"C:\Other\browser.exe",true,[main])
                ];
                var added=await control.FollowApps(Ready);
                var tracking=await control.Read();
                var rules=tracking.ActiveConfiguration!.Rules;
                check(added?.status=="applied"&&rules.Count==3&&rules.Take(2).SequenceEqual(now.ActiveConfiguration!.Rules)&&
                    rules[2].Executable==helper&&rules[2].Enabled&&rules[2].UpstreamId==pair.Rules[0].UpstreamId,
                    "one background helper in the registered application follows automatically, external apps, windows and explicit routes stay unchanged");
                check(added?.pathNotice is {} extra&&extra.Contains("a.exe")&&extra.Contains("新增 1 个助手")&&
                    !extra.Contains('\\')&&await control.FollowApps(Ready)==null,"new assistant notifies exactly once with its owner and no directory");
                var view=added!.view!;
                var changed=view.config with{rules=[view.config.rules[0] with{route="block"},..view.config.rules.Skip(1)]};
                var reroute=await control.Execute(new("daily.apply",Guid.NewGuid(),view.revision,changed,
                    runId:view.runId,activeRevision:view.activeRevision,publication:view.publication));
                var routed=(await control.Read()).ActiveConfiguration!.Rules;
                check(reroute.status=="applied"&&routed.Count==3&&routed[2].Action==ExperimentalAction.Block&&
                    routed[2].UpstreamId==null&&routed[1]==rules[1]&&routed[2].Id==rules[2].Id,
                    "manual reroute carries the managed helper in the same Apply and leaves the explicit sibling alone");
                var routedView=reroute.view!;
                var removed=await control.Execute(new("daily.apply",Guid.NewGuid(),routedView.revision,
                    routedView.config with{rules=routedView.config.rules[..2]},runId:routedView.runId,
                    activeRevision:routedView.activeRevision,publication:routedView.publication));
                var reopened=new ServiceControl(client,detector);
                await reopened.FollowApps(Ready);
                var afterDelete=await reopened.Read();
                check(removed.status=="applied"&&afterDelete.ActiveSavedRevision==7&&afterDelete.ActiveConfiguration!.Rules.Count==2,
                    "deleting a helper is respected on subsequent checks even if its process is still running");
                var unexpected=A(version)+@"\app\resources\shared.exe";
                apps=AppProcesses.Group([
                    new(51,0,100,main,true),new(52,51,110,unexpected,false),
                    new(53,0,109,unexpected,false)
                ]);
                await reopened.FollowApps(Ready);
                check((await reopened.Read()).ActiveSavedRevision==7,
                    "an independently launched second instance prevents adopting the entire path");
                apps=[new(unexpected,true,[main])];
                var deferred=await reopened.FollowApps(()=>Task.FromResult(false));
                check(deferred==null&&(await reopened.Read()).ActiveSavedRevision==7,
                    "an open editor or manual draft postpones automatic changes without a success notification");
                var changedAgain=await reopened.FollowApps(()=>{apps=[];return Ready();});
                check(changedAgain?.pathNotice==null&&(await reopened.Read()).ActiveSavedRevision==7,
                    "a disappearing helper fails the second identity check without a notification");
                var stop=await new ServiceControl(client,new AppPathUpdates(_=>throw new IOException())).Execute(
                    new("daily.stop",Guid.NewGuid(),"0",runId:v.runId));
                check(stop.status=="stopped"&&store.Read().State==ExperimentalRunState.Stopped,"stop is independent of path discovery");
                version="1.14.0.0";
                string nextMain=A(version)+@"\app\a.exe";
                apps=[new(A(version)+@"\app\resources\network.exe",true,[nextMain]),
                      new(A(version)+@"\app\resources\shared.exe",true,[nextMain])];
                var startAgain=await reopened.Execute(start with{revision="7",runId=stop.view!.runId});
                var restarted=await reopened.Read();
                check(startAgain.status=="started"&&startAgain.pathNotice?.Contains("已更新 2 个程序路径，新增 1 个助手")==true&&
                    restarted.ActiveSavedRevision==8&&restarted.NativeRevision==1&&restarted.ActiveConfiguration!.Rules.Count==3&&
                    restarted.ActiveConfiguration.Rules.Last().Executable.EndsWith(@"\shared.exe")&&await reopened.FollowApps(Ready)==null,
                    "start batches upgraded paths and existing helpers in one notice with no extra Apply and preserves prior exclusions");
                var sameName=A(version)+@"\app\resources\a.exe";
                apps=AppProcesses.Group([
                    new(60,0,100,nextMain,true),new(61,60,110,sameName,false),
                    new(62,60,120,A(version)+@"\app\standalone.exe",false)
                ]);
                var sameFileName=await reopened.FollowApps(Ready);
                var newlyLinked=(await reopened.Read()).ActiveConfiguration!.Rules;
                check(sameFileName?.status=="applied"&&newlyLinked.Count==4&&newlyLinked[3].Executable==sameName&&
                    newlyLinked[3].FollowRuleId==newlyLinked[0].Id,
                    "a nested helper with the same filename can follow, while another launchable app inside the package stays independent");
                version="1.15.0.0";
                apps=[];
                var dispatched=transport.Applies;
                var approved=0;
                var busyAtDispatch=await reopened.FollowApps(()=>Task.FromResult(++approved==1));
                check(busyAtDispatch==null&&transport.Applies==dispatched,
                    "a manual edit opened between discovery and dispatch prevents an automatic write");
                transport.FailNextApply=true;
                var noReceipt=await reopened.FollowApps(Ready);
                var retry=await reopened.FollowApps(Ready);
                check(noReceipt is {status:"uncertain",pathNotice:null}&&retry==null&&transport.Applies==dispatched+1&&
                    (await reopened.Read()).ActiveConfiguration!.Rules.SequenceEqual(newlyLinked),
                    "an unconfirmed update never announces success or repeats the command on the next check");
                check((await reopened.Execute(new("daily.stop",Guid.NewGuid(),"0",runId:restarted.RunId))).status=="stopped",
                    "stop after automatic startup changes");
            }finally{await broker.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));}
        }finally{if(File.Exists(file))File.Delete(file);}
    }
}
