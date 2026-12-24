const fs=require('node:fs')
const path=require('node:path')
const {chromium}=require('playwright')

const url='https://winflux.test/index.html'
const dir=path.resolve(process.env.WINFLUX_RENDERER_DIST||path.join(__dirname,'../../src/Winflux.Desktop/frontend/dist'))
const results=path.resolve(process.env.WINFLUX_RENDERER_RESULTS||path.join(__dirname,'results'))

// Serve only the compiled product. The browser has no native application,
// Windows pipe, filesystem picker or outbound network connection.
async function renderer(check){
 const browser=await chromium.launch({
   executablePath:process.env.WINFLUX_TEST_BROWSER||'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe',
   headless:true,args:['--disable-background-networking']
 })
 try{
   const p=await browser.newPage({viewport:{width:884,height:561},locale:'zh-CN',serviceWorkers:'block'})
   p.setDefaultTimeout(6500)
   const errors=[]
   p.on('pageerror',e=>{console.error(e.message);errors.push(e.message)})
   p.on('console',msg=>{if(msg.type()==='error')console.log(msg.text().slice(0,155))})
   await p.route('**/*',r=>{
     const u=new URL(r.request().url()),file=path.resolve(dir,'.'+u.pathname)
     if(u.origin!==new URL(url).origin||!file.startsWith(dir+path.sep)||!fs.existsSync(file))return r.abort()
     return r.fulfill({path:file})
   })
   await check(p,errors)
 }finally{await browser.close()}
}

// All fixture state belongs to this isolated tab. A fresh renderer gets a copy
// of the host preferences and, only when explicitly reopened, the last view.
async function mockHost(p){
 await p.addInitScript(()=>{
   const listeners=new Set()
   window.emitHost=data=>listeners.forEach(fn=>fn(structuredClone(data)))
   window.messages=[]
   window.hostState=[]
   window.styleCalls=[]
   window.paints=0
   window.serein={
     edge:'18',
     listen:fn=>{window.resizeHost=fn;return ()=>{delete window.resizeHost}},
     style:async(dark,edge,language)=>{
       window.styleCalls.push({dark,edge,language})
       return {shaped:true}
     }
   }
   const first=!sessionStorage.getItem('reopened')
   window.winflux={
     init:{first,session:first?null:JSON.parse(sessionStorage.getItem('host-session')),prefs:JSON.parse(sessionStorage.getItem('host-prefs'))},
     subscribe:fn=>{listeners.add(fn);return ()=>listeners.delete(fn)},
     postMessage:msg=>window.handleMessage(JSON.parse(JSON.stringify(msg))),
     postMessageWithAdditionalObjects:(msg,files)=>window.handleMessage({...msg,files:files.map(file=>file.name)}),
     state:(pending,session)=>{
       window.winfluxPending=pending
       window.hostState.push(structuredClone({pending,session}))
       sessionStorage.setItem('host-session',JSON.stringify(session))
     },
     prefs:prefs=>sessionStorage.setItem('host-prefs',JSON.stringify(prefs)),
     painted:()=>{window.paints++}
   }
 })
}

module.exports={renderer,mockHost,url,results}
