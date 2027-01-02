using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using AppRoute.Contracts;
using AppRoute.Service;
using AppRoute.Desktop;

internal static class EditorChecks
{
    const string Owner="S-1-5-21-101-202-303-1001";
    internal sealed class Transport(RoutingBroker broker):IBrokerTransport
    {
        public bool LoseSaveReply;
        public int Saves;
        public bool FailNextApply;
        public bool FailRead, FailStop;
        public int Stops;
        public int Applies;
        public async Task<byte[]> Exchange(byte[] request){
            var op=RoutingStore.Parse<ExperimentalRequest>(request).Operation;
            if (op == "get_state" && FailRead) throw new IOException();
            if (op == "stop")
            {
                Stops++;
                if (FailStop) throw new IOException();
            }
            if(op=="apply"){
                Applies++;
                if(FailNextApply){FailNextApply=false;throw new IOException();}
            }
            if(op is not ("save" or "get_state" or "protect_login" or "test_upstream" or "start" or "stop" or "apply" or "clear_connections" or "get_connections"))throw new InvalidOperationException();
            var result=await broker.HandleAsync(request,Owner);
            if(op=="save"){
                Saves++;
                if(LoseSaveReply){LoseSaveReply=false;throw new IOException();}
            }
            return RoutingStore.Bytes(result);
        }
    }

    static void CheckRouteHistory(DailyRoutingState first,DailyRoute route,Guid run,Guid instance,Action<bool,string> check){
        var ring=new RecentConnections();
        ring.Attach(run,instance);
        var old=route.Upstream;
        var original=first.ActiveConfiguration!;
        var second=old with{Id=Guid.NewGuid(),Name="Other"};
        var other=route with{RuleId=Guid.NewGuid(),Executable=@"C:\Apps\other.exe",Upstream=second};
        var rules=new[]{original.Rules.Single(),original.Rules.Single() with{Id=other.RuleId,Executable=other.Executable,UpstreamId=second.Id}};
        DailyRoutingState State(long revision,DailyUpstream upstream)=>first with{
            NativeRevision=revision,ApplyPhase=DailyApplyPhase.Confirmed,ActivePublicationId=Guid.NewGuid(),
            ActiveConfiguration=original with{Rules=rules,Upstreams=[upstream,second]}};
        var a=State(1,old);
        var moved=old with{Ipv4="192.0.2.80"};
        var b=State(2,moved);
        var c=State(3,old);
        ServiceSnapshot.Row[] Rows(DailyRoutingState s,Guid id)=>ServiceSnapshot.Project(s,ring.Read(new(id,null,100))).history;
        ring.Record(run,instance,route,true);
        ring.Record(run,instance,other,true);
        ring.Applied(a,b);
        check(Rows(b,route.RuleId) is [{previous:true}]&&Rows(b,other.RuleId) is [{previous:false}],
            "same ID with new address waits for its first handshake, unrelated app remains current");
        ring.Record(run,instance,route with{Revision=2,Upstream=moved},false);
        ring.Record(run,instance,route,true);
        check(Rows(b,route.RuleId) is [{previous:true,ok:true},{previous:false,ok:false},{previous:true}],
            "late success from a previous route does not hide a failure on the new route");
        ring.Applied(b,c);
        check(Rows(c,route.RuleId).All(r=>r.previous)&&Rows(c,other.RuleId) is [{previous:false}],
            "reverting an edit does not revive stale handshakes");
        ring.Record(run,instance,route with{Revision=3},true);
        var d=State(4,old with{Name="Renamed",Port=9000});
        ring.Applied(c,d);
        check(Rows(d,route.RuleId).All(r=>r.previous&&r.via==old.Name),"handshake retains original label on rename");
    }

