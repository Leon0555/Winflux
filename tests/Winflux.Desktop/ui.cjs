const {renderer,mockHost,url,results}=require('./renderer.cjs')
const path=require('node:path'),fs=require('node:fs'),assert=require('node:assert/strict')

renderer(async(p,errors)=>{
 await mockHost(p)
 fs.mkdirSync(results,{recursive:true})
 await p.addInitScript(()=>{
   const apps=['Microsoft Edge','Firefox','Windows Terminal','Visual Studio Code','Teams','Slack']
   const catalog=apps.map((name,i)=>({name,path:'C:\\Example\\'+name+'.exe',running:i<3}))
   const sample={
     state:'Running',phase:'Confirmed',runId:'running',activeRevision:'5',publication:'pub',revision:'5',
     driverCode:null,applied:0,different:false,recordsAvailable:true,
     config:{
       proxies:[
         {id:'office',name:'办公代理',protocol:'SOCKS5',address:'192.0.2.10',port:'1080'},
         {id:'backup',name:'备用代理',protocol:'HTTP',address:'proxy.example',port:'7890'}
       ],
       rules:catalog.slice(0,3).map(({name,path},i)=>({app:path,name,id:'r'+i,route:['office','backup','direct'][i],enabled:true}))
     },
     history:[
       {ruleId:'r0',app:catalog[0].path,via:'办公代理',time:'14:35:09',run:1,ok:true},
       {ruleId:'r1',app:catalog[1].path,via:'备用代理',time:'14:34:27',run:1,ok:true},
       {ruleId:'r0',app:catalog[0].path,via:'办公代理',time:'11:02:39',run:0,ok:true}
     ]
   }
   const state=JSON.parse(sessionStorage.getItem('response'))??sample
   window.handleMessage=msg=>{
     window.messages.push(msg)
     const emit=window.emitHost
     setTimeout(()=>{
       if(msg.op==='daily.read'){
         const data=msg.ruleId?{...state,historyRuleId:msg.ruleId,history:state.history.filter(h=>h.ruleId===msg.ruleId)}:state
         emit({op:'daily.snapshot',data})
       }
       if(msg.op==='catalog')emit({op:'catalog',rows:catalog})
       if(msg.op==='daily.start'||msg.op==='daily.stop'){
         const on=msg.op==='daily.start'
         Object.assign(state,{state:on?'Running':'Stopped',phase:on?'Confirmed':'None',runId:on?'run':null,publication:on?'pub':null,activeRevision:on?state.revision:null})
         emit({op:'daily.result',requestId:msg.requestId,status:on?'started':'stopped',view:state})
       }
       if(msg.op==='daily.apply'){
         const previous=state.config
         const route=(c,app)=>{const rule=c.rules.find(r=>r.app===app);return JSON.stringify([rule,c.proxies.find(p=>p.id===rule?.route)])}
         state.config=msg.config
         state.revision=state.activeRevision=String(+state.revision+1)
         state.publication='pub'+state.revision
         state.history=state.history.map(h=>route(previous,h.app)!==route(msg.config,h.app)?{...h,previous:true}:h)
         sessionStorage.setItem('response',JSON.stringify(state))
         emit({op:'daily.result',requestId:msg.requestId,status:'applied',view:state})
       }
     },10)
   }
   window.replaceRules=config=>sessionStorage.setItem('response',JSON.stringify({...sample,config,history:[]}))
 })
 await p.goto(url+'?test=1&bench')
 await p.waitForFunction(()=>window.paints===1)
 assert.equal(await p.locator('main').getAttribute('data-source'),'service')
 assert.equal(await p.locator('.dragArea').innerText(),'')
 assert(!/模拟|Lab|体验版/.test(await p.locator('body').innerText()))
 assert.deepEqual(await p.evaluate(()=>window.styleCalls[0]),{dark:false,edge:'18',language:'zh-CN'})
 const settle=()=>p.evaluate(async()=>{
   await new Promise(requestAnimationFrame)
   await Promise.allSettled(document.getAnimations().filter(a=>a.effect.getTiming().iterations!==Infinity).map(a=>a.finished))
 })
 const snapshot=async()=>console.log((await p.locator('body').ariaSnapshot()).slice(-1450))
 const shot=async name=>{
   await p.evaluate(()=>document.fonts.ready)
   await settle()
   await p.waitForFunction(()=>{
     const mark=document.querySelector('.nav[aria-current] .selection')
     return !!mark&&Math.abs(mark.getBoundingClientRect().top-mark.parentNode.getBoundingClientRect().top)<.5
   })
   await p.screenshot({path:path.join(results,name+'.png'),animations:'disabled',caret:'hide'})
 }
 try{
 const role=(role,name)=>p.getByRole(role,{name,exact:true})
 const click=async label=>role('button',label).last().click()
 const choose=async (label,option)=>{await role('combobox',label).click();await role('option',option).click()}
 const has=async text=>p.getByText(text,{exact:false}).first().waitFor({state:'visible'})
 const safe=async()=>{assert(await p.evaluate(()=>document.documentElement.scrollWidth<=innerWidth && document.querySelector('main').scrollWidth<=document.querySelector('main').clientWidth+1))}
 const layout=()=>p.locator('main .hero,main .heading,main .tiles,main .panel').evaluateAll(els=>els.map(el=>{const r=el.getBoundingClientRect();return [r.left,r.top,r.width,r.height]}))
 await p.locator('html[data-palette=sunset][data-scheme=light]').waitFor()
 await p.locator('.tile').first().waitFor()
 await settle()
 const radius=selector=>p.locator(selector).first().evaluate(el=>getComputedStyle(el).borderRadius)
 assert.equal(await radius('.shell'),'18px')
 assert.equal(await radius('aside'),'16px')
 assert.equal(await radius('.tile'),'14px')
 assert.equal(await radius('.power'),'50%')
 await p.evaluate(()=>window.resizeHost({shaped:false}))
 assert.equal(await radius('.shell'),'0px')
 await p.evaluate(()=>window.resizeHost({shaped:true}))
 assert.equal(await radius('.shell'),'18px')
 // Navigation must keep the viewport stationary with either motion preference.
 for(const reducedMotion of ['no-preference','reduce']){
   await p.emulateMedia({reducedMotion})
   const overflow=await p.evaluate(async()=>{
     let extra=0
     for(const name of ['规则','代理','连接','设置','概览']){
       document.querySelector('[data-page="'+name+'"]').click()
       const until=performance.now()+220
       do{
         await new Promise(requestAnimationFrame)
         const root=document.scrollingElement
         extra=Math.max(extra,root.scrollHeight-root.clientHeight,innerWidth-root.clientWidth)
       }while(performance.now()<until)
     }
     return extra
   })
   assert.equal(overflow,0,'temporary scrollbar during navigation '+reducedMotion)
   const navigation=await p.evaluate(()=>{
     const selected=document.querySelector('aside [aria-current]')
     const marks=document.querySelectorAll('aside .selection')
     return [marks.length,selected.contains(marks[0]),
       document.querySelector('.hero.live .graphic').getAnimations({subtree:true}).filter(a=>a.effect.getTiming().iterations===Infinity).length]
   })
   assert.deepEqual(navigation,[1,true,reducedMotion==='reduce'?0:2])
 }
 await p.emulateMedia({reducedMotion:'no-preference'})
 const status=p.locator('.runStatus')
 const expectStatus=async(name)=>{
   assert.equal(await status.textContent(),name)
   assert(await status.evaluate(b=>b.scrollWidth<=b.clientWidth && b.getBoundingClientRect().bottom<=b.nextElementSibling.getBoundingClientRect().top))
 }
 const viaOverview=async()=>{
   await status.press('Enter')
   await role('heading','概览').waitFor()
 }
 await expectStatus('代理已启动')
 for(const name of ['概览','规则','代理','连接','设置']){
   await click(name);await safe();await settle()
   const type=await p.evaluate(()=>{
     const font=node=>parseFloat(getComputedStyle(node).fontSize)
     const center=node=>{const box=node.getBoundingClientRect();return box.top+box.height/2}
     const heading=document.querySelector('main h1')
     return {
       titles:[font(heading),font(document.querySelector('.brand span'))],
       sections:Array.from(document.querySelectorAll('.heading h2'),font),
       status:Array.from(document.querySelectorAll('.heroInfo h2'),font),
       alignment:['.brand span','.brand img'].map(s=>center(heading)-center(document.querySelector(s)))
     }
   })
   assert.deepEqual(type.titles,[24,24])
   assert.deepEqual(type.status,name==='概览'?[20]:[])
   assert(type.sections.every(size=>size===17))
   assert(type.alignment.every(offset=>Math.abs(offset-1)<.5),JSON.stringify(type))
   assert.equal(await p.locator('main .power').count(),name==='概览'?1:0)
   assert.equal(await p.locator('header').getByText(/代理已|启动代理|停止代理|模拟数据/).count(),0)
   if(name==='规则'||name==='代理')await p.locator('header').getByRole('button',{name:name==='规则'?'添加应用':'添加代理'}).waitFor()
   if(name==='连接'){
      await p.locator('header').getByRole('textbox',{name:'搜索应用'}).waitFor()
      await p.locator('header').getByRole('switch',{name:'仅本次运行'}).waitFor()
   }
 }
 await viaOverview();await expectStatus('代理已启动')
 console.log('PASS page headers and overview navigation without toggling the proxy')
 await click('规则')
 await role('combobox','Microsoft Edge 线路').click()
 await shot('route-menu')
 await p.keyboard.press('Escape')
 for(const [width,height] of [[890,556],[960,556],[961,556],[1001,680],[1190,743],[1502,869],[1910,1043]]){
   await p.setViewportSize({width,height});await safe()
   await p.waitForFunction(value=>document.querySelector('aside').clientWidth===value,width<=960?64:187)
   assert(await p.locator('aside [data-page]').evaluateAll(buttons=>buttons.every(b=>{
     const box=b.getBoundingClientRect(),icon=b.querySelector('svg').getBoundingClientRect()
     return b.title.startsWith(b.dataset.page) && (innerWidth>960 || Math.abs(box.left+box.width/2-icon.left-icon.width/2)<1)
   })))
   const card=await p.locator('aside').evaluate(el=>{
     const box=el.getBoundingClientRect()
     return [box.left,box.top,innerHeight-box.bottom,getComputedStyle(el).borderRadius,
       el.scrollHeight<=el.clientHeight,el.scrollWidth<=el.clientWidth,
       el.lastElementChild.getBoundingClientRect().bottom<box.bottom]
   })
   assert.deepEqual(card,[12,12,12,'16px',true,true,true],'sidebar inset and content at '+width)
   const sizes=await p.locator('.routeChoice').evaluateAll(nodes=>nodes.map(n=>[n.clientWidth,n.scrollWidth,Math.round(n.getBoundingClientRect().x)]))
   console.log('route widths',width,sizes[0])
   assert(sizes.length===3&&sizes.every(([w,sw,x])=>160<=w&&w<=232&&sw<=w+1&&x===sizes[0][2]))
   const inlineTimes=await p.locator('.ruleStatus .result time').evaluateAll(times=>times.map(t=>{
     const label=t.previousElementSibling.getBoundingClientRect(),time=t.getBoundingClientRect()
     const cell=t.closest('.ruleStatus')
     return time.left>label.right&&Math.abs(time.top-label.top)<2&&cell.scrollWidth<=cell.clientWidth+1
   }))
   assert(inlineTimes.length===2&&inlineTimes.every(Boolean),'握手时间应在状态右侧完整显示')
 }
 await p.setViewportSize({width:884,height:561})
 const rail=p.locator('.railToggle')
 const checkRail=async open=>{
   const toggle=role('button',open?'收起侧栏':'展开侧栏')
   await toggle.waitFor()
   await settle()
   assert.equal(await toggle.getAttribute('aria-expanded'),String(open))
   assert.equal(await p.locator('aside').evaluate(el=>el.clientWidth),open?187:64)
   const a=await toggle.boundingBox(),b=await role('button','设置').boundingBox()
   assert(open?b.x+b.width<=a.x&&Math.abs(a.y+a.height/2-b.y-b.height/2)<1:a.y+a.height<=b.y)
 }
 await checkRail(false)
 await rail.click()
 await checkRail(true)
 await click('设置')
 await checkRail(true)
 await rail.press('Enter')
 await checkRail(false)
 await p.setViewportSize({width:1190,height:743})
 await checkRail(true)
 await rail.click()
 await checkRail(false)
 await rail.press('Space')
 await checkRail(true)
 await p.setViewportSize({width:884,height:561})
 await checkRail(false)
 console.log('PASS bottom rail toggle, position, navigation, keyboard and width changes')
 await click('代理')
 await safe()
 assert.deepEqual(await p.locator('.proxy.th span').allTextContents(),['名称','协议','地址','测试结果','操作'])
 assert.deepEqual(await p.locator('.proxy .protocol').allTextContents(),['SOCKS5','HTTP'])
 assert(await p.locator('.proxy .protocol').evaluateAll(ns=>ns.every(el=>el.clientWidth>=el.scrollWidth)))
 await shot('compact-proxies')
 await click('概览')
 const power=p.locator('button.power')
 assert.equal(await role('button','停止代理').count(),1)
 const ribbons=p.locator('.graphic svg')
 await ribbons.evaluateAll(nodes=>nodes.forEach(svg=>svg.getAnimations()[0].currentTime=8200))
 await power.press('Space')
 await has('代理未启动')
 const phases=()=>ribbons.evaluateAll(nodes=>nodes.map(svg=>svg.getAnimations()[0].currentTime))
 await p.waitForTimeout(100)
 const stopped=await phases()
 assert.equal(stopped.length,2)
 assert(stopped.every(time=>time>=8200))
 await p.waitForTimeout(100)
 assert.deepEqual(await phases(),stopped)
 await power.click();await has('代理已启动')
 await p.waitForTimeout(160)
 assert((await phases()).every((time,i)=>time>stopped[i]))
 await power.click();await has('代理未启动')
 assert.equal(await p.getByText('启动代理后生效',{exact:true}).count(),3)
 await click('规则')
 assert.equal(await p.getByText('启动代理后生效',{exact:true}).count(),3)
 await click('概览');await power.press('Enter');await has('代理已启动')
 await power.click();await has('代理未启动');await power.click();await has('代理已启动')
 await click('规则');await settle()
 const changeRoute=()=>choose('Microsoft Edge 线路','备用代理')
 const baseRules=await layout()
 await changeRoute();await has('应用 1 项更改');await p.waitForTimeout(300);await shot('pending')
 assert.deepEqual(await layout(),baseRules)
 await click('撤销');assert.deepEqual(await layout(),baseRules)
 assert.equal(await p.locator('.decision').count(),0)
 await changeRoute();await click('应用 1 项更改');await has('已应用，新连接使用新规则')
 await p.locator('.rule:not(.th)').filter({hasText:'Microsoft Edge'}).getByText('等待新连接',{exact:true}).waitFor()
 await click('Microsoft Edge');await has('换线前')
 const rows=await p.locator('.record:not(.th)').allTextContents()
 assert(rows[0].includes('办公代理')&&rows[0].includes('换线前'))
 console.log('PASS apply, rollback and historical labels')
 await p.evaluate(()=>sessionStorage.removeItem('response'))
 await p.reload()
 await p.waitForFunction(()=>window.paints===1)
 await p.setViewportSize({width:1184,height:741})
 await click('设置');await click('系统')
 await p.emulateMedia({colorScheme:'dark'});await p.locator('html[data-scheme=dark]').waitFor()
 await p.emulateMedia({colorScheme:'light'});await p.locator('html[data-scheme=light]').waitFor()
 await click('浅色')
 await click('规则');await click('添加应用');await p.locator('.candidate:not(:has(:disabled))').first().click()
 await role('textbox','搜索应用或路径').fill('Teams');await p.locator('.candidate').first().click()
 await click('已选 2');await settle();await shot('picker')
 assert.equal(await p.locator('.candidate').count(),2)
 assert(await p.locator('dialog').evaluate(d=>d.querySelector('footer').getBoundingClientRect().bottom<=d.getBoundingClientRect().bottom))
 await click('添加 2 条规则');await has('应用 2 项更改');await click('撤销')
 console.log('PASS batch select, search, disabled duplicates and system theme')
 for(const [id,title] of [['ocean','海洋'],['sunset','落日']]){
  for(const [mode,text] of [['dark','深色'],['light','浅色']]){
   await click('设置');await click(text);await click(title);await click('概览')
   await p.locator('html[data-palette='+id+'][data-scheme='+mode+']').waitFor()
   await p.mouse.move(1,1);await p.locator('.toast').waitFor({state:'hidden',timeout:4000})
   await safe();await settle()
   assert(await p.locator('.brand img').evaluate(i=>i.naturalWidth>0))
   {
    const colors=await p.evaluate(()=>{
     const color=sel=>getComputedStyle(document.querySelector(sel))[sel==='.power'?'backgroundColor':'color']
     return ['.power','.appIcon.generic svg','.tile b svg','.path svg','aside button[aria-current] svg','.result.ok'].map(color)
    })
    assert.deepEqual(colors.slice(0,5).map(c=>c.match(/\d+/g).map(Number)).map(([r,g,b])=>id==='sunset'?r>g&&g>b:b>g&&g>r),Array(5).fill(true))
    assert.notEqual(colors[0],colors[5])
    assert.equal(await p.locator('.brand img').getAttribute('src'),'./marks/tide.svg')
    console.log('PASS themed glyphs and distinct success status',id,mode)
   }
   await shot(id+'-'+mode)
   {
     for(const [page,file] of [['代理','proxies'],['连接','connections']]){
       await click(page);await safe();await p.mouse.move(1,1);await shot(id+'-'+mode+'-'+file)
     }
   }
   await click('规则');await safe();await settle();await shot(id+'-'+mode+'-rules')
   const onColor=id==='ocean'?(mode==='light'?'rgb(26, 96, 189)':'rgb(128, 183, 255)'):(mode==='light'?'rgb(192, 68, 23)':'rgb(255, 152, 103)')
   for(const sel of ['header .astryx-button','.rule .astryx-switch']){
     assert.equal(await p.locator(sel).first().evaluate(el=>getComputedStyle(el).backgroundColor),onColor,sel+' '+id+' '+mode)
   }
   await click('设置');await safe();await shot(id+'-'+mode+'-settings')
   await click('规则');await click('添加应用');await p.waitForTimeout(250);await shot(id+'-'+mode+'-picker');await click('取消')
  }
 }
 await p.goto(url)
 await click('设置');await click('浅色');await click('海洋')
 const bg=selector=>p.locator(selector).first().evaluate(el=>getComputedStyle(el).backgroundColor)
 for(const [id,title,rail,card] of [
   ['ocean','海洋','rgb(239, 244, 249)','rgb(248, 248, 249)'],
   ['sunset','落日','rgb(245, 245, 246)','rgb(248, 248, 249)']
 ]){
   await click(title)
   await safe()
   await p.reload()
   await p.locator('html[data-palette='+id+']').waitFor()
   await click('设置')
   assert.equal(await role('button',title).getAttribute('aria-pressed'),'true')
   await click('概览')
   assert.equal(await bg('.shell'),'rgb(255, 255, 255)')
   assert.equal(await bg('aside'),rail)
   for(const selector of ['.hero','.tile','.panel'])assert.equal(await bg(selector),card)
   for(const page of ['规则','代理','连接','设置']){
     await click(page)
     assert.equal(await bg('.panel'),card)
   }
 }
 console.log('PASS white canvas, rail and panels across all pages, 2 light themes after reload')
 await click('设置');await click('海洋');await click('系统')
 await p.emulateMedia({colorScheme:'dark'});await p.reload();await p.locator('html[data-palette=ocean][data-scheme=dark]').waitFor()
 await p.emulateMedia({colorScheme:'light'});await p.locator('html[data-palette=ocean][data-scheme=light]').waitFor()
 await click('设置');await click('落日');await p.reload()
 await p.locator('html[data-palette=sunset]').waitFor()
 console.log('PASS palette change / restart / all four overview and rule previews')
 await click('概览')
 await click('代理');await click('编辑办公代理')
 const longName='上海工作室海外开发环境备用线路-东南亚-1234567890'
 await role('textbox','名称').fill(longName);await click('完成')
 await click('规则')
 for(const width of [890,1502]){
   await p.setViewportSize({width,height:650})
   await safe()
   const choice=p.locator('.routeChoice').first()
   assert.equal(await choice.getAttribute('title'),longName)
   assert(await choice.evaluate(x=>x.scrollWidth<=x.clientWidth+1))
   await shot('long-'+width)
 }
 console.log('PASS long route name / full tooltip')
 await p.setViewportSize({width:884,height:561})
 await p.evaluate(()=>{
   window.replaceRules({
     proxies:[{id:'office',name:'办公代理',protocol:'HTTP',address:'192.0.2.1',port:'7890'},{id:'spare',name:'空闲代理',protocol:'SOCKS5',address:'192.0.2.2',port:'1080'}],
     rules:Array.from({length:18},(_,i)=>({app:'App'+(i+1),id:'test'+i,route:'office',enabled:true}))
   })
 })
 await p.reload();await p.waitForFunction(()=>window.paints===1);await click('规则');await settle()
 await p.locator('.pageBody').evaluate(e=>{e.scrollTop=e.scrollHeight})
 const last=p.locator('.rule:not(.th)').last()
 const bottom=await last.boundingBox()
 await role('switch','App18 启用').click()
 await has('应用 1 项更改')
 await shot('long-pending')
 const header=await p.locator('.rule.th').boundingBox()
 assert(Math.abs(header.y-(await p.locator('.pageBody').boundingBox()).y)<1)
 assert.deepEqual(await last.boundingBox(),bottom)
 assert(bottom.y+bottom.height<=(await p.locator('.decision').boundingBox()).y)
 await click('撤销')
 assert.deepEqual(await last.boundingBox(),bottom)
 await click('代理')
 const markers=()=>p.locator('aside [data-page]:has(i)').evaluateAll(buttons=>buttons.map(b=>b.dataset.page))
 await click('编辑空闲代理');await role('textbox','端口').fill('9001');await click('完成')
 assert.deepEqual(await markers(),['代理'])
 assert.equal(await p.locator('.proxy[data-pending=true]').count(),1)
 await click('规则');await role('switch','App1 启用').click()
 assert.deepEqual(await markers(),['规则','代理'])
 await click('撤销');await click('代理')
 await click('编辑办公代理');await role('textbox','端口').fill('9002');await click('完成')
 await has('影响 18 个应用')
 const summary=p.locator('.summary')
 await summary.hover()
 assert.equal(await summary.locator('.affected,[role=tooltip],[title]').count(),0)
 assert(!(await summary.innerText()).includes('App1'))
 await click('撤销')
 await click('编辑办公代理');await click('删除代理');await has('代理仍被引用');await click('返回编辑');await click('取消')
 await click('编辑空闲代理');await click('删除代理');await click('取消');await click('删除代理');await click('确认删除')
 await has('删除代理「空闲代理」');await click('撤销')
 await click('规则');await click('删除规则 App1');await click('取消')
 await click('删除规则 App1');await shot('delete-confirm');await click('确认删除')
 await has('删除规则「App1」');await click('应用 1 项更改');await has('已应用，新连接使用新规则')
 await p.reload();await p.waitForFunction(()=>window.paints===1);await click('规则');await settle()
 assert.equal(await p.locator('.rule:not(.th)').count(),17)
 assert.equal(await role('button','删除规则 App1').count(),0)
 console.log('PASS stable layout, last row, protected proxy, undo, deletion + reload')
 const paths=['C:\\Example\\Edge\\Application\\msedge.exe','C:\\Example\\Edge\\Application\\159.0.44\\msedge.exe']
 await p.evaluate(paths=>{
   const config=JSON.parse(sessionStorage.getItem('response')).config
   config.rules=paths.map((app,i)=>({app,id:'edge'+i,route:'office',enabled:true}))
   window.replaceRules(config)
 },paths)
 await p.reload();await p.waitForFunction(()=>window.paints===1);await click('规则');await settle()
 assert.equal(await p.locator('.identity small').count(),0)
 for(const [i,path] of paths.entries()){
   await p.locator('.rule .app').nth(i).hover()
   assert.equal(await p.locator('[role=tooltip]:visible').innerText(),path)
   await p.locator('.removeRule').nth(i).click()
   assert.equal(await p.locator('dialog .oldPath').innerText(),path)
   await click('取消')
 }
 console.log('PASS duplicate names and exact delete paths')
 }catch(e){await snapshot();await shot('failed-check');throw e}
 assert.deepEqual(errors,[])
}).catch(e=>{console.error(e);process.exitCode=1})
