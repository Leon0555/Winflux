/// <reference types="vite/client" />
import type {Mode} from '@serein/tokens'
import type {DesktopHost} from '@serein/electron/bridge'
import type {Snapshot} from './Service'

export type AppItem={path:string;name:string;running:boolean;icon?:string;background?:boolean;parents?:string[]}
export type HostReply={
 op:string;status?:string;requestId?:string;revision?:string;operation?:string|null;auth?:string;pathNotice?:string
 data?:Snapshot|null;view?:Snapshot|null;version?:string;error?:string
 rows?:AppItem[];unresolved?:string[];cancel?:boolean;skipped?:number
}
export type Preferences={theme:Mode;palette:'ember'|'blue';auto:boolean}
export type Session={
 page:string
 manualRail:boolean|null
 filter:string|{path:string;ruleId?:string}
 onlyThisRun:boolean
 ruleQuery:string
 collapsed:string[]
}
interface Host {
 readonly init:{first:boolean;session:Session|null;prefs:Preferences|null}
 postMessage(message:{op:string;[key:string]:unknown}):void
 postMessageWithAdditionalObjects(message:{op:'drop'},files:File[]):void
 subscribe(receive:(data:HostReply)=>void):()=>void
 state(pending:boolean,session:Session|null):void
 prefs(value:Preferences):void
 painted():void
 caption(action:'minimize'|'maximize'|'close'):void
}

declare global {
 interface Window {
   readonly winflux?:Host
   readonly serein?:DesktopHost
 }
}

export const native=window.winflux
// Catalog replies can contain hundreds of PNGs. Cross the isolated preload
// boundary once per reply and share that copy with the interested views.
const listeners=new Set<(reply:HostReply)=>void>()
native?.subscribe(reply=>{for(const listener of listeners)listener(reply)})
export function onReply(listener:(reply:HostReply)=>void){
 listeners.add(listener)
 return ()=>{listeners.delete(listener)}
}

const saved=native?.init.prefs
export const preferences:Preferences={
 theme:saved?.theme==='dark'||saved?.theme==='system'?saved.theme:'light',
 palette:saved?.palette==='blue'?'blue':'ember',
 auto:saved?.auto===true
}

// A new renderer always reads current routing, consent and history from the host.
// Only view state survives releasing a clean window to the tray.
const view=native?.init.session
const filter=view?.filter
export const restored:Session={
 page:view&&['概览','规则','代理','连接','设置'].includes(view.page)?view.page:'概览',
 manualRail:typeof view?.manualRail==='boolean'?view.manualRail:null,
 filter:typeof filter==='string'?filter:filter&&typeof filter.path==='string'?
    {path:filter.path,ruleId:typeof filter.ruleId==='string'?filter.ruleId:undefined}:'',
 onlyThisRun:view?.onlyThisRun===true,
 ruleQuery:typeof view?.ruleQuery==='string'?view.ruleQuery:'',
 collapsed:Array.isArray(view?.collapsed)?view.collapsed.filter(id=>typeof id==='string'):[]
}
