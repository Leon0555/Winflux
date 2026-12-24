const {renderer,mockHost,url,results}=require('./renderer.cjs')
const assert=require('node:assert/strict')
const fs=require('node:fs'),path=require('node:path')

renderer(async(p,errors)=>{
 fs.mkdirSync(results,{recursive:true})
 const button=name=>p.getByRole('button',{name,exact:true}).last()
 const click=name=>button(name).click()
 const has=name=>p.getByText(name,{exact:false}).first().waitFor()
 const text=name=>p.getByRole('textbox',{name,exact:true})
 const idle=()=>p.waitForFunction(()=>window.winfluxPending===false)
 const calls=op=>p.evaluate(op=>window.messages.filter(m=>m.op===op),op)
 const shot=async name=>p.screenshot({path:path.join(results,name+'.png'),animations:'disabled',caret:'hide'})
 await p.goto(url+'?test=1&bench')
 await has('状态未知')
 assert.equal(await p.locator('main').getAttribute('data-source'),'unavailable')
 assert(await p.locator('.power').isDisabled())
 assert(!/模拟|已启动|已停止|代理未启动|Lab/.test(await p.locator('body').innerText()))
 console.log('PASS unavailable bridge cannot load a fallback session or report an idle proxy')

 await mockHost(p)
 await p.addInitScript(()=>{
   const mode=sessionStorage.getItem('profile')||'first'
   const running=mode==='running'
   const canvas=document.createElement('canvas')
   canvas.width=canvas.height=30
   const pen=canvas.getContext('2d')
   pen.fillStyle='#1a60bd'
   pen.beginPath();pen.roundRect(1,1,28,28,7);pen.fill()
   pen.fillStyle='#fff'
   pen.fillRect(8,9,14,12)
   pen.fillStyle='#1a60bd'
   pen.fillRect(10,13,10,6)
   const icon=canvas.toDataURL()
   const owner='C:\\Example\\Owner.exe'
   const worker='C:\\Example\\Worker.exe'
   const candidates=Array.from({length:1024},(_,i)=>{
     const name='应用 '+String(i+1).padStart(4,'0')
     return {name,path:'C:\\Example\\'+name+'.exe',running:i<32,icon:i<12?icon:null}
   })
   const config={
     proxies:[{id:'a',name:'A',protocol:'HTTPS',address:'route.example',port:'443',auth:'A'.repeat(64)}],
     rules:[
       {id:'main',app:owner,route:'a',enabled:true},
       {id:'worker',app:worker,route:'a',enabled:true,follow:'main'},
       ...candidates.slice(0,30).map(({path},i)=>({id:'r'+i,app:path,route:'direct',enabled:true}))
     ]
   }
   const record={ruleId:'main',app:owner,via:'A',time:'07:02:31',run:running?1:0,ok:true}
   const state={
     revision:mode==='first'?'0':'8',state:running?'Running':'Stopped',runId:running?'run':null,
     phase:running?'Confirmed':'None',activeRevision:running?'8':null,publication:running?'pub':null,
     applied:0,stopPending:false,driverCode:null,different:false,recordsAvailable:true,
     config:mode==='first'?{rules:[],proxies:[]}:config,history:mode==='first'?[]:[record]
   }
   window.handleMessage=msg=>{
     window.messages.push(msg)
     const {op}=msg, emit=window.emitHost
     const snapshot=()=>emit({op:'daily.snapshot',data:msg.ruleId?{...state,historyRuleId:msg.ruleId}:state})
     if(op==='daily.read')setTimeout(snapshot,20)
     if(op==='catalog')emit({op,rows:candidates})
     if(op==='browse')emit({op,rows:[{name:'浏览的文件',path:'C:\\Example\\Browse.exe',running:false,icon}]})
     if(op==='drop')emit({op,rows:[{name:'快捷方式目标',path:'C:\\Example\\Drop.exe',running:false,icon}],skipped:1})
     if(op==='restore')emit({op,rows:msg.paths.map(path=>({path,name:path,running:false,icon})),unresolved:[]})
     if(op==='daily.save'){
       state.config=msg.config
       state.revision='1'
       setTimeout(()=>emit({op:'daily.result',requestId:msg.requestId,status:'saved',revision:'1'}),35)
     }
     if(op==='daily.apply'){
       emit({op:'daily.result',requestId:'other',status:'applied',view:state})
       window.finishApply=()=>{
         Object.assign(state,{phase:'Unknown',operation:'op9'})
         emit({op:'daily.result',requestId:msg.requestId,status:'uncertain',operation:'op9',view:state})
       }
       window.confirmApply=()=>{
         Object.assign(state,{phase:'Confirmed',operation:'op9',revision:'9',activeRevision:'9',publication:'pub9',config:msg.config})
         emit({op:'daily.auto',status:'applied'})
       }
     }
   }
 })
 // A hidden Electron window may get no animation frames until it is shown.
 // Keep timers and the real service reply running, then restore normal frames.
 await p.addInitScript(()=>{
   if(!location.search.includes('noFrames'))return
   window.requestAnimationFrame=()=>0
 })
 await p.goto(url+'?noFrames')
 await p.waitForFunction(()=>window.paints===1,null,{polling:25,timeout:1800})
 assert.equal(await p.evaluate(()=>document.documentElement.dataset.ready),'true')
 assert.equal((await calls('daily.read')).length,1)
 await p.goto(url)
 await p.waitForFunction(()=>window.paints===1)
 await has('尚未配置规则')
 assert(await button('启动代理').isDisabled())
 await shot('empty-overview')
 await click('规则');await has('创建第一条规则')
 const emptyHeight=await p.locator('.rule.empty').evaluate(el=>el.offsetHeight)
 assert.equal(emptyHeight,72)
 await click('添加应用');await has('确认代理范围');await shot('first-consent')
 await click('取消');await idle()
 assert.equal((await calls('daily.save')).length,0)
 await click('添加应用');await click('确认并继续')
 await p.waitForFunction(()=>document.querySelectorAll('.candidate').length===1024)
 assert.equal(await p.evaluate(()=>window.winfluxPending),true)
 await shot('catalog-1024')
 await text('搜索应用或路径').fill('1024')
 await p.waitForFunction(()=>document.querySelectorAll('.candidate').length===1)
 await p.locator('.candidate input').press('Space')
 await click('浏览文件')
 await has('已选 2')
 await p.locator('.picker').evaluate(el=>{
   const dataTransfer=new DataTransfer()
   for(const name of ['selection.lnk','invalid.txt'])dataTransfer.items.add(new File([],name))
   for(const type of ['dragover','drop'])el.dispatchEvent(new DragEvent(type,{bubbles:true,cancelable:true,dataTransfer}))
 })
 await has('已选 3');await has('已跳过重复项')
 assert.deepEqual((await calls('drop'))[0].files,['selection.lnk','invalid.txt'])
 await shot('picker-drop')
 await click('添加 3 条规则');await idle()
 const [save]=await calls('daily.save')
 assert(save.confirmed)
 assert.deepEqual(save.config.rules.map(r=>r.app),['C:\\Example\\应用 1024.exe','C:\\Example\\Browse.exe','C:\\Example\\Drop.exe'])
 assert(save.config.rules.every(r=>r.route==='direct'&&r.id))
 await p.waitForFunction(()=>document.querySelectorAll('.rule .realIcon').length===3)
 assert.equal(await p.locator('.rule:not(.th)').first().evaluate(el=>el.offsetHeight),emptyHeight)
 await click('添加应用');await button('浏览文件').waitFor()
 assert.equal(await button('确认并继续').count(),0)
 await click('取消');await idle()
 console.log('PASS first consent from Rules, 1024 apps, keyboard search, browse, file drop, paths, restored PNGs and autosave')

 await p.evaluate(()=>sessionStorage.setItem('profile','running'))
 await p.reload()
 await p.waitForFunction(()=>window.paints===1)
 await p.keyboard.press('Control+b')
 await p.waitForFunction(()=>document.querySelector('aside').clientWidth===187)
 await click('规则')
 await p.waitForFunction(()=>document.querySelectorAll('.rule .app').length===32)
 await p.locator('.fold').click()
 await p.locator('.rule [data-linked=true]').waitFor({state:'detached'})
 await p.keyboard.press('Control+f')
 await text('搜索规则').fill('Owner.exe')
 await p.locator('.rule .app').first().click()
 await has('07:02:31')
 await p.getByRole('switch',{name:'仅本次运行'}).click()
 await idle()
 const saved=await p.evaluate(()=>JSON.parse(sessionStorage.getItem('host-session')))
 assert.deepEqual(saved,{page:'连接',manualRail:true,filter:{path:'C:\\Example\\Owner.exe',ruleId:'main'},onlyThisRun:true,ruleQuery:'Owner.exe',collapsed:['main']})
 await p.evaluate(()=>{
   sessionStorage.setItem('profile','stopped')
   sessionStorage.setItem('reopened','1')
   sessionStorage.setItem('host-prefs',JSON.stringify({theme:'dark',palette:'blue',auto:true}))
 })
 await p.reload()
 await p.waitForFunction(()=>window.paints===1)
 await has('暂无匹配的代理握手记录')
 assert.equal(await p.locator('h1').innerText(),'连接')
 assert.equal(await p.locator('.runStatus').innerText(),'代理未启动')
 assert.equal(await p.locator('aside').evaluate(el=>el.clientWidth),187)
 assert.equal(await p.locator('html').getAttribute('data-scheme'),'dark')
 assert.equal(await p.locator('html').getAttribute('data-palette'),'ocean')
 assert.equal((await calls('daily.start')).length,0)
 assert.equal((await calls('daily.read'))[0].ruleId,'main')
 await shot('restored-history')
 await click('规则')
 assert.equal(await text('搜索规则').inputValue(),'Owner.exe')
 await text('搜索规则').press('Escape')
 assert.equal(await p.locator('.fold').getAttribute('aria-expanded'),'false')
 await p.keyboard.press('Control+,')
 await p.getByRole('heading',{name:'设置',exact:true}).waitFor()
 await click('代理');await click('编辑A');await click('更换')
 await text('账号').fill('must-stay-private')
 await p.locator('input[type=password]').fill('must-stay-private')
 assert(await p.evaluate(()=>window.winfluxPending&&!/must-stay-private|auth|route.example/.test(JSON.stringify(window.hostState))))
 await click('取消');await idle()
 assert.equal((await calls('daily.protect')).length,0)
 console.log('PASS restore page, targeted history, rail, searches, helper folds, preferences and fresh service state without re-starting')

 await p.evaluate(()=>sessionStorage.setItem('profile','running'))
 await p.reload()
 await p.waitForFunction(()=>window.paints===1)
 await click('规则')
 const ownerSwitch=p.getByRole('switch',{name:'Owner.exe 启用'})
 await ownerSwitch.click()
 await button('应用 2 项更改').waitFor()
 assert(await p.evaluate(()=>window.winfluxPending))
 await click('撤销');await idle()
 assert.equal((await calls('daily.apply')).length,0)
 await ownerSwitch.click()
 await click('应用 2 项更改')
 await p.waitForFunction(()=>typeof window.finishApply==='function')
 assert(await p.evaluate(()=>window.winfluxPending))
 assert.equal(await p.getByText('已应用，新连接使用新规则').count(),0)
 await p.evaluate(()=>window.finishApply())
 await has('正在核查运行状态，草稿已保留')
 assert(await p.evaluate(()=>window.winfluxPending))
 assert.equal(await p.getByText('已应用，新连接使用新规则').count(),0)
 await p.evaluate(()=>window.confirmApply())
 await has('已应用，新连接使用新规则');await idle()
 assert.equal(await ownerSwitch.isChecked(),false)
 assert.equal((await calls('daily.apply')).length,1)
 assert.equal((await calls('daily.save')).length,0)
 assert.deepEqual(errors,[])
 console.log('PASS 32 rules, undo, ignored foreign reply, unknown Apply retained until matching service confirmation')
}).catch(e=>{console.error(e);process.exitCode=1})
