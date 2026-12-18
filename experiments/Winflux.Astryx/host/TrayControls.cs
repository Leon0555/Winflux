using AppRoute.Contracts;
using Forms=System.Windows.Forms;

internal sealed partial class Program
{
    readonly System.Windows.Threading.DispatcherTimer pathTimer=new(){Interval=TimeSpan.FromSeconds(15)};
    bool checkingPaths;
    string? lastPathNotice;

    void WatchPaths(string? state){
        if(!controlService)return;
        if(state=="Running")pathTimer.Start();
        if(state is "Idle" or "Stopped"){pathTimer.Stop();lastPathNotice=null;}
    }

    // Closing the window disposes WebView2. A tray-only check must not recreate it,
    // publish a change, or make a failed check interfere with stopping the proxy.
    bool InTray=>window==null||!window.IsVisible||window.WindowState==System.Windows.WindowState.Minimized;
    async void CheckTrayPaths(object? sender,EventArgs e){
        if(exiting||editing||checkingPaths||!InTray)return;
        checkingPaths=true;
        var ticket=readGeneration;
        try{
            var state=await Task.Run(()=>new ServiceControl(daily).Read());
            if(exiting||editing||ticket!=readGeneration||!InTray)return;
            WatchPaths(state.State.ToString());
            if(state.State!=ExperimentalRunState.Running||state.ActiveConfiguration is not {} config||
               state.ActiveSavedRevision!=state.SavedRevision||state.ApplyPhase is DailyApplyPhase.Applying or DailyApplyPhase.Unknown)return;
            var plan=await Task.Run(()=>new AppPathUpdates().Scan(config));
            if(exiting||editing||ticket!=readGeneration||!InTray)return;
            var enabled=config.Rules.Where(r=>r.Enabled).Select(r=>r.Id.ToString()).ToHashSet();
            var targets=plan.updates.Where(m=>enabled.Contains(m.id)).Select(m=>m.to).ToArray();
            var missing=plan.missing.Where(enabled.Contains).ToArray();
            if(targets.Length+missing.Length==0)return;
            var key=state.RunId+"|"+string.Join('|',targets)+"|"+string.Join('|',missing);
            if(lastPathNotice==key)return;
            lastPathNotice=key;
            tray.ShowBalloonTip(5000,"Winflux",missing.Length>0
                ?"有程序路径需要核对，请打开 Winflux 查看规则。"
                :"应用已更新，请打开 Winflux 点击「应用」。更新前新版可能直接联网。",Forms.ToolTipIcon.Warning);
        }catch(Exception){ /* The next check will use a new snapshot. */ }
        finally{checkingPaths=false;}
    }

    void AttachTrayControls(Forms.ContextMenuStrip menu){
        pathTimer.Tick+=CheckTrayPaths;
        tray.BalloonTipClicked+=(_,_)=>Activate();
        var item=new Forms.ToolStripMenuItem("读取后台中…"){Enabled=false};
        menu.Items.Add(item);
        ServiceEditor.Command? pending=null;
        int generation=0;
        menu.Closed+=(_,_)=>generation++;
        menu.Opened+=async (_,_)=>{
            int ticket=++generation;
            pending=null;item.Enabled=false;item.Text="读取后台中…";
            try{
                var state=await Task.Run(()=>new ServiceControl(daily).Read());
                bool stop=ServiceControl.CanStop(state);
                bool start=ServiceControl.CanStart(state);
                if(start&&ready&&web?.CoreWebView2 is {} core&&await PendingEditor(core))start=false;
                if(ticket!=generation||exiting)return;
                item.Text=stop?"停止代理":start?"启动代理":"查看运行状态";
                item.Enabled=!editing;
                if(stop||start)pending=new(stop?"daily.stop":"daily.start",Guid.NewGuid(),
                    state.SavedRevision.ToString(System.Globalization.CultureInfo.InvariantCulture),runId:state.RunId);
            }catch(Exception){
                if(ticket==generation&&!exiting){item.Text="查看运行状态";item.Enabled=true;}
            }
        };
        item.Click+=async (_,_)=>{
            var cmd=pending;
            if(exiting||editing)return;
            if(cmd==null){Activate();return;}
            editing=true;readGeneration++;
            ServiceEditor.Result result;
            try{result=await Task.Run(()=>new ServiceControl(daily).Execute(cmd));}
            finally{editing=false;readGeneration++;}
            if(exiting)return;
            WatchPaths(result.view?.state);
            if(web?.CoreWebView2 is {} core&&core.Source==PageUrl)
                core.PostWebMessageAsJson(System.Text.Json.JsonSerializer.Serialize(new{op="daily.tray",result.status,result.view}));
            if(result.status is "started" or "stopped")
                tray.ShowBalloonTip(2000,"Winflux",result.status=="started"?"代理已启动":"代理已停止",Forms.ToolTipIcon.Info);
            else{
                string message=result.status=="startPath"
                    ?"代理未启动。请在规则页重新选择或停用无法读取的程序。"
                    :result.status=="ownerCheck"
                    ?"无法识别连接所属的应用，代理未启动。请检查后台服务后重试。"
                    :"操作未确认，请查看运行状态。";
                tray.ShowBalloonTip(3000,"Winflux",message,Forms.ToolTipIcon.Warning);
                Activate();
            }
        };
    }
}
