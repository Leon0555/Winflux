import {useEffect,useState} from 'react'
import {Button} from '@astryxdesign/core/Button'
import {Selector} from '@astryxdesign/core/Selector'
import {TextInput} from '@astryxdesign/core/TextInput'
import {AppWindow,FolderOpen,Flame,Globe2,Terminal} from 'lucide-react'
import {apps,type Rule} from '../../mocks/fixtures'

type Item={path:string;name:string;running:boolean;icon?:string;background?:boolean;parents?:string[]}
type Reply={op:string;rows?:Item[];unresolved?:string[];error?:string;cancel?:boolean;skipped?:number;status?:string;version?:string}
type Listener=(e:MessageEvent<Reply>)=>void
interface Bridge {
 postMessage:(message:{op:string;paths?:string[];requestId?:string;revision?:string;config?:import("../../mocks/fixtures").Config;confirmed?:boolean;proxyId?:string;ruleId?:string})=>void
 postMessageWithAdditionalObjects?:(message:{op:string},files:File[])=>void
 addEventListener:(type:'message',handler:Listener)=>void
 removeEventListener:(type:'message',handler:Listener)=>void
}
export const native=location.search?undefined:(window as Window & {chrome?:{webview?:Bridge}}).chrome?.webview
export const appName=(r:Pick<Rule,'app'|'name'>)=>r.name||r.app.split('\\').pop()||r.app
const key=(s:string)=>s.toLowerCase()
const demo=apps.map((name,i)=>({name,path:name,running:i<3}))
const samples=['msedge.exe','firefox.exe','windowsterminal.exe']
export function AppIcon({name,icon}:{name:string;icon?:string}){
 const n=apps.indexOf(name),Icon=[Globe2,Flame,Terminal][n]||AppWindow
 return icon?<img width="30" height="30" className="realIcon" src={icon} alt=""/>:<span className={'appIcon '+(['browser','flame','console'][n]||'generic')}><Icon size={19} strokeWidth={2.1}/></span>
}
export function useAppMetadata(rules:Rule[]){
 const [images,set]=useState<Record<string,string>>({})
 const [missing,mark]=useState(new Set<string>())
 const paths=rules.map(r=>r.app).filter(p=>p.includes('\\')).join('\0')
 useEffect(()=>{
  if(!native)return
  const files=paths?paths.split('\0'):[]
  function inspect(){
   for(let i=0;i<files.length;i+=128)native?.postMessage({op:'restore',paths:files.slice(i,i+128)})
  }
  const listen:Listener=({data})=>{
   if((data.op==='daily.result'||data.op==='daily.tray')&&(data.status==='startPath'||data.status==='applyPath'))inspect()
   if(!data.rows)return
   const entries:Record<string,string>={}
   for(const row of data.rows){
    if(!row.icon)continue
    entries[key(row.path)]=row.icon
    const i=samples.indexOf(key(row.path).split('\\').pop()!)
    if(i>=0)entries[key(apps[i])]=row.icon
   }
   set(current=>({...current,...entries}))
   if(data.op==='restore'&&data.unresolved){
    const resolved=data.rows.map(r=>key(r.path)),unresolved=data.unresolved.map(key)
    mark(current=>{
     const next=new Set(current)
     for(const path of resolved)next.delete(path)
     for(const path of unresolved)next.add(path)
     return next
    })
   }
  }
  native.addEventListener('message',listen)
  inspect()
  return ()=>native.removeEventListener('message',listen)
 },[paths])
 return {image:(id:string)=>images[key(id)],unresolved:(id:string)=>missing.has(key(id))}
}
type Props={rules:Rule[];replace?:Rule;options:{value:string;label:string}[];route:string;select:(route:string)=>void;cancel:()=>void;add:(rules:Rule[])=>void;selected:Rule[];pick:(rules:Rule[])=>void}
export function Picker({rules,options,route,select,cancel,add,selected,pick,replace}:Props){
 const [rows,list]=useState<Item[]>(native?[]:demo)
 const [manual,update]=useState<Item[]>([])
 const [loading,load]=useState(!!native),[message,say]=useState(''),[drag,setDrag]=useState(false)
 const [tab,filter]=useState(replace&&selected.length?'已选':'全部'),[query,search]=useState('')
 const present=(id:string)=>rules.some(r=>key(r.app)===key(id))
 const chosen=(id:string)=>selected.some(r=>key(r.app)===key(id))
 const rule=(r:Item)=>({app:r.path,name:r.name,route,enabled:true})
 useEffect(()=>{
   if(!native)return
   native.postMessage({op:'catalog'})
 },[])
 useEffect(()=>{
   if(!native)return
   const receive:Listener=({data})=>{
    if(!['catalog','drop','browse'].includes(data.op)||data.cancel)return
    if(data.op==='catalog')load(false)
    if(data.error){say(data.error);return}
    if(!data.rows)return
    if(data.op==='catalog'){list(data.rows);return}
    const items=data.rows.filter(item=>!present(item.path)&&!chosen(item.path))
    if(replace&&items.length!==1){say(items.length?'请只选择一个程序。':'所选程序已添加或无法读取。');return}
    update(old=>[...items,...old.filter(r=>!items.some(i=>key(i.path)===key(r.path)))])
    pick([...(replace?[]:selected),...items.map(rule)])
    filter('已选');search('')
    say(data.skipped?'已跳过重复项或无效文件，请选择本机 .exe 或指向它的快捷方式。':items.length?'':'所选应用已在列表中。')
   }
   native.addEventListener('message',receive)
   return ()=>native.removeEventListener('message',receive)
 })
 const all=new Map(rows.map(r=>[key(r.path),r]))
 for(const m of manual)if(!all.has(key(m.path)))all.set(key(m.path),m)
 for(const r of selected)if(!all.has(key(r.app)))all.set(key(r.app),{name:appName(r),path:r.app,running:false})
 const sources=new Set([...selected,...rules].map(r=>key(r.app)))
 const parent=(r:Item)=>r.parents?.find(p=>sources.has(key(p)))
 const related=(r:Item)=>!present(r.path)&&!!parent(r)
 const candidates=[...all.values()]
 const count=candidates.filter(related).length
 const tabs=count||tab==='关联'?['全部','运行中','关联','已选']:['全部','运行中','已选']
 const visible=candidates.filter(r=>(tab==='全部'||(tab==='运行中'?r.running:tab==='关联'?related(r):chosen(r.path)))&&key(r.name+' '+r.path).includes(key(query.trim())))
 return <div className={'picker'+(drag?' dragging':'')} onDragOver={e=>{e.preventDefault();setDrag(true)}} onDragLeave={e=>{if(!(e.relatedTarget instanceof Node)||!e.currentTarget.contains(e.relatedTarget))setDrag(false)}} onDrop={e=>{
   e.preventDefault();setDrag(false)
   if(!native?.postMessageWithAdditionalObjects){say('请在桌面窗口中点击「浏览文件」。');return}
   native.postMessageWithAdditionalObjects({op:'drop'},Array.from(e.dataTransfer.files))
 }}>
  <div className="lookup"><TextInput label="搜索应用或路径" isLabelHidden placeholder="搜索应用或路径" value={query} onChange={search}/><Button label="浏览文件" icon={<FolderOpen size={16}/>} onClick={()=>native?native.postMessage({op:'browse'}):say('请使用 Winflux 桌面窗口选择本机文件。')}/></div>
  <div className="categories">{tabs.map(t=><button key={t} aria-pressed={tab===t} onClick={()=>{filter(t);search('')}}>{t}{t==='已选'?' '+selected.length:t==='关联'?' '+count:''}</button>)}</div>
  <div className="catalog" key={tab+query}>
   {visible.map(r=><label className="candidate" key={r.path} title={r.path} data-selected={chosen(r.path)}>
    <input type={replace?'radio':'checkbox'} name={replace?'replacement':undefined} checked={chosen(r.path)||(!replace&&present(r.path))} disabled={present(r.path)} onChange={e=>pick(e.target.checked?[...(replace?[]:selected),rule(r)]:selected.filter(s=>key(s.app)!==key(r.path)))}/>
    <AppIcon name={r.name} icon={r.icon}/><span><strong>{r.name}</strong>{r.path!==r.name&&<small dir="ltr">{r.path}</small>}</span>
    {present(r.path)?<small>已添加</small>:related(r)?<small className="related" title={parent(r)}>关联 · {appName({app:parent(r)!})}</small>:r.running?<small className="ok">{r.background?'后台运行':'运行中'}</small>:null}
   </label>)}
   {!visible.length&&<div className="empty">{loading?'正在读取本机应用…':tab==='已选'?'还没有选择应用':'没有匹配项，可浏览文件添加'}</div>}
  </div>
  <span className={message?'danger':'muted'} role="status">{message||(replace?'只更换程序路径，保留原来的线路和启用状态。':count?'能确认归属的后台助手会自动跟随。也可以单独勾选，为它指定线路。':'也可将 .exe 或 .lnk 文件拖到这里，支持多选。')}</span>
  {replace?<span className="oldPath" title={replace.app}>原路径　{replace.app}</span>:<Selector label="使用线路" value={route} options={options} onChange={select}/>}
  <footer><Button label="取消" onClick={cancel}/><Button label={replace?'更换程序':selected.length>1?'添加 '+selected.length+' 条规则':'添加规则'} variant="primary" isDisabled={!selected.length} onClick={()=>add(selected.map(r=>({...r,route})))}/></footer>
 </div>
}
