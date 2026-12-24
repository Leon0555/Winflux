const {renderer,mockHost,url}=require('./renderer.cjs')
const assert=require('node:assert/strict')
const path=require('node:path'),fs=require('node:fs')
renderer(async(p,errors)=>{
 await mockHost(p)
 await p.addInitScript(()=>{
   window.state={revision:'1',state:'Stopped',phase:'None',driverCode:null,different:false,
    config:{rules:[{id:'one',app:'C:\\Apps\\One.exe',route:'a',enabled:true}],proxies:[{id:'a',name:'Alpha',protocol:'HTTP',address:'localhost',port:'8080'}]},
    epoch:"records",through:"9007199254740993",history:[{app:"One",via:"Alpha",time:"10:33:45",run:0,ok:true,previous:false}],recordsAvailable:true,runId:null,activeRevision:null,publication:null,applied:0}
   const emit=data=>window.emitHost(data)
   window.emitRelease=emit
   window.handleMessage=msg=>{
      window.messages.push(msg)
      setTimeout(()=>{
       const s=window.state
       const send=(status,view=s)=>emit({op:'daily.result',status,view,requestId:msg.requestId,revision:s.revision})
       if(msg.op==='daily.read'){
         const data=msg.ruleId?{...s,historyRuleId:msg.ruleId,history:window.targetRows??[]}:s
         emit({op:'daily.snapshot',data:window.offline?null:data,pathNotice:window.unreadPathNotice})
         window.unreadPathNotice=undefined
       }
       if(msg.op==='daily.clear'){s.history=[];send('cleared')}
       if(msg.op==='daily.start'){
         if(window.badStart){window.badStart=false;send('startPath',null);return}
         if(window.rejectOwner){window.rejectOwner=false;send('ownerCheck',null);return}
         Object.assign(s,{state:'Running',runId:'run',activeRevision:s.revision,publication:'pub'})
         send('started')
       }
       if(msg.op==='daily.apply'){
         if(window.badApply){window.badApply=false;send('applyPath',null);return}
         s.revision=String(+s.revision+1)
         if(!s.different&&!msg.pathUpdates){s.phase='Rejected';s.different=true;send('rejected');return}
         if(msg.pathUpdates)s.paths=null
         Object.assign(s,{phase:'Confirmed',activeRevision:s.revision,publication:'pub2',different:false,applied:1,config:msg.config})
         send('applied')
       }
       if(msg.op==='daily.stop'){
         if(!s.stopPending){s.stopPending=true;s.state='Unknown';send('uncertain',null);return}
         Object.assign(s,{state:'Stopped',stopPending:false,publication:null,activeRevision:null})
         send('stopped')
       }
       if(msg.op==='daily.save'){s.config=msg.config;s.revision=String(+s.revision+1);if(s.paths){s.paths.missing=[];s.paths.suggestions=[]}send('saved')}
      },45)
   }
 })
 await p.goto(url)
 const button=name=>p.getByRole('button',{name,exact:true}).last()
 const has=text=>p.getByText(text,{exact:false}).first().waitFor()
 const click=label=>button(label).click()
 const saves=()=>p.evaluate(()=>window.messages.filter(m=>m.op==='daily.save'))
 const idle=()=>p.waitForFunction(()=>window.winfluxPending===false)
 await has('代理未启动')

 const calls=op=>p.evaluate(op=>window.messages.filter(m=>m.op===op),op)
 const shell=async label=>{
   await p.getByRole('heading',{name:label,exact:true}).waitFor()
   assert.equal(await p.locator('.runStatus').innerText(),label)
   assert.equal(await p.locator('aside .lab').count(),0)
   assert.equal(await button('刷新').count(),0)
   assert.equal(await p.locator('aside').getByText('本机后台').count(),0)
 }
 await shell('代理未启动')
 assert.equal(await button('重新核查').count(),0)
 if(process.env.WINFLUX_PREVIEW)await p.screenshot({path:process.env.WINFLUX_PREVIEW})
 {
   await click('设置')
   const version=fs.readFileSync(path.resolve(__dirname,'../../integration/Winflux.Setup/Version.txt'),'utf8').trim()
   const release=fs.readFileSync(path.resolve(__dirname,'../../integration/Winflux.Setup/Release.txt'),'utf8').trim()
   await has('Winflux '+release)
   await has('构建号 '+version)
   assert.equal((await calls('release.read')).length,1)
   assert.equal(await p.locator('.releaseLink').count(),0)
   const y=await p.locator('.runStatus').boundingBox()
   const reply=(status,version,op='release.check')=>p.evaluate(data=>window.emitRelease(data),{op,status,version})
   await reply('unavailable',null,'release.read')
   assert.equal(await p.getByText('暂时无法检查更新').count(),0)
   await click('检查更新');await has('正在检查')
   assert.ok(await button('检查更新').isDisabled())
   await reply('unavailable');await has('暂时无法检查更新')
   await click('检查更新');await reply('current');await has('已是最新版本')
   assert.equal(await p.locator('.releaseLink').count(),0)
   await click('检查更新');await reply('available','1.0.0-rc.10')
   const icon=p.locator('.releaseLink')
   await icon.waitFor()
   assert.equal(await icon.getAttribute('aria-label'),'发现新版 1.0.0-rc.10，前往 GitHub 下载')
   assert.deepEqual(y,await p.locator('.runStatus').boundingBox())
   const inspect=async()=>{
     const state=await p.evaluate(()=>{
       const link=document.querySelector('.releaseLink'),github=document.querySelector('.github')
       const a=link.getBoundingClientRect(),b=github.getBoundingClientRect()
       const row=document.querySelector('.versionRow')
       const separated=innerWidth<=960 ? a.bottom<=b.top && a.left===b.left : b.right<=a.left
       return [a.width>=40&&a.height>=40,separated,github.scrollWidth<=github.clientWidth,
         row.scrollWidth<=row.clientWidth,row.getBoundingClientRect().bottom<=innerHeight+1,
         getComputedStyle(link).color===getComputedStyle(document.querySelector('.updateFeedback .link')).color]
     })
     assert.ok(state.every(Boolean),JSON.stringify(state))
   }
   await inspect()
   if(process.env.WINFLUX_RELEASE_PREVIEW)await p.screenshot({path:process.env.WINFLUX_RELEASE_PREVIEW+'-light.png'})
   await p.locator('.github').click()
   assert.deepEqual(await calls('github'),[{op:'github'}])
   assert.equal((await calls('release.open')).length,0)
   await icon.focus();await p.keyboard.press('Enter')
   await p.locator('.updateFeedback .link').click()
   assert.deepEqual(await calls('release.open'),[{op:'release.open'},{op:'release.open'}])
   await click('检查更新');await reply('unavailable')
   await has('暂时无法检查更新');await icon.waitFor()
   await click('海洋');await click('深色')
   await p.setViewportSize({width:1184,height:740})
   await p.waitForFunction(()=>document.documentElement.dataset.scheme==='dark'&&document.documentElement.dataset.palette==='ocean')
   await icon.evaluate(el=>Promise.allSettled(el.getAnimations().map(a=>a.finished)))
   await inspect()
   await click('检查更新');await reply('available','1.0.0')
   await has('新版 1.0.0 · 前往下载')
   if(process.env.WINFLUX_RELEASE_PREVIEW)await p.screenshot({path:process.env.WINFLUX_RELEASE_PREVIEW+'-dark.png'})
   await click('落日');await click('浅色')
   await p.setViewportSize({width:884,height:561})
   await click('检查更新');await reply('empty');await has('暂无可用发布版本')
   assert.equal((await calls('release.check')).length,6)
   assert.equal((await calls('release.read')).length,1)
   assert.equal(await p.locator('.releaseLink').count(),0)
   console.log('PASS startup reads silently, manual retry/current/available/empty, aligned light/dark, keyboard and host-only links')
   await click('概览')
 }
 await p.evaluate(()=>{window.offline=true;document.dispatchEvent(new Event('visibilitychange'))})
 await shell('状态未知')
 await p.evaluate(()=>window.offline=false)
 await click('重新核查')
 await shell('代理未启动')
 assert.equal(await button('重新核查').count(),0)
 console.log('PASS clean sidebar, idle wording and service retry without start')
 assert.equal((await calls('daily.start')).length,0)
 await click('连接');await has('10:33:45')
 await click('清空记录');await click('取消')
 assert.equal((await calls('daily.clear')).length,0)
 await click('清空记录');await click('确认清空')
 await has('已清空此前的连接记录')
 assert.equal((await calls('daily.clear'))[0].through,'9007199254740993')
 assert.equal((await calls('daily.clear'))[0].epoch,'records')
 await click('概览')
 await p.evaluate(()=>window.rejectOwner=true)
 await click('启动代理');await has('无法识别连接所属的应用');await has('代理未启动')
 assert.equal((await calls('daily.start')).length,1)
 assert.equal((await calls('daily.stop')).length,0)
 const pathsBefore=(await calls('restore')).length
 await p.evaluate(()=>window.badStart=true)
 await click('启动代理');await has('重新选择或停用无法读取的程序');await has('代理未启动')
 assert.equal((await calls('restore')).length,pathsBefore+1)
 assert.equal(await p.getByText('状态未知',{exact:false}).count(),0)
 await click('启动代理');await has('代理已启动')
 assert.equal(await p.getByText('无法识别连接所属的应用',{exact:false}).count(),0)
 await click('规则')
 const choose=async label=>{await p.locator('.routeChoice [role=combobox]').click();await p.getByRole('option',{name:label,exact:true}).click()}
 await choose('阻止');await has('当前 · Alpha')
 assert.equal((await saves()).length,0)
 await p.evaluate(()=>window.badApply=true)
 await click('应用 1 项更改');await has('原线路仍生效');await has('当前 · Alpha')
 assert.equal(await p.getByText('状态未知',{exact:false}).count(),0)
 await click('应用 1 项更改');await has('新配置已保存');await has('当前 · Alpha')
 await button('稍后处理').waitFor()
 await click('重新应用');await has('阻止新连接');await idle()
 const [missing,first,next]=await calls('daily.apply')
 assert.deepEqual(missing.config,first.config)
 assert.deepEqual([first.runId,first.revision,first.activeRevision,first.publication,first.config.rules[0].route],['run','1','1','pub','block'])
 assert.equal(next.revision,'2');assert.equal(next.publication,'pub')
 await choose('直连');await has('待应用')
 await click('概览');await click('停止代理');await has('停止待确认')
 assert.equal((await calls('daily.stop')).length,1)
 await click('重新核查');await has('停止待确认')
 assert.equal((await calls('daily.stop')).length,1)
 await click('重试停止');await shell('代理未启动');await has('保存修改')
 assert.equal(await p.locator('.toast').innerText(),'代理已停止')
 assert.equal((await saves()).length,0)
 await click('保存修改');await has('已自动保存');await idle()
 assert.equal((await saves())[0].config.rules[0].route,'direct')
 await click('设置')
 await p.getByRole('switch',{name:'打开 Winflux 时自动启动代理'}).click()
 assert.equal((await calls('daily.start')).length,3)
 await p.reload();await has('代理已启动');assert.equal((await calls('daily.start')).length,1)
 await p.evaluate(()=>sessionStorage.setItem('reopened','1'));await p.reload();await has('代理未启动')
 assert.equal((await calls('daily.start')).length,0)
 await p.evaluate(()=>{
   const s=window.state
   const rules=[{id:'main',app:'C:\\Store\\1\\Studio.exe',route:'a',enabled:true},
     {id:'worker',app:'C:\\Store\\1\\lib\\worker.exe',route:'block',enabled:true},
     {id:'desk',app:'C:\\Apps\\app-1.2\\Desk.exe',route:'direct',enabled:false}]
   s.config.rules=rules
   s.paths={updates:rules.slice(0,2).map(r=>({id:r.id,from:r.app,to:r.app.replace('\\1\\','\\2\\')})),
     suggestions:[{id:'desk',from:rules[2].app,to:'C:\\Apps\\app-1.10\\Desk.exe'}],missing:['desk']}
 })
 await has('启动时将自动更新 2 条程序路径')
 await click('规则')
 assert.equal(await p.getByText('启动时更新路径',{exact:true}).count(),2)
 const review='核对路径 Desk.exe'
 await click(review)
 assert.equal(await p.locator('.candidate input:checked').count(),1)
 assert.match(await p.locator('.candidate').innerText(),/app-1\.10/)
 assert.match(await p.locator('.oldPath').innerText(),/app-1\.2/)
 await click('取消');await idle()
 assert.equal((await saves()).length,0)
 await click(review);await click('更换程序');await idle()
 const saved=(await saves())[0].config.rules
 assert.deepEqual(saved[2],{id:'desk',app:'C:\\Apps\\app-1.10\\Desk.exe',route:'direct',enabled:false})
 assert.equal(saved[0].app,'C:\\Store\\1\\Studio.exe')
 await p.evaluate(()=>Object.assign(window.state,{state:'Running',runId:'two',activeRevision:window.state.revision,publication:'active'}))
 await has('正在更新路径')
 assert.equal(await p.getByText('正在更新路径',{exact:true}).count(),2)
 assert.equal(await p.getByRole('button',{name:/应用 \d+ 项更改/}).count(),0)
 assert.equal((await calls('daily.apply')).length,0)
 assert.equal(await p.evaluate(()=>window.winfluxPending),false)
 await p.locator('.routeChoice [role=combobox]').first().click()
 await p.getByRole('option',{name:'直连',exact:true}).click()
 await has('含 2 条程序路径待更新')
 await click('应用 2 项更改');await has('已应用，新连接使用新规则');await idle()
 const changes=await calls('daily.apply')
 assert.equal(changes.length,1)
 assert.equal(changes[0].pathUpdates.length,2)
 assert.deepEqual(changes[0].config.rules,[{...saved[0],app:'C:\\Store\\2\\Studio.exe',route:'direct'},
   {...saved[1],app:'C:\\Store\\2\\lib\\worker.exe'},saved[2]])
 assert.equal((await saves()).length,1)
 console.log('PASS automatic package preview without Apply, explicit desktop review, combined route and multi-path update')
 await p.evaluate(()=>{
   const s=window.state
   const row={ruleId:'main',app:s.config.rules[0].app,via:'Original',run:1,ok:true,previous:true,time:'10:11:12'}
   s.config.rules[0].route='a'
   s.history=[row]
   document.dispatchEvent(new Event('visibilitychange'))
 })
 await has('等待新连接')
 await p.evaluate(()=>{
   const s=window.state
   const row=s.history[0]
   window.targetRows=[row,{...row,app:'C:\\Old\\Studio.exe',time:'09:09:09',oldPath:true}]
   s.history=Array.from({length:100},()=>({...row,ruleId:'worker',app:s.config.rules[1].app,via:'Beta',time:'10:11:13',previous:false}))
   document.dispatchEvent(new Event('visibilitychange'))
 })
 await has('暂无握手')
 await p.locator('.rule .app').first().click()
 await has('10:11:12')
 assert.equal((await calls('daily.read')).at(-1).ruleId,'main')
 assert.equal(await p.locator('.record:not(.th)').count(),1)
 await has('换线前 · 成功')
 await has('Original')
 await click('连接')
 await has('10:11:13')
 assert.equal((await calls('daily.read')).at(-1).ruleId,undefined)
 assert.equal(await p.locator('.record:not(.th)').count(),100)
 console.log('PASS targeted history, path isolation, historical label, and return to global list')
 await click('规则')
 await p.evaluate(()=>{
   const s=window.state
   s.config.rules.push({id:'new',app:'C:\\Store\\2\\net.exe',route:'a',enabled:true,follow:'main'})
   s.activeRevision=s.revision=String(+s.revision+1)
   s.publication='pub3'
   window.emitRelease({op:'daily.auto',status:'applied',pathNotice:'Studio.exe · 新增 1 个助手。'})
 })
 await has('Studio.exe · 新增 1 个助手。')
 const linked=p.locator('.rule .app[data-linked=true]')
 await linked.waitFor()
 assert.equal(await linked.count(),1)
 assert.equal(await linked.locator('small').count(),0)
 const ruleNames=()=>p.locator('.rule .identity strong').allInnerTexts()
 assert.deepEqual(await ruleNames(),['Studio.exe','net.exe','worker.exe','Desk.exe'])
 const indent=await p.locator('.rule .identity').evaluateAll(labels=>labels.map(el=>el.getBoundingClientRect().left))
 assert(indent[1]>indent[0] && indent[2]===indent[0],'indent only the confirmed helper')
 const fold=p.locator('.fold')
 const count=p.locator('.foldCount')
 assert.equal(await count.count(),0)
 const icon=await p.locator('.rule .appIcon').first().boundingBox()
 const arrow=await fold.boundingBox()
 assert(arrow.x+arrow.width<=icon.x,'fold precedes the app icon')
 await fold.click()
 await linked.waitFor({state:'detached'})
 assert.equal(await count.innerText(),'+1')
 assert.deepEqual(await ruleNames(),['Studio.exe','worker.exe','Desk.exe'])
 assert.equal(await p.evaluate(()=>window.winfluxPending),false)
 await p.keyboard.press('Control+f')
 const find=p.getByRole('textbox',{name:'搜索规则'})
 assert.ok(await find.evaluate(el=>el===document.activeElement))
 await find.fill('net.exe')
 await linked.waitFor()
 await p.waitForFunction(()=>document.querySelectorAll('.rule .identity').length===2)
 assert.deepEqual(await ruleNames(),['Studio.exe','net.exe'])
 await find.press('Escape')
 await linked.waitFor({state:'detached'})
 assert.equal(await fold.getAttribute('aria-expanded'),'false')
 await click('概览')
 await p.locator('.tile').first().click()
 await linked.waitFor()
 await p.locator('.ruleIdentity[data-locate]').waitFor()
 await fold.click()
 await linked.waitFor({state:'detached'})
 await click('概览');await click('规则')
 assert.equal(await fold.getAttribute('aria-expanded'),'false')
 await count.click()
 await linked.waitFor()
 assert.equal(await count.count(),0)
 assert(await fold.evaluate(el=>el===document.activeElement),'count restores focus to the group toggle')
 await fold.press('Space')
 await linked.waitFor({state:'detached'})
 await fold.press('Enter')
 await linked.waitFor()
 await idle()
 assert.equal((await calls('daily.apply')).length,1)
 assert.equal(await p.locator('.decision').count(),0)
 const selectRoute=async (i,label)=>{
   await p.locator('.routeChoice [role=combobox]').nth(i).click()
   await p.getByRole('option',{name:label,exact:true}).click()
 }
 const toggleHelper=p.locator('.rule [role=switch]').nth(1)
 await toggleHelper.click()
 await has('跟随 Studio.exe → 独立规则')
 await toggleHelper.click()
 await linked.waitFor()
 assert.equal(await p.locator('.decision').count(),0)
 await selectRoute(1,'阻止')
 await selectRoute(1,'Alpha')
 assert.equal(await linked.count(),1)
 assert.equal(await p.locator('.decision').count(),0)
 assert.equal((await calls('daily.apply')).length,1)
 await selectRoute(0,'直连');await has('应用 2 项更改')
 assert.equal(await p.evaluate(()=>window.winfluxPending),true)
 assert.equal((await calls('daily.apply')).length,1)
 assert.equal(await p.getByText('待应用',{exact:true}).count(),2)
 await click('撤销');await idle()
 await p.locator('.removeRule').first().click();await has('同时删除 1 个跟随助手的规则')
 await click('确认删除');await has('应用 2 项更改')
 await click('撤销');await idle()
 await selectRoute(1,'阻止');await has('应用 1 项更改')
 assert.equal(await linked.count(),0,'a manually overridden helper is independent')
 await selectRoute(0,'直连');await has('应用 2 项更改')
 await p.evaluate(()=>window.state.different=true)
 await click('应用 2 项更改');await idle()
 const manual=(await calls('daily.apply')).at(-1).config.rules
 assert.equal(manual[0].route,'direct')
 assert.equal(manual[1].route,'block')
 assert.equal(manual[3].route,'block')
 assert.equal(manual[3].follow,undefined)
 console.log('PASS auto notice and refresh, explicit preferences, one manual draft for linked rules and deletion')
 await p.evaluate(()=>{
   window.unreadPathNotice='Studio.exe · 已更新 2 个程序路径，新增 1 个助手。'
   document.dispatchEvent(new Event('visibilitychange'))
 })
 await has('Studio.exe · 已更新 2 个程序路径，新增 1 个助手。')
 await p.locator('.toast').waitFor({state:'detached'})
 await click('概览')
 await p.evaluate(()=>document.dispatchEvent(new Event('visibilitychange')))
 await p.waitForTimeout(250)
 assert.equal(await p.locator('.toast').count(),0)
 console.log('PASS one unread tray summary on restore, no repeat on refresh')
 assert.deepEqual(errors,[])
 console.log('PASS bounded clear, startup self-check, invalid path at Start and Apply, retries and retained draft, stop unverified, opt-in start once')
}).catch(e=>{console.error(e);process.exitCode=1})
