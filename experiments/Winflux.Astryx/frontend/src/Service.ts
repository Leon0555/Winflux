/// <reference types="vite/client" />
import {useCallback,useEffect,useRef,useState} from 'react'
import {native} from './Picker'
import type {Config,RecordItem} from '../../mocks/fixtures'

// No fallback to a simulated session if the installed bridge is unavailable.
export const connected=import.meta.env.MODE==='installed'||(window as Window & {winfluxReadOnly?:boolean}).winfluxReadOnly===true
export const canEdit=connected&&(window as Window & {winfluxEditor?:boolean}).winfluxEditor===true
export const controls=canEdit&&(window as Window & {winfluxControl?:boolean}).winfluxControl===true
export type PathChange={id:string;from:string;to:string}
export type Snapshot={
 autoIssue?:string|null
 paths?:{updates:PathChange[];suggestions:PathChange[];missing:string[]}|null
 runId:string|null;activeRevision:string|null;publication:string|null;applied:number;operation:string|null;stopPending:boolean;epoch:string|null;through:string|null
 revision:string;historyRuleId?:string|null
 state:string;phase:string;driverCode:string|null;different:boolean
 config:Config;history:RecordItem[];recordsAvailable:boolean;recordsNotStarted?:boolean;historyUnavailable?:boolean
}

export function useService(ruleId?:string,notify?:(message:string)=>void){
 const [data,set]=useState<Snapshot|null>(null)
 const [loading,load]=useState(connected)
 const locked=useRef(false)
 const target=useRef(ruleId)
 const requested=useRef<string|undefined>(undefined)
 const timer=useRef<number|undefined>(undefined)
 const pause=useCallback(()=>{
   locked.current=true
   clearTimeout(timer.current);timer.current=undefined;load(false)
 },[])
 const replace=useCallback((view:Snapshot|null)=>{
   clearTimeout(timer.current);timer.current=undefined;set(view);load(false)
 },[])
 const refresh=useCallback((quiet=false)=>{
   if(locked.current||!connected||timer.current!==undefined)return
   if(!quiet)load(true)
   timer.current=window.setTimeout(()=>{timer.current=undefined;if(!locked.current)set(null);load(false)},12500)
   requested.current=target.current
   native?.postMessage(target.current?{op:'daily.read',ruleId:target.current}:{op:'daily.read'})
 },[])
 useEffect(()=>{
   if(target.current===ruleId)return
   target.current=ruleId
   refresh(true)
 },[ruleId,refresh])
 useEffect(()=>{
   if(!connected)return
   const receive=({data:reply}:MessageEvent)=>{
     if(controls&&reply?.op==='daily.auto'){
       if(reply.status==='applied'&&reply.pathNotice)notify?.(reply.pathNotice)
       clearTimeout(timer.current);timer.current=undefined
       refresh(true);return
     }
     if(controls&&reply?.op==='daily.tray'){
       if(reply.status==='started'&&reply.pathNotice)notify?.(reply.pathNotice)
       if(!locked.current&&reply.status!=='ownerCheck'&&reply.status!=='startPath')replace(reply.view??null)
       refresh();return
     }
     if(reply?.op!=='daily.snapshot'||timer.current===undefined)return
     clearTimeout(timer.current);timer.current=undefined
     if(controls&&reply.pathNotice&&reply.data?.state==='Running')notify?.(reply.pathNotice)
     // A selection can change while the desktop host is reading from the pipe.
     if(requested.current!==target.current){refresh(true);return}
     if(!locked.current)set(reply.data)
     load(false)
   }
   native?.addEventListener('message',receive)
   const visible=()=>{if(!document.hidden)refresh(controls)}
   document.addEventListener('visibilitychange',visible)
   const interval=window.setInterval(visible,controls?2500:10000)
   refresh()
   return ()=>{
     clearTimeout(timer.current);timer.current=undefined;clearInterval(interval)
     document.removeEventListener('visibilitychange',visible)
     native?.removeEventListener('message',receive)
   }
 },[refresh,replace,notify])
 const running=data?.state==='Running'
 const stopped=data?.state==='Idle'||data?.state==='Stopped'
 const failure=!!data?.driverCode
 const unknown=!running&&!stopped
 const title=!data?(loading?'读取后台中':'状态未知'):data.stopPending?'停止待确认':failure?'代理启动异常':running?'代理已启动':stopped?'代理未启动':
   data.state==='Starting'?'代理启动中':data.state==='Stopping'?'代理停止中':data.phase==='Applying'?'正在应用更改':'状态未知'
 const hint=!data?(loading?'正在读取本机服务。':'暂时无法连接本机服务。'):
   data.stopPending?'尚未确认停止，请重新核查或重试停止。':unknown?'当前运行状态尚未确认。':data.different?'当前仍用原线路，下次启动将使用已保存的配置。':''
 const saved=(revision:string,config:Config)=>set(current=>current?{...current,revision,config,paths:null}:null)
 return {data,loading,pause,replace,refresh:()=>refresh(),locked,saved,stopped,running,unknown,failure,title,hint}
}
