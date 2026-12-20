const {chromium}=require('playwright')
const path=require('node:path'),fs=require('node:fs'),assert=require('node:assert/strict')
;(async()=>{
 const browser=await chromium.launch({executablePath:'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe',headless:true,args:['--disable-background-networking']})
 try{
 const p=await browser.newPage({viewport:{width:884,height:561},locale:'zh-CN'})
 p.setDefaultTimeout(2700)
 const errors=[]
 p.on('pageerror',e=>{console.error(e.message); errors.push(e.message)})
 p.on('console',msg=>{if(msg.type()==='error')console.log(msg.text().slice(0,155))})
 const dir=path.resolve(__dirname,'../../src/Winflux.Desktop/frontend/dist')
 const results=path.resolve(__dirname,'results')
 fs.mkdirSync(results,{recursive:true})
 await p.route('**/*',r=>{
 const u=new URL(r.request().url()),file=path.resolve(dir,'.'+u.pathname)
 if(u.origin!=='https://winflux.test'||!file.startsWith(dir+path.sep)||!fs.existsSync(file))return r.abort()
 return r.fulfill({path:file})
 })
 await p.goto('https://winflux.test/index.html?test=1')
 const snapshot=async()=>console.log((await p.locator('body').ariaSnapshot()).slice(-1450))
 const shot=async name=>{
   await p.evaluate(()=>document.fonts.ready)
   await p.screenshot({path:path.join(results,name+'.png'),animations:'disabled',caret:'hide'})
 }
 try{
 const role=(role,name)=>p.getByRole(role,{name,exact:true})
 const click=async label=>role('button',label).last().click()
 const choose=async (label,option)=>{await role('combobox',label).click();await role('option',option).click()}
 const scenario=s=>choose('模拟场景',s)
 const has=async text=>p.getByText(text,{exact:false}).first().waitFor({state:'visible'})
 const safe=async()=>{assert(await p.evaluate(()=>document.documentElement.scrollWidth<=innerWidth && document.querySelector('main').scrollWidth<=document.querySelector('main').clientWidth+1))}
 await p.locator('html[data-palette=ember][data-mode=light][data-paper=neutral]').waitFor()
 const layout=()=>p.locator('main .hero,main .heading,main .tiles,main .panel').evaluateAll(els=>els.map(el=>{const r=el.getBoundingClientRect();return [r.left,r.top,r.width,r.height]}))
 const shape=async(selector,radius='14px',curve='superellipse(1.5)')=>{
   const styles=await p.locator(selector).first().evaluate(el=>{
     const s=getComputedStyle(el);return [s.borderRadius,s.cornerShape]
   })
   assert.deepEqual(styles,[radius,curve],selector)
 }
 for(const selector of ['aside','aside>button','.hero','.tile','.appIcon','.panel'])await shape(selector)
 await shape('.power','50%','superellipse(1)')
 await shape('.panel .th','13px 13px 0px 0px')
 // Exercise the ordinary round fallback in the same isolated page.
 const fallback=await p.evaluate(()=>{
   for(const sheet of document.styleSheets){
     for(const rule of Array.from(sheet.cssRules)){
       if(rule instanceof CSSSupportsRule && rule.conditionText.includes('corner-shape'))
         sheet.deleteRule(Array.from(sheet.cssRules).indexOf(rule))
     }
   }
   const s=getComputedStyle(document.querySelector('.tile'))
   return [s.borderRadius,s.cornerShape]
 })
 assert.deepEqual(fallback,['10px','superellipse(1)'])
 await p.reload()
 await p.locator('.tile').first().waitFor()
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
   await click(name);await safe()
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
 await click('设置')
 await shape('.themes');await shape('.themes button','11px')
 await click('规则')
 await shape('.astryx-switch','9999px','superellipse(1)')
 await shape('.astryx-switch-thumb','50%','superellipse(1)')
 await shape('.routeChoice .astryx-selector')
 await role('combobox','Microsoft Edge 线路').click()
 await shape('.astryx-selector-popup');await shape('.astryx-selector-option-row','11px')
 await shot('route-menu')
 await p.keyboard.press('Escape')
 for(const [width,height] of [[890,563],[1190,743],[1502,869],[1910,1043]]){
   await p.setViewportSize({width,height});await safe()
   const card=await p.locator('aside').evaluate(el=>{
     const box=el.getBoundingClientRect()
     return [box.left,box.top,innerHeight-box.bottom,getComputedStyle(el).borderRadius,
       el.scrollHeight<=el.clientHeight,el.scrollWidth<=el.clientWidth,
       el.lastElementChild.getBoundingClientRect().bottom<box.bottom]
   })
   assert.deepEqual(card,[11,11,11,'14px',true,true,true],'sidebar inset and content at '+width)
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
 await click('代理')
 await safe()
 assert.deepEqual(await p.locator('.proxy.th span').allTextContents(),['名称','协议','地址','测试结果','操作'])
 assert.deepEqual(await p.locator('.proxy .protocol').allTextContents(),['SOCKS5','HTTP'])
 assert(await p.locator('.proxy .protocol').evaluateAll(ns=>ns.every(el=>el.clientWidth>=el.scrollWidth)))
 await shot('compact-proxies')
 await click('概览')
 const power=p.locator('button.power')
 assert.equal(await role('button','停止代理').count(),1)
 await power.press('Space')
 await has('代理未启动')
 assert.equal(await p.getByText('启动代理后生效',{exact:true}).count(),3)
 await click('规则')
 assert.equal(await p.getByText('启动代理后生效',{exact:true}).count(),3)
 await click('概览');await power.press('Enter');await has('确认并启动');await click('确认并启动')
 await power.click();await has('代理未启动');await power.click();await has('代理已启动')
 await scenario('首次使用')
 assert(await power.isDisabled())
 await click('规则');await has('创建第一条规则')
 const emptyHeight=(await p.locator('.rule.empty').boundingBox()).height
 await p.mouse.move(1,1);await shot('first-rules')
 await click('概览');await click('添加代理');await has('确认代理范围')
 await shot('confirm');await click('取消');await click('添加代理');await click('确认并继续')
  for(const selector of ['.astryx-dialog','.astryx-dialog>div','.astryx-text-input','footer .astryx-button'])await shape(selector)
 console.log('PASS 14px superellipse, 10px fallback, nested corners, preserved circles, controls and dialog')
 await role('textbox','名称').fill('实验线路')
 await role('textbox','地址').fill('demo.example')
 await role('textbox','端口').fill('7890')
 await p.waitForTimeout(240)
 const dialogBounds=async()=>Object.values(await p.locator('.astryx-dialog').boundingBox()).map(Math.round)
 const original=await dialogBounds()
 await role('textbox','端口').fill('70000');await click('添加代理');await has('端口范围')
 assert.deepEqual(await dialogBounds(),original)
 await shot('field-error');await role('textbox','端口').fill('7890')
 await click('测试');await has('测试通过');await shot('probe');await click('添加代理');await has('已自动保存')
 await click('添加应用');await p.locator('.candidate').first().click();await click('添加规则')
 const filledHeight=(await p.locator('.rule:not(.th)').boundingBox()).height
 assert.equal(emptyHeight,filledHeight);assert.equal(filledHeight,72)
 console.log('PASS power mouse + keyboard, consent, disabled state, protocol column, empty + populated row',filledHeight)
 await expectStatus('代理未启动');await viaOverview();await click('启动代理');await has('代理已启动')
 await click('停止代理');await click('启动代理');await has('代理已启动')
 console.log('PASS first run / editors / test / cancel / one consent')
 await scenario('正常运行');await click('规则')
 const changeRoute=()=>choose('Microsoft Edge 线路','备用代理')
 const baseRules=await layout()
 await changeRoute();await has('应用 1 项更改');await p.waitForTimeout(300);await shot('pending')
 assert.deepEqual(await layout(),baseRules)
 await click('撤销');assert.deepEqual(await layout(),baseRules)
 assert.equal(await p.locator('.decision').count(),0)
 await changeRoute();await click('应用 1 项更改');await has('更改已生效')
 await p.locator('.rule:not(.th)').filter({hasText:'Microsoft Edge'}).getByText('等待新连接',{exact:true}).waitFor()
 await click('Microsoft Edge');await click('模拟新连接')
 const rows=await p.locator('.record:not(.th)').allTextContents()
 assert(rows[0].includes('备用代理')&&rows[1].includes('办公代理')&&rows[1].includes('换线前'))
 console.log('PASS apply / rollback / new + historical rows')
 await scenario('换线被拒');await changeRoute();await click('应用 1 项更改');await has('原线路仍然生效');await shot('rejected');await click('应用 1 项更改');await has('更改已生效');await choose('Microsoft Edge 线路','办公代理')
 await viaOverview();await click('停止代理');await has('代理未启动')
 await scenario('结果待确认');await changeRoute();await click('应用 1 项更改');await has('无法确认换线结果');await expectStatus('代理待确认');await click('重新核查');await has('更改已生效');await expectStatus('代理已启动')
 await scenario('启动受阻');await click('概览');await p.waitForTimeout(250)
 const before=await layout()
 await click('启动代理');await has('代理未启动');await shot('compact-blocked')
 assert.deepEqual(await layout(),before)
 await click('查看详情');await click('知道了')
 await expectStatus('代理启动异常')
 await click('规则');await expectStatus('代理启动异常')
 await status.hover()
 await p.waitForFunction(color=>getComputedStyle(document.querySelector('.runStatus')).color===color,'rgb(182, 44, 59)')
 await status.click();await role('button','重试启动').waitFor()
 await click('设置');await click('深色')
 await expectStatus('代理启动异常')
 await p.waitForFunction(color=>getComputedStyle(document.querySelector('.runStatus')).color===color,'rgb(255, 152, 163)')
 await shot('error-dark')
 await click('浅色')
 console.log('PASS red startup error, unknown kept distinct and retry reachable')
 await scenario('测试失败');await click('测试');await p.locator('.proxy .danger').waitFor()
 await scenario('保存失败');await click('编辑办公代理');await role('textbox','名称').fill('新名称');await click('完成');await has('编辑已保留');await shot('save-retry');await click('重试保存');await has('已自动保存')
 console.log('PASS rejected / stop with draft / unknown / startup blocked / test + save failures')

 await p.goto('https://winflux.test/index.html')
 await scenario('首次使用');await click('添加应用');await click('确认并继续');await p.locator('.candidate').first().click()
 await choose('使用线路','阻止');await click('添加规则');await viaOverview();await click('启动代理');await has('代理已启动')
 await p.reload();await has('Microsoft Edge');await click('启动代理');await has('代理已启动')
 await click('设置');await click('深色');await role('switch','打开 Winflux 时自动启动代理').click()
 await p.reload();await role('heading','概览').waitFor();await has('Microsoft Edge')
 await has('代理已启动')
 assert.equal(await p.locator('html').getAttribute('data-mode'),'dark')
 await click('设置');assert.equal(await p.locator('.pref .astryx-switch').first().evaluate(e=>getComputedStyle(e).backgroundColor),'rgb(135, 139, 144)');await shot('dark-settings');await click('跟随系统')
 await p.emulateMedia({colorScheme:'light'});await p.locator('html[data-mode=light]').waitFor()
 await p.emulateMedia({colorScheme:'dark'});await p.locator('html[data-mode=dark]').waitFor()
 await click('浅色')
 await click('规则');await click('添加应用');await p.locator('.candidate:not(:has(:disabled))').first().click()
 await role('textbox','搜索应用或路径').fill('Code');await p.locator('.candidate').first().click()
 await click('已选 2');await p.waitForTimeout(280);await shot('picker')
 assert.equal(await p.locator('.candidate').count(),2)
 assert(await p.locator('dialog').evaluate(d=>d.querySelector('footer').getBoundingClientRect().bottom<=d.getBoundingClientRect().bottom))
 await click('添加 2 条规则');await has('应用 2 项更改');await click('撤销')
 console.log('PASS batch select / search / disabled duplicates / theme / auto start')
 await scenario('正常运行')
 await p.setViewportSize({width:1184,height:741})
 for(const name of ['概览','规则','代理','连接','设置']){await click(name);await safe()}
 console.log('PASS persistent settings, rules, consent across reload / 2 window sizes')

 await scenario('启动受阻');await click('启动代理');await has('代理未启动');await shot('blocked');await click('规则');await shot('blocked-rules')
 await scenario('正常运行');await click('代理');await click('编辑办公代理')
 await role('textbox','端口').fill('5555')
 await click('完成');await click('应用 1 项更改');await has('更改已生效');await click('概览')
 await p.getByRole('button',{name:/Microsoft Edge.*办公代理.*等待新连接/}).waitFor()
 await has('换线前')
 console.log('PASS previous upstream after an address change')
 await p.goto('https://winflux.test/index.html?test=1')
 for(const [id,title] of [['blue','科技蓝'],['ember','落日橙']]){
  for(const [mode,text] of [['dark','深色'],['light','浅色']]){
   await click('设置');await click(text);await click(title);await click('概览')
   await p.locator('html[data-palette='+id+'][data-mode='+mode+']').waitFor()
   await p.mouse.move(1,1);await p.locator('.toast').waitFor({state:'hidden',timeout:4000})
   await safe()
   assert(await p.locator('.brand img').evaluate(i=>i.naturalWidth>0))
   {
    const colors=await p.evaluate(()=>{
     const color=sel=>getComputedStyle(document.querySelector(sel))[sel==='.power'?'backgroundColor':'color']
     return ['.power','.appIcon.browser svg','.appIcon.flame svg','.appIcon.console svg','.tile b svg','.path svg','aside button:not([aria-current]) svg','.result.ok'].map(color)
    })
    assert.deepEqual(colors.slice(0,7).map(c=>c.match(/\d+/g).map(Number)).map(([r,g,b])=>id==='ember'?r>g&&g>b:b>g&&g>r),Array(7).fill(true))
    assert.notEqual(colors[0],colors[7])
    assert.equal(await p.locator('.brand img').getAttribute('src'),'/marks/tide.svg')
    console.log('PASS themed glyphs and distinct success status',id,mode)
   }
   await shot(id+'-'+mode)
   {
     for(const [page,file] of [['代理','proxies'],['连接','connections']]){
       await click(page);await safe();await p.mouse.move(1,1);await shot(id+'-'+mode+'-'+file)
     }
   }
   await click('规则');await safe();await shot(id+'-'+mode+'-rules')
   const onColor=id==='blue'?(mode==='light'?'rgb(37, 99, 235)':'rgb(132, 184, 255)'):(mode==='light'?'rgb(186, 64, 23)':'rgb(255, 153, 105)')
   for(const sel of ['header .astryx-button','.rule .astryx-switch']){
     assert.equal(await p.locator(sel).first().evaluate(el=>getComputedStyle(el).backgroundColor),onColor,sel+' '+id+' '+mode)
   }
   await click('设置');await safe();await shot(id+'-'+mode+'-settings')
   await click('规则');await click('添加应用');await p.waitForTimeout(250);await shot(id+'-'+mode+'-picker');await click('取消')
  }
 }
 await p.goto('https://winflux.test/index.html')
 await click('设置');await click('浅色');await click('科技蓝')
 const bg=selector=>p.locator(selector).first().evaluate(el=>getComputedStyle(el).backgroundColor)
 for(const [id,title,rail,card] of [
   ['mist','科技蓝','rgb(233, 238, 245)','rgb(243, 246, 250)'],
   ['neutral','落日橙','rgb(241, 241, 241)','rgb(247, 247, 247)']
 ]){
   await click(title)
   await safe()
   await p.reload()
   await p.locator('html[data-paper='+id+']').waitFor()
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
 await click('设置');await click('科技蓝');await click('跟随系统')
 await p.emulateMedia({colorScheme:'dark'});await p.reload();await p.locator('html[data-palette=blue][data-mode=dark]').waitFor()
 await p.emulateMedia({colorScheme:'light'});await p.locator('html[data-palette=blue][data-mode=light][data-paper=mist]').waitFor()
 await click('设置');await click('落日橙');await p.reload()
 await p.locator('html[data-palette=ember]').waitFor()
 console.log('PASS palette change / restart / all four overview and rule previews')
 await scenario('正常运行')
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
   localStorage.clear();localStorage.setItem('lab:confirmed','yes');localStorage.setItem('lab:auto','yes')
   localStorage.setItem('winflux.lab.stored.v1',JSON.stringify({
     proxies:[{id:'office',name:'办公代理',protocol:'HTTP',address:'192.0.2.1',port:'7890'},{id:'spare',name:'空闲代理',protocol:'SOCKS5',address:'192.0.2.2',port:'1080'}],
     rules:Array.from({length:18},(_,i)=>({app:'App'+(i+1),route:'office',enabled:true}))
   }))
 })
 await p.reload();await click('规则')
 await p.locator('.pageBody').evaluate(e=>{e.scrollTop=e.scrollHeight})
 const last=p.locator('.rule:not(.th)').last()
 const bottom=await last.boundingBox()
 await role('switch','App18 启用').click()
 await has('应用 1 项更改')
 await shot('long-pending')
 assert.deepEqual(await last.boundingBox(),bottom)
 assert(bottom.y+bottom.height<=(await p.locator('.decision').boundingBox()).y)
 await click('撤销')
 assert.deepEqual(await last.boundingBox(),bottom)
 await click('代理');await click('编辑办公代理');await click('删除代理');await has('代理仍被引用');await click('返回编辑');await click('取消')
 await click('编辑空闲代理');await click('删除代理');await click('取消');await click('删除代理');await click('确认删除')
 await has('删除代理「空闲代理」');await click('撤销')
 await click('规则');await click('删除规则 App1');await click('取消')
 await click('删除规则 App1');await shot('delete-confirm');await click('确认删除')
 await has('删除规则「App1」');await click('应用 1 项更改');await has('更改已生效')
 await p.reload();await click('规则')
 assert.equal(await p.locator('.rule:not(.th)').count(),17)
 assert.equal(await role('button','删除规则 App1').count(),0)
 console.log('PASS stable layout, last row, protected proxy, undo, deletion + reload')
 }catch(e){await snapshot();await shot('failed-check');throw e}
 assert.deepEqual(errors,[])
 }finally{await browser.close()}
})().catch(e=>{console.error(e);process.exitCode=1})
