import {createContext,useContext,useEffect,useLayoutEffect,useMemo,useRef,useState,type ReactNode} from 'react'
import {SereinProvider,useSerein} from '@serein/ui'
import {defaults,type Design} from '@serein/tokens'
import {useModeChange,LayoutGroup} from '@serein/motion'
import type {WindowMetrics} from '@serein/electron/bridge'
import {native,preferences,type Preferences} from './Host'

const Maximized=createContext(false)

export function WindowControls({inDialog=false}:{inDialog?:boolean}){
 const maximized=useContext(Maximized)
 const bar=useRef<HTMLDivElement>(null)
 useLayoutEffect(()=>{
   // A modal dialog makes everything outside it inert. Its caption belongs in
   // the same top layer, independent of the form's entrance transform and scroll.
   const controls=bar.current
   const dialog=controls?.closest('dialog')
   if(!controls||!dialog)return
   const show=()=>{
     if(dialog.open&&!controls.matches(':popover-open'))controls.showPopover()
   }
   show()
   dialog.addEventListener('toggle',show)
   return ()=>dialog.removeEventListener('toggle',show)
 },[])
 const caption=native?.caption
 if(!caption)return null
 const button=(action:Parameters<typeof caption>[0],label:string,glyph:string)=>
   <button type="button" data-action={action} title={label} aria-label={label}
     onClick={()=>caption(action)}><span aria-hidden="true">{glyph}</span></button>
 return <div className="windowControls" role="group" aria-label="窗口控制" ref={bar}
   popover={inDialog?'manual':undefined}>
   {button('minimize','最小化','\uE921')}
   {button('maximize',maximized?'还原':'最大化',maximized?'\uE923':'\uE922')}
   {button('close','关闭窗口','\uE8BB')}
 </div>
}

function Frame({setMaximized}:{setMaximized:(value:boolean)=>void}){
 const {dark}=useSerein()
 const [error,warn]=useState('')
 useLayoutEffect(()=>{
   const api=window.serein
   if(!api)return
   let alive=true
   function size(m:WindowMetrics){
     if(!alive||!api)return
     setMaximized(m.maximized)
     const doc=document.documentElement
     const round=m.shaped&&api.edge!=='native'
     doc.dataset.outline=round?'custom':'system'
     doc.style.setProperty('--window-radius',round?api.edge+'px':'0px')
   }
   const off=api.listen(size)
   api.style(dark,api.edge,'zh-CN').then(size).catch(()=>{if(alive)warn('窗口样式加载失败')})
   return ()=>{alive=false;off()}
 },[dark,setMaximized])
 return <div className="dragArea">{error&&<span role="status">{error}</span>}<WindowControls/></div>
}

// A slow service cannot delay access to the retry screen. Give a fast local
// reply a short head start to avoid flashing an empty view on tray restore.
export function useFirstPaint(reading:boolean){
 const painted=useRef(false)
 useEffect(()=>{
   if(painted.current)return
   let alive=true
   let frame:number|undefined,deadline:number|undefined
   function cancel(){
     if(frame!==undefined)cancelAnimationFrame(frame)
     clearTimeout(deadline)
   }
   function present(){
     if(!alive||painted.current)return
     cancel()
     painted.current=true
     document.documentElement.dataset.ready='true'
     native?.painted()
   }
   async function ready(){
     // Resolve layout before collecting fonts. A hidden window can take a
     // second per animation frame. The host also waits for ready-to-show.
     void document.documentElement.offsetWidth
     await Promise.all([document.fonts.ready,...Array.from(document.images,img=>img.decode().catch(()=>{}))])
     if(!alive||painted.current)return
     frame=requestAnimationFrame(present)
     deadline=window.setTimeout(present,50)
   }
   const timer=reading?window.setTimeout(ready,250):undefined
   if(!reading)void ready()
   return ()=>{alive=false;clearTimeout(timer);cancel()}
 },[reading])
}

export function useDesktop(page:string,tell:(message:string)=>void){
 const [prefs,setPrefs]=useState(preferences)
 const current=useRef(prefs)
 const {palette,theme,auto}=prefs
 const design=useMemo<Design>(()=>({...defaults,theme:palette==='blue'?'ocean':'sunset',mode:theme,motion:'lively'}),[theme,palette])
 function remember(change:Partial<Preferences>){
   const next={...current.current,...change}
   try{
     if(!native)throw Error()
     native.prefs(next)
     current.current=next
     setPrefs(next)
   }catch{tell('无法保存设置')}
 }
 const chooseMode=useModeChange(design,theme=>remember({theme}))
 const [initial,clearInitial]=useState<string|null>(page)
 const pageEntry=page!==initial
 useLayoutEffect(()=>{if(pageEntry)clearInitial(null)},[pageEntry])
 return {design,theme,palette,auto,remember,chooseMode,pageEntry}
}

export function Desktop({design,children}:{design:Design;children:ReactNode}){
 const [maximized,setMaximized]=useState(false)
 return <SereinProvider design={design}><Maximized.Provider value={maximized}>
   <Frame setMaximized={setMaximized}/><LayoutGroup id="winflux">{children}</LayoutGroup>
 </Maximized.Provider></SereinProvider>
}