    sealed class ReleasesFixture : System.Net.Http.HttpMessageHandler
    {
        public int Requests;
        public readonly TaskCompletionSource Started=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Continue=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool RequestOk=true;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            var n=Interlocked.Increment(ref Requests);
            RequestOk &= request.Method==HttpMethod.Get && request.Content is null &&
                request.RequestUri?.AbsoluteUri=="https://api.github.com/repos/Leon0555/Winflux/releases?per_page=100" &&
                request.Headers.Authorization is null && !request.Headers.Contains("Cookie") && request.Headers.UserAgent.ToString()=="Winflux";
            Started.TrySetResult();
            await Continue.Task.WaitAsync(ct);
            return n switch{
                1=>new(HttpStatusCode.NotFound),
                2=>new(HttpStatusCode.OK){Content=new StringContent("""[{"draft":false,"prerelease":false,"tag_name":"v9.0.0","html_url":"https://invalid.example/untrusted"}]""")},
                3=>new(HttpStatusCode.TooManyRequests),
                4=>new(HttpStatusCode.OK){Content=new StringContent("not JSON")},
                5=>throw new HttpRequestException(),
                6=>throw new TaskCanceledException(),
                7=>new(HttpStatusCode.Found){Headers={Location=new Uri("https://invalid.example/other")}},
                8=>new(HttpStatusCode.OK){Content=new StringContent(new string('x',2*1024*1024+10))},
                _=>new(HttpStatusCode.OK){Content=new StringContent("[]")}
            };
        }
    }

    static async Task TestUpdates(Action<bool,string> check)
    {
        static ReleaseCheck.Result Find(string version,params (string tag,bool preview,bool draft)[] tags) =>
            ReleaseCheck.Select(version,JsonSerializer.SerializeToElement(tags.Select(t=>new{tag_name=t.tag,prerelease=t.preview,draft=t.draft})));
        const string rc="1.0.0-rc.1";
        check(Find(rc,("v1.0.0-rc.10",true,false),("1.0.0-rc.2",true,false),("v9.9.9",false,true)).Target?.Label=="1.0.0-rc.10",
            "RC numbers are numeric, independent of API order, drafts excluded");
        check(Find(rc,("1.0.0",false,false),("v1.0.0-rc.99",true,false)).Target?.Label=="1.0.0" &&
            Find("1.0.0",("v1.1.0-rc.1",true,false),("1.0.1",false,false)).Target?.Label=="1.0.1",
            "stable promoted over same-core RC and stable installs stay stable");
        check(Find(rc,("v1.0.0-rc.1",true,false),("0.9.0",false,false)).Status=="current" &&
            Find("1.0.0",("v1.0.0-rc.1",false,false),("v1.1.0",true,false)).Target is null &&
            Find(rc,("1.1.0",false,false),("1.10.0",false,false),("1.2.0",false,false)).Target?.Label=="1.10.0",
            "same, older and conflicting previews ignored, minor versions sorted numerically");
        check(new[]{"2026.12.18.5","v2.0.0?x","2.0.0/../foo","v2.0.0\n","2.0.0-rc.02","2.0.00","javascript:bad","https://invalid.example","2.0.0#x"}.All(t=>Find(rc,(t,false,false)).Target is null),
            "untrusted tag, date build and URL never accepted as a download link");
        var handler=new ReleasesFixture();
        using var source=new ReleaseCheck(handler);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var startup=source.Check();
        check(!startup.IsCompleted && startup==source.Check(true) && source.AvailablePage is null,"startup never blocks the UI, shares in-flight request");
        handler.Continue.TrySetResult();
        check((await startup).Status=="unavailable" && (await source.Check()).Target is null && handler.Requests==1,"private repo is not reported as up to date and tray never refetches");
        var latest=await source.Check(true);
        check(latest.Status=="available" && source.AvailablePage=="https://github.com/Leon0555/Winflux/releases/tag/v9.0.0" && handler.Requests==2,
            "manual request builds a link from the validated tag only");
        for(int i=0;i<6;i++){
            var next=await source.Check(true);
            if(next.Status!="unavailable"||next.Target!=latest.Target||source.AvailablePage!=latest.Target?.Page)throw new Exception("lost last verified link "+i);
        }
        check((await source.Check(true)).Status=="empty"&&source.AvailablePage is null&&handler.Requests==9&&handler.RequestOk,
            "anonymous bounded GET handles rate limits, invalid JSON, offline, timeout, redirect, size and empty list");
    }

    public static async Task RunAsync(){
        string root=Path.GetFullPath(Path.Combine("tests","AppRoute.Service.Tests",".scratch"));
        Directory.CreateDirectory(root);
        string file=Path.Combine(root,"astryx-"+Guid.NewGuid()+".db");
        try{
            var store=RoutingStore.CreateOffline(file,Owner);
            var transport=new Transport(new RoutingBroker(Owner,store,probe:new UpstreamProbe(DailyUpstreamProbeChecks.ReadMarker)));
            var editor=new ServiceEditor(new RoutingClient(transport));
            void Check(bool ok,string name){if(!ok)throw new Exception(name);Console.WriteLine("PASS "+name);}
            await TestUpdates(Check);
            var beforeFirstRun=store.Read();
            var idleExit = new ServiceControl(new RoutingClient(transport));
            Check(await idleExit.ConfirmStoppedForExit(null) && transport.Stops == 0, "idle exit sends no stop");
            transport.FailRead = true;
            Check(!await idleExit.ConfirmStoppedForExit(null), "unavailable service keeps tray open");
            transport.FailRead = false;
            var cold=new DailyConnectionsResult{Availability=DailyConnectionAvailability.Unavailable,Epoch=Guid.NewGuid(),ThroughSequence=0,Connections=[]};
            Check(ServiceSnapshot.Project(beforeFirstRun,cold) is {recordsNotStarted:true,recordsAvailable:false},"unused service has not begun collection");
            var past=beforeFirstRun with{RunId=Guid.NewGuid(),State=ExperimentalRunState.Stopped};
            Check(ServiceSnapshot.Project(past,cold) is {recordsNotStarted:false,historyUnavailable:true,recordsAvailable:false},
                "after a restart a saved run ID is not a currently active collection");
            Check(ServiceSnapshot.Project(past,null) is {recordsNotStarted:false,historyUnavailable:false}&&
                ServiceSnapshot.Project(beforeFirstRun,null) is {recordsNotStarted:false,historyUnavailable:false},
                "missing read result is never hidden by stopped guidance");
            Check(!ServiceSnapshot.Project(past with{State=ExperimentalRunState.Unknown},cold).historyUnavailable&&
                !ServiceSnapshot.Project(past with{State=ExperimentalRunState.Running},cold).historyUnavailable&&
                !ServiceSnapshot.Project(past,cold with{Availability=DailyConnectionAvailability.Available}).historyUnavailable,
                "no stopped guidance on uncertain runs, active collection failures or available history");
            Check(ServiceSnapshot.Project(beforeFirstRun,cold with{Availability=DailyConnectionAvailability.Available}) is {recordsNotStarted:false,recordsAvailable:true},"empty collection is available");
            var processes=AppProcesses.Group([
                new(4,0,2,@"C:\Store\App.exe",true),
                new(5,4,3,@"C:\Store\APP.exe",false),
                new(6,5,5,@"C:\User\bin\worker.exe",false),
                new(7,8,4,@"C:\Other\worker.exe",false),
                new(8,0,9,@"C:\Other\Late.exe",true),
                new(9,21,5,@"C:\Other\orphan.exe",false)]);
            Check(processes.Length==5&&processes.Single(p=>p.Path==@"C:\Store\App.exe") is {Background:false,Parents.Length:0},
                "merge same paths ignoring case without treating an app as its own child");
            Check(processes.Single(p=>p.Path==@"C:\User\bin\worker.exe") is {Background:true,Parents:[@"C:\Store\APP.exe"]},
                "associate a live background process even when it runs from a separate directory");
            Check(processes.Count(p=>p.Parents.Length!=0)==1,"unreadable parents and reused PIDs cannot suggest related executables");
            using var server=new TcpListener(IPAddress.Loopback,0);
            server.Start();
            string port=((IPEndPoint)server.LocalEndpoint).Port.ToString();
            var http=new ServiceSnapshot.Proxy(Guid.NewGuid().ToString(),"A","HTTP","127.0.0.1",port);
            var socks=new ServiceSnapshot.Proxy(Guid.NewGuid().ToString(),"B","SOCKS5","localhost",port);
            var rule=new ServiceSnapshot.Rule(Guid.NewGuid().ToString(),Environment.ProcessPath!,http.id,true);
            var draft=new ServiceSnapshot.Config([http,socks],[rule]);
            Task<ServiceEditor.Result> Save(string revision,ServiceSnapshot.Config config,bool confirmed=false)=>
                editor.Execute(new("daily.save",Guid.NewGuid(),revision,config,confirmed));
            Check((await Save("0",draft)).status=="consent"&&store.Read().SavedRevision==0,"first save requires confirmation");
            Check((await Save("0",draft,true)).revision=="1","two proxies + real executable saved");
            var state=new RoutingStore(file,Owner).Read();
            Check(state.SavedConfiguration!.Rules.Single().Id.ToString()==rule.id&&state.SavedConfiguration.Acknowledge.LoopbackExempt,"persisted identity and consent");
            foreach(var p in draft.proxies){
                using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var serve=DailyUpstreamProbeChecks.Serve(server,p==socks,1,false,false,deadline.Token);
                var result=await editor.Execute(new("daily.test",Guid.NewGuid(),"1",proxyId:Guid.Parse(p.id)));
                Check(result.status=="passed"&&store.Read().SavedRevision==1,p.protocol+" loopback proxy test with saved revision");
                await serve;
            }
            var changed=new ServiceSnapshot.Config([http with{name="Office"},socks],[rule with{route=socks.id,enabled=false}]);
            transport.LoseSaveReply=true;
            Check((await Save("1",changed)).revision=="2"&&(await Save("1",changed)).revision=="2"&&transport.Saves==2,"missing receipt reconciled, retry does not write twice");
            Check((await Save("1",draft)).status=="conflict"&&store.Read().SavedRevision==2,"stale writer rejected");
            Check((await editor.Execute(new("daily.test",Guid.NewGuid(),"1",proxyId:Guid.Parse(socks.id)))).status=="conflict","stale probe refused");
            Check((await Save("2",new([http],changed.rules))).status=="invalid","referenced proxy deletion refused");
            Check((await Save("2",new([http],[rule with{route="direct"}]))).revision=="3","direct and deletion");
            Check((await Save("3",new([http],[rule with{route="block"}]))).revision=="4","block");
            Check((await Save("4",new([],[]))).revision=="5"&&new RoutingStore(file,Owner).Read().SavedConfiguration!.Rules.Count==0,"empty configuration and reload");
            var initial=new ServiceSnapshot.Config([http,socks],[rule with{app=@"C:\Apps\a.exe"}]);
            Check((await Save("5",initial)).status=="saved","control fixture");
            var badPathRuntime=new AppRoutingRuntime(store,Owner,new RecentConnections(),()=>true,
                (_,_,_)=>throw new InvalidOperationException("Unexpected bridge creation"),
                _=>throw new FileNotFoundException("Fixture program was moved"));
            var movedBroker=new RoutingBroker(Owner,store,badPathRuntime);
            var movedControl=new ServiceControl(new RoutingClient(new Transport(movedBroker)));
            var refused=await movedControl.Execute(new("daily.start",Guid.NewGuid(),"6"));
            Check(refused.status=="startPath"&&badPathRuntime.Fresh&&store.Read().State==ExperimentalRunState.Stopped,
                "path refusal survives service serialization and desktop response validation");
            var lifecycle=new DailyApplyIntegrationChecks.Lifecycle();
            DailyApplyIntegrationChecks.Worker? worker=null;
            var runtime=new WorkerRoutingRuntime(lifecycle,(start,observe,_)=>{
                worker=new(start,store,observe,null,false,15u);
                return Task.FromResult<IBrokerWorker>(worker);
            },store.VerifyReady,()=>{
                if(worker is null||!worker.ConfirmedNormalExit||!worker.Native.Disposed||worker.Host.OpenSocketCount!=0)throw new InvalidDataException();
            },()=>new(50,100),store.VerifyTerminal,publications:new(store,Owner,DailyApplyIntegrationChecks.Resolve));
            var recent=new RecentConnections();
            var broker=new RoutingBroker(Owner,store,runtime,recent:recent);
            var session = new Transport(broker);
            var controller=new ServiceControl(new RoutingClient(session));
            try{
                var start=await controller.Execute(new("daily.start",Guid.NewGuid(),"6"));
                Check(start.status=="started"&&start.view?.applied==0,"start readback: "+start.status);
                var original=start.view!;
                var instance=Guid.NewGuid();
                var route=new DailyRoute(Guid.Parse(rule.id),store.Read().SavedConfiguration!.Upstreams[0],initial.rules[0].app);
                var run=original.runId!.Value;
                recent.Attach(run,instance);recent.Record(run,instance,route,true);
                var reader=new RoutingClient(new Transport(broker));
                async Task<ServiceSnapshot.View> Records()=>ServiceSnapshot.Project(await controller.Read(),
                    await reader.Send<DailyConnectionsResult>(DailyRoutingProtocol.GetConnections,new DailyGetConnectionsPayload(null,null,30)));
                var seen=await Records();
                Check(seen.history is [{ok:true,previous:false,run:1}],"read current handshake through broker");
                var activeState=await controller.Read();
                var active=activeState.ActiveConfiguration!;
                var prior=recent.Read(new(null,null,30));
                var quiet=route.RuleId;
                var noisy=route with{RuleId=Guid.NewGuid(),Executable=@"C:\Apps\busy.exe"};
                for(int i=0;i<100;i++)recent.Record(run,instance,noisy,true);
                var globalRows=await ServiceSnapshot.ReadHistory(reader,null);
                var targetRows=await ServiceSnapshot.ReadHistory(reader,quiet);
                Check(globalRows.Connections.Count==100&&globalRows.Connections.All(r=>r.RuleId!=quiet)&&
                      targetRows.Connections is [{RuleId:var key}]&&key==quiet&&targetRows.ThroughSequence==101,
                      "one quiet rule still visible after 100 unrelated handshakes, with global clear watermark");
                recent.Clear(new(globalRows.Epoch,globalRows.ThroughSequence));
                recent.Record(run,instance,route,true);
                seen=await Records();
                CheckRouteHistory(activeState,route,run,instance,Check);
                ServiceSnapshot.Row WithPath(string path)=>ServiceSnapshot.Project(activeState with{
                    ActiveConfiguration=active with{Rules=[active.Rules.Single() with{Executable=path}]}
                },prior).history.Single();
                Check(WithPath(@"C:\Apps\new\a.exe") is {oldPath:true,previous:true,run:1}&&
                    WithPath(@"C:\APPS\A.EXE") is {oldPath:false,previous:false,run:1},
                    "same rule and upstream distinguish a moved executable from a casing difference");
                recent.Record(run,instance,route,false);
                var clear=new ServiceEditor.Command("daily.clear",Guid.NewGuid(),"",epoch:seen.epoch,through:seen.through);
                Check((await controller.Execute(clear with{epoch=Guid.NewGuid()})).status!="cleared"&&(await Records()).history.Length==2,
                    "stale history epoch refused");
                Check((await controller.Execute(clear)).status=="cleared"&&(await Records()).history is [{ok:false}],
                    "clear preserves records arriving after confirmation opened");
                recent.Detach(run,instance);
                var stop=new ServiceEditor.Command("daily.stop",Guid.NewGuid(),"0",runId:original.runId);
                Check((await controller.Execute(stop with{runId=Guid.NewGuid()})).status=="conflict","stale stop refused");
                var next=new ServiceSnapshot.Config(initial.proxies,[initial.rules[0] with{route="block"}]);
                var apply=new ServiceEditor.Command("daily.apply",Guid.NewGuid(),original.revision,next,
                    runId:original.runId,activeRevision:original.activeRevision,publication:original.publication);
                Check((await controller.Execute(apply with{publication=Guid.NewGuid()})).status=="conflict","wrong active publication refused");
                worker!.Native.RejectSecondActivate=true;
                var denied=await controller.Execute(apply);
                Check(denied.status=="rejected"&&denied.view?.different==true&&denied.view.config.rules[0].route==http.id,"saved but old route retained: "+denied.status);
                worker.Native.RejectSecondActivate=false;
                var applied=await controller.Execute(apply with{requestId=Guid.NewGuid(),revision=denied.view!.revision});
                Check(applied.status=="applied"&&applied.view?.applied==1&&applied.view.config.rules[0].route=="block"&&
                    applied.view.operation==applied.operation&&applied.view.publication!=original.publication,"apply readback: "+applied.status);
                Check(!await controller.ConfirmStoppedForExit(null) &&
                      !await controller.ConfirmStoppedForExit(Guid.NewGuid()) && session.Stops == 0,
                    "stale tray exit cannot stop a different run");
                session.FailStop = true;
                Check(!await controller.ConfirmStoppedForExit(run) && session.Stops == 1 &&
                      store.Read().State == ExperimentalRunState.Running, "failed stop retains client without resubmitting");
                session.FailStop = false;
                Check(await controller.ConfirmStoppedForExit(run) &&
                      store.Read().State == ExperimentalRunState.Stopped && lifecycle.Unloads == 1,
                    "stop and exit verified despite stale editor revision");
                Check(await controller.ConfirmStoppedForExit(null) && await controller.ConfirmStoppedForExit(run) &&
                      session.Stops == 2, "already stopped exits without another stop");
            }finally{await broker.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));}
            await PathUpdateChecks.Run(root,Owner,draft,Check);
        }finally{if(File.Exists(file))File.Delete(file);}
    }
}
