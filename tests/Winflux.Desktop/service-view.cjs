const {renderer,mockHost,url}=require('./renderer.cjs')
const assert=require('node:assert/strict')
renderer(async(p,errors)=>{
 await mockHost(p)
 await p.addInitScript(()=>{
   let current,scope
   window.observe=data=>{
     current=data
     document.dispatchEvent(new Event('visibilitychange'))
   }
   window.reply=data=>{
     current=data
     if(data&&scope){
       const history=data.history.map(row=>({...row,ruleId:data.config.rules.find(rule=>
         row.app.toLowerCase()===rule.app.toLowerCase())?.id}))
       data={...data,history,historyRuleId:scope}
     }
     window.emitHost({op:'daily.snapshot',data})
   }
   window.handleMessage=msg=>{
     window.messages.push(msg)
      if(msg.op==='daily.read'&&current!==undefined){
       scope=msg.ruleId
       queueMicrotask(()=>window.reply(current))
     }
   }
   localStorage.setItem('lab:auto','yes')
   localStorage.setItem('lab:confirmed','yes')
   localStorage.setItem('winflux.lab.stored.v1',JSON.stringify({rules:[],proxies:[{name:'STALE DEMO'}]}))
 })
 await p.goto(url)
 const button=name=>p.getByRole('button',{name,exact:true}).last()
 const has=text=>p.getByText(text,{exact:false}).first().waitFor()
 const send=data=>p.evaluate(d=>window.reply(d),data)
 const next=data=>p.evaluate(data=>window.observe(data),data)
 const sample={state:'Running',phase:'Confirmed',driverCode:null,different:true,recordsAvailable:true,
   config:{rules:[{app:'C:\\Apps\\One.exe',route:'a',enabled:true},{app:'C:\\Apps\\Two.exe',route:'b',enabled:true}],
     proxies:[{id:'a',name:'线路甲',protocol:'HTTP',address:'one.example',port:'80'},{id:'b',name:'线路乙',protocol:'SOCKS5',address:'two.example',port:'1080'}]},
   history:[{app:'C:\\Apps\\One.exe',via:'线路甲',time:'10:05:03',run:1,ok:false},{app:'C:\\Apps\\Two.exe',via:'线路乙',time:'09:02:12',run:0,ok:true}]}
 await p.waitForFunction(()=>window.messages.some(m=>m.op==='daily.read'))
 await send(null)
 await has('状态未知')
 assert(await p.locator('.power').isDisabled())
 await button('代理').click()
 assert.equal(await p.locator('.proxy').count(),0)
 await next(sample)
 await has('线路乙')
 assert.equal(await p.locator('.proxy:not(.th)').count(),2)
 for(const item of await p.locator('.proxy button').all())assert(await item.isDisabled(),await item.evaluate(n=>n.outerHTML.slice(0,200)))
 await button('规则').click()
 await has('握手失败')
 for(const item of await p.locator('.rule button.removeRule, .rule [role=switch], .rule [role=combobox]').all())assert(await item.isDisabled(),await item.evaluate(n=>n.outerHTML.slice(0,200)))
 const current='C:\\Apps\\v2\\Client.exe',old='C:\\Apps\\v1\\Client.exe'
 const versions={...sample,config:{...sample.config,rules:[
   {...sample.config.rules[0],id:'current',app:current},{...sample.config.rules[1],id:'old',app:old}]},
   history:[{...sample.history[0],app:current},{...sample.history[1],app:old}]}
 await next(versions)
 await p.locator('.rule .app').first().click()
 const rows=p.locator('.record:not(.th)')
 await has('10:05:03')
 assert.equal(await rows.count(),1,'opening a rule must not include another version with the same filename')
 const search=p.getByRole('textbox',{name:'搜索应用',exact:true})
 assert.equal(await search.inputValue(),'')
 const chip=button('取消精确筛选 Client.exe')
 assert.equal(await chip.innerText(),'Client.exe')
 await chip.hover()
 assert.equal(await p.locator('[role=tooltip]:visible').innerText(),current)
 await next({...versions,history:[versions.history[1]]})
 await has('暂无匹配的代理握手记录')
 await next({...versions,history:[{...versions.history[0],app:current.toUpperCase()},versions.history[1]]})
 await has('10:05:03')
 assert.equal(await rows.count(),1)
 await search.fill('client')
 assert.equal(await chip.count(),0)
 assert.equal(await rows.count(),2)
 await search.fill('v1\\clie')
 await has('09:02:12')
 assert.equal(await rows.count(),1)
 await button('规则').click()
 await p.locator('.rule .app').last().click()
 await has('09:02:12')
 assert.equal(await rows.count(),1)
 await chip.click()
 assert.equal(await rows.count(),2)
 await next({...versions,config:{...versions.config,rules:[versions.config.rules[0]]},
    history:[{...versions.history[1],run:1,previous:true,oldPath:true}]})
 await has('旧路径 · 成功')
 await button('规则').click()
 await has('暂无握手')
 await p.locator('.rule .app').first().click()
 await has('暂无匹配的代理握手记录')
 await button('连接').click()
 await next(sample)
 console.log('PASS exact rule path, distinct versions, refreshed history, manual name and path search, reset')
 await button('概览').click()
 await has('当前仍用原线路，下次启动将使用已保存的配置。')
 assert(await p.locator('.power').isDisabled())
 await button('连接').click()
 await has('历史 · 成功')
 await p.getByRole('switch',{name:'仅本次运行'}).click()
 assert.equal(await p.locator('.record:not(.th)').count(),1)
 await next({...sample,recordsAvailable:false,history:[]})
 await has('暂时无法读取连接记录')
 await button('概览').click()
 const earlier={...sample,state:'Stopped',runId:'past',different:false,recordsAvailable:false,historyUnavailable:true,history:[]}
 await button('连接').click()
 await next(earlier)
 await has('启动代理后可查看新的握手记录')
 assert(!/暂时无法读取|以下均为历史/.test(await p.locator('body').innerText()))
 await button('概览').click()
 await has('启动代理后可查看新的握手记录')
 await next({...earlier,historyUnavailable:false})
 await has('暂时无法读取连接记录')
 await next({...sample,state:'Stopped',different:false})
 await button('连接').click()
 await has('暂无匹配的代理握手记录')
 assert(!/以下均为历史/.test(await p.locator('body').innerText()))
 await p.getByRole('switch',{name:'仅本次运行'}).click()
 await has('以下均为历史记录')
 assert.equal(await p.locator('.record:not(.th)').count(),2)
 await button('概览').click()
 console.log('PASS after upgrade, no history hint without rows, actual read failure and existing history')
 await next({...sample,state:'Stopped',different:false,driverCode:'1450'})
 await has('驱动加载失败')
 await button('查看详情').click()
 await has('错误 1450')
 await button('知道了').click()
 await next(null)
 await has('状态未知')
 const text=await p.locator('body').innerText()
 assert(!/模拟|STALE|线路甲|One.exe|代理已停止|代理未启动|代理已启动/.test(text))
 const messages=await p.evaluate(()=>window.messages.filter(m=>m.op).map(m=>m.op))
 assert.equal(messages.filter(m=>m==='release.read').length,1)
 assert(messages.every(m=>['daily.read','release.read','restore'].includes(m)))
 assert.deepEqual(errors,[])
 console.log('PASS read-only screen, unavailable, two routes, failed handshake, history filter, partial availability, 1450, loss of service')
}).catch(e=>{console.error(e);process.exitCode=1})
