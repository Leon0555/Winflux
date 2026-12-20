const {chromium}=require('playwright')
const path=require('node:path'),fs=require('node:fs'),assert=require('node:assert/strict')
;(async()=>{
 const browser=await chromium.launch({executablePath:'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe',headless:true,args:['--disable-background-networking']})
 try{
 const p=await browser.newPage({viewport:{width:884,height:561},locale:'zh-CN'})
 p.setDefaultTimeout(5000)
 const errors=[]
 p.on('pageerror',e=>{console.error(e.message); errors.push(e.message)})
 p.on('console',msg=>{if(msg.type()==='error')console.log(msg.text().slice(0,155))})
 const dir=path.resolve(__dirname,'../../src/Winflux.Desktop/frontend',process.argv.includes('--installed')?'dist-installed':'dist')
 await p.route('**/*',r=>{
 const u=new URL(r.request().url()),file=path.resolve(dir,'.'+u.pathname)
 if(u.origin!=='https://winflux.test'||!file.startsWith(dir+path.sep)||!fs.existsSync(file))return r.abort()
 return r.fulfill({path:file})
 })
 // All data below are fixtures. This browser never opens a Windows pipe.
 await p.addInitScript(()=>{
   const listeners=new Set()
   window.winfluxReadOnly=true
   window.winfluxEditor=true
   window.state={revision:'0',state:'Stopped',phase:'None',driverCode:null,different:false,config:{rules:[],proxies:[]},history:[],recordsAvailable:true}
   const emit=data=>listeners.forEach(fn=>fn({data}))
   window.messages=[]
   window.chrome.webview={
    addEventListener:(_,fn)=>listeners.add(fn),
    removeEventListener:(_,fn)=>listeners.delete(fn),
    postMessage:msg=>{
      if(msg.op==='daily.protect'){
        const status=window.sealFail?'unavailable':'protected'
        const auth=msg.login.username==='fixture-user'?'A'.repeat(64):'B'.repeat(64)
        setTimeout(()=>emit({op:'daily.result',requestId:msg.requestId,status,auth}),40)
        return
      }
      window.messages.push(msg)
      setTimeout(()=>{
       if(msg.op==='daily.read')emit({op:'daily.snapshot',data:window.state})
       if(msg.op==='catalog')emit({op:'catalog',rows:window.apps??[{path:'C:\\Apps\\One.exe',name:'One',running:false}]})
       if(msg.op==='restore'&&window.apps)emit({op:'restore',rows:window.apps.filter(a=>msg.paths.includes(a.path)),
         unresolved:msg.paths.filter(path=>!window.apps.some(a=>a.path===path))})
       if(msg.op==='daily.test')emit({op:'daily.result',requestId:msg.requestId,status:window.testStatus||'passed'})
       if(msg.op==='daily.save'){
         let status=window.refuse||'saved'
         if(status==='saved'){window.state={...window.state,config:msg.config,revision:String(+msg.revision+1)}}
         emit({op:'daily.result',requestId:msg.requestId,status,revision:window.state.revision})
       }
      },60)
    }
   }
   window.reply=data=>listeners.forEach(fn=>fn({data:{op:'daily.snapshot',data}}))
   localStorage.setItem('lab:auto','yes')
   localStorage.setItem('lab:confirmed','yes')
   localStorage.setItem('winflux.lab.stored.v1',JSON.stringify({rules:[],proxies:[{name:'STALE DEMO'}]}))
 })
 await p.goto('https://winflux.test/index.html')
 const button=name=>p.getByRole('button',{name,exact:true}).last()
 const has=text=>p.getByText(text,{exact:false}).first().waitFor()
 const click=label=>button(label).click()
 const field=(label,value)=>p.getByRole('textbox',{name:label,exact:true}).fill(value)
 const saves=()=>p.evaluate(()=>window.messages.filter(m=>m.op==='daily.save'))
 const idle=()=>p.waitForFunction(()=>window.winfluxPending===false)
 await has('代理未启动')
 await click('代理');await click('添加代理');await has('确认代理范围')
 await has('腾讯或阿里公共 DNS')
 const scope = await p.locator('.scope').evaluate(el=>({width:el.clientWidth,content:el.scrollWidth}))
 assert(scope.content <= scope.width + 1)
 await p.getByRole('button',{name:'确认并继续'}).waitFor({state:'visible'})
 await click('取消')
 assert.equal((await saves()).length,0)
 await click('添加代理');await click('确认并继续')
 await field('名称','Alpha');await field('地址','local.example');await field('端口','8080')
 await click('添加代理');await has('已自动保存');await idle()
 let [first]=await saves();assert(first.confirmed);assert.equal(first.revision,'0')
 await click('测试');await has('测试通过')
 const probe=await p.evaluate(()=>window.messages.find(m=>m.op==='daily.test'))
 assert.equal(probe.proxyId,first.config.proxies[0].id);assert.equal(probe.revision,'1')
 await click('规则');await click('添加应用');await p.locator('.candidate').first().click();await click('添加规则')
 await p.waitForFunction(()=>window.state.revision==='2');await idle()
 const id=(await saves())[1].config.rules[0].id
 assert(id)
 await p.getByRole('switch',{name:'One 启用'}).click()
 await p.waitForFunction(()=>window.state.revision==='3');await idle()
 assert.equal((await saves())[2].config.rules[0].id,id)
 await click('代理');await click('编辑Alpha');await click('删除代理');await has('代理仍被引用');await click('返回编辑');await click('取消')
 await p.evaluate(()=>window.refuse='unavailable')
 await click('编辑Alpha');await field('名称','Retry');await click('完成');await has('无法确认保存结果')
 assert(await p.evaluate(()=>window.winfluxPending))
 await has('Retry')
 await p.evaluate(()=>window.refuse=null);await click('重试保存')
 await p.waitForFunction(()=>window.state.revision==='4');await idle()
 assert.deepEqual((await saves())[3].config,(await saves())[4].config)
 await p.evaluate(()=>window.refuse='conflict')
 await click('编辑Retry');await field('名称','Conflict');await click('完成')
 await has('配置已在其他窗口更改');await has('Conflict')
 assert.equal(await button('重试保存').count(),0)
 await click('放弃编辑并刷新');await has('Retry')
 await p.evaluate(()=>{window.refuse=null;window.state.state='Running'})
 await p.evaluate(()=>document.dispatchEvent(new Event('visibilitychange')));await has('代理已启动')
 assert(await button('编辑Retry').isDisabled());assert(await button('添加代理').isDisabled())
 assert.equal((await saves()).length,6)
 // App and worker have unrelated directories. Neither a suggested path nor
 // an inaccessible old executable authorizes changing a saved rule.
 await p.evaluate(()=>{
   window.refuse=null
   window.apps=[
    {name:'Codex',path:'C:\\Store\\New\\ChatGPT.exe',running:true},
    {name:'Codex Worker',path:'C:\\User\\bin\\codex.exe',running:true,background:true,parents:['c:\\store\\new\\CHATGPT.exe']},
    {name:'Other Worker',path:'C:\\Other\\codex.exe',running:true,background:true}
   ]
   window.state={...window.state,state:'Stopped',runId:null,recordsAvailable:false,recordsNotStarted:true,
    config:{...window.state.config,rules:[{...window.state.config.rules[0],app:'C:\\Store\\Old\\ChatGPT.exe',enabled:false}]}}
 })
 await p.evaluate(()=>document.dispatchEvent(new Event('visibilitychange')));await click('概览');await has('启动代理后，这里会显示代理握手记录')
 await click('规则');await has('程序路径需核对')
 const replace=p.getByRole('button',{name:/重新选择程序/})
 await replace.click();await has('原路径');await click('取消')
 assert.equal((await saves()).length,6)
 await replace.click()
 await p.locator('.candidate').filter({hasText:'New'}).click()
 await click('更换程序');await idle()
 await p.waitForFunction(()=>window.state.config.rules[0].app.includes('New'))
 const repaired=(await saves())[6].config.rules
 assert.equal(repaired.length,1)
 assert.equal(repaired[0].id,id)
 assert(!repaired[0].enabled)
 assert.equal(repaired[0].route,first.config.proxies[0].id)
 await click('添加应用')
 await click('关联 1')
 assert.equal(await p.locator('.candidate').count(),1)
 assert.match(await p.locator('.candidate .related').innerText(),/ChatGPT\.exe/i)
 assert(await p.locator('.candidate').innerText().then(t=>t.includes('User')))
 assert(await button('添加规则').isDisabled())
 await click('运行中')
 await field('搜索应用或路径','codex.exe')
 assert.equal(await p.locator('.candidate').count(),2)
 await click('关联 1')
 await p.locator('.candidate input').press('Space')
 await click('添加规则');await idle()
 await p.waitForFunction(()=>window.state.config.rules.length===2)
 const rules=(await saves())[7].config.rules
 assert.equal(rules.length,2)
 assert.equal(rules[1].app,'C:\\User\\bin\\codex.exe')
 assert(rules[1].enabled&&!rules[0].enabled)
 assert(!rules.some(r=>r.app.includes('Other')))
 assert(!await p.locator('.ruleStatus .choosePath').count())
 console.log('PASS initial idle, manual path repair, preserved rule, optional parent-linked worker, distinct paths, keyboard selection')
 if(process.argv.includes('--installed')){
   await p.reload();await has('代理未启动');await click('代理');await click('添加代理');await click('确认并继续')
   await field('名称','示例代理');await field('地址','proxy.example');await field('端口','8443')
   const auth=p.getByRole('switch',{name:'账号密码认证'})
   const pass=p.locator('input[type=password]')
   assert.equal(await pass.count(),0)
   await auth.click()
   await click('添加代理');await has('请填写账号和密码')
   await field('账号','bad:name');await pass.fill('fixture-password')
   await click('添加代理');await has('账号不能含冒号')
   await p.locator('dialog [role=combobox]').first().click()
   await p.getByRole('option',{name:'HTTPS',exact:true}).click()
   assert.equal(await pass.inputValue(),'')
   await field('账号','fixture-user');await pass.fill('fixture-password')
   assert.equal(await pass.getAttribute('autocomplete'),'new-password')
   if(process.env.WINFLUX_AUTH_PREVIEW)await p.screenshot({path:process.env.WINFLUX_AUTH_PREVIEW})
   await p.evaluate(()=>window.sealFail=true);await click('添加代理');await has('无法加密保存')
   assert.equal((await saves()).length,0)
   await p.evaluate(()=>window.sealFail=false);await click('添加代理');await idle()
   const first=(await saves())[0].config.proxies[0]
   assert.equal(first.protocol,'HTTPS');assert.equal(first.auth,'A'.repeat(64))
   assert.ok(!JSON.stringify(await saves()).includes('fixture-'))
   assert.ok(await p.evaluate(()=>!JSON.stringify(localStorage).includes('fixture-')&&!JSON.stringify(sessionStorage).includes('fixture-')))
   await click('编辑示例代理');await has('已设置')
   assert.equal(await pass.count(),0)
   await field('名称','Renamed');await click('完成');await idle()
   assert.equal((await saves())[1].config.proxies[0].auth,first.auth)
   await click('编辑Renamed');await click('更换')
   assert.equal(await pass.inputValue(),'')
   await field('账号','fixture-other');await pass.fill('fixture-changed')
   await click('取消');await idle()
   assert.equal((await saves()).length,2)
   await click('编辑Renamed');await field('端口','443');await has('已变更')
   await click('完成');await has('请填写账号和密码')
   await field('账号','fixture-other');await pass.fill('fixture-changed')
   await click('完成');await idle()
   assert.equal((await saves())[2].config.proxies[0].auth,'B'.repeat(64))
   await p.evaluate(()=>window.testStatus='authFailed')
   await click('测试');await has('认证失败')
   await p.evaluate(()=>window.testStatus='tlsFailed')
   await click('测试');await has('TLS 验证失败')
   await click('编辑Renamed');await auth.click();await click('完成');await idle()
   assert.equal((await saves())[3].config.proxies[0].auth,undefined)
   await p.evaluate(()=>window.testStatus='authFailed')
   await click('测试');await has('需要认证')
   assert.ok(!JSON.stringify(await saves()).includes('fixture-'))
   console.log('PASS credentials isolated, HTTPS selection, validation, retry, reuse, cancel, endpoint binding, rotation, auth/TLS feedback and removal')
 }
 assert.deepEqual(errors,[])
 console.log('PASS first consent, autosave, saved probe, rule identity, reference guard, retry, conflict draft and running lock')
 }finally{await browser.close()}
})().catch(e=>{console.error(e);process.exitCode=1})
