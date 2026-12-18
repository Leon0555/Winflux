import {useEffect,useRef,useState} from 'react'
import {Button} from '@astryxdesign/core/Button'
import {ArrowUpRight,CircleArrowUp,Github} from 'lucide-react'
import {native} from './Picker'

const installed=import.meta.env.MODE==='installed'
type Check='idle'|'checking'|'available'|'current'|'empty'|'unavailable'

export function useRelease(tell:(message:string)=>void){
 const [version,setVersion]=useState('')
 const [check,setCheck]=useState<Check>('idle')
 const deadline=useRef<number|undefined>(undefined)
 useEffect(()=>{
   if(!native)return
   const bridge=native
   const receive=({data}:MessageEvent)=>{
     if(data?.op==='release.read'||data?.op==='release.check'){
       const tag=typeof data.version==='string'&&data.version.length<=80?data.version:''
       if(data.op==='release.read'){
         // A late startup reply must not replace an explicit check.
         if(deadline.current===undefined&&tag)setVersion(tag)
         return
       }
       if(deadline.current===undefined)return
       window.clearTimeout(deadline.current)
       deadline.current=undefined
       if(data.status==='available'&&tag){setVersion(tag);setCheck('available')}
       else if(data.status==='current'||data.status==='empty'){setVersion('');setCheck(data.status)}
       else setCheck('unavailable')
     }
     if((data?.op==='release.open'||data?.op==='github')&&data.error)tell('无法打开浏览器。')
   }
   bridge.addEventListener('message',receive)
   if(installed)bridge.postMessage({op:'release.read'})
   return ()=>{bridge.removeEventListener('message',receive);window.clearTimeout(deadline.current)}
 },[tell])
 const refresh=()=>{
   if(!native){setCheck('unavailable');return}
   if(deadline.current!==undefined)return
   setCheck('checking')
   deadline.current=window.setTimeout(()=>{deadline.current=undefined;setCheck('unavailable')},12000)
   native.postMessage({op:'release.check'})
 }
 return {version,check,refresh,open:()=>native?.postMessage({op:'release.open'}),
   project:()=>native?native.postMessage({op:'github'}):tell('请从桌面窗口打开项目')}
}
type Update=ReturnType<typeof useRelease>

export function ProjectLinks({update}:{update:Update}){
 const hint='发现新版 '+update.version+'，前往 GitHub 下载'
 return <div className="projectLinks">
   <button type="button" className="github" title="在浏览器中打开 GitHub 项目" onClick={update.project}><Github size={17}/>GitHub{!update.version&&<ArrowUpRight size={14}/>}</button>
   {update.version&&<button type="button" className="releaseLink" aria-label={hint} title={hint} onClick={update.open}><CircleArrowUp aria-hidden="true" size={19}/></button>}
 </div>
}

export function VersionRow({update}:{update:Update}){
 if(!installed)return <div className="pref"><strong>Winflux · Astryx 15</strong><span className="sub">体验版</span></div>
 const status=update.check==='current'?'已是最新版本':update.check==='unavailable'?'暂时无法检查更新':
   update.check==='empty'?'暂无可用发布版本':update.check==='checking'?'正在检查…':''
 return <div className="pref versionRow">
   <div><strong>{import.meta.env.WINFLUX_RELEASE}</strong><p className="sub">{import.meta.env.WINFLUX_LABEL}</p></div>
   <div className="updateActions">
     <div className="updateFeedback" aria-live="polite">
       {status&&<span className="sub">{status}</span>}
       {update.version&&<button type="button" className="link" title="在浏览器中打开 GitHub 下载页" onClick={update.open}>
         新版 {update.version} · 前往下载<ArrowUpRight size={14} aria-hidden="true"/>
       </button>}
     </div>
     <Button label="检查更新" isDisabled={update.check==='checking'} onClick={update.refresh}/>
   </div>
 </div>
}
