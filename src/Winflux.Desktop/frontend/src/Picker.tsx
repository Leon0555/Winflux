import {Fragment,useEffect,useEffectEvent,useState,type ReactElement} from 'react'
import {Tooltip} from '@astryxdesign/core/Tooltip'
import {Button} from '@astryxdesign/core/Button'
import {Selector} from '@astryxdesign/core/Selector'
import {TextInput} from '@astryxdesign/core/TextInput'
import {AppWindow,FolderOpen,Search,FilePlus2} from 'lucide-react'
import type {Rule} from './Routing'
import {native,onReply,type AppItem as Item,type HostReply} from './Host'

export const appName=(r:Pick<Rule,'app'|'name'>)=>r.name||r.app.split('\\').pop()||r.app

export function AppPath({path,children}:{path:string;children:ReactElement}){
 if(!/[\\/]/.test(path))return children
 return <Tooltip hasHoverIndication={false} delay={360} focusTrigger="always"
   content={<span className="fullAppPath" dir="ltr">{path.split(/(?<=[\\/])/).map((part,i)=>
     <Fragment key={i}>{i>0&&<wbr/>}{part}</Fragment>)}</span>}>{children}</Tooltip>
}

const key=(s:string)=>s.toLowerCase()
// Keep the version directory and executable visible when paths share a long prefix.
function ApplicationPath({path}:{path:string}){
 const cut=path.lastIndexOf('\\',path.lastIndexOf('\\')-1)+1
 return <small className="applicationPath" dir="ltr">
   <span>{path.slice(0,cut)}</span><span dir="rtl"><bdi dir="ltr">{path.slice(cut)}</bdi></span>
 </small>
}
export function AppIcon({icon}:{icon?:string}){
 return icon?.startsWith('data:image/png;base64,')?<img width="30" height="30" className="realIcon" src={icon} alt=""/>:
   <span className="appIcon generic"><AppWindow size={19} strokeWidth={2.1}/></span>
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
  const listen=(data:HostReply)=>{
   if((data.op==='daily.result'||data.op==='daily.tray')&&(data.status==='startPath'||data.status==='applyPath'))inspect()
   if(data.op!=='restore'||!data.rows)return
   const entries:Record<string,string>={}
   for(const row of data.rows){
    if(!row.icon)continue
    entries[key(row.path)]=row.icon
   }
   set(current=>({...current,...entries}))
   if(data.unresolved){
    const resolved=data.rows.map(r=>key(r.path)),unresolved=data.unresolved.map(key)
    mark(current=>{
     const next=new Set(current)
     for(const path of resolved)next.delete(path)
     for(const path of unresolved)next.add(path)
     return next
    })
   }
  }
  const unsubscribe=onReply(listen)
  inspect()
  return unsubscribe
 },[paths])
 return {image:(id:string)=>images[key(id)],unresolved:(id:string)=>missing.has(key(id))}
}
type Props={rules:Rule[];replace?:Rule;options:{value:string;label:string}[];route:string;select:(route:string)=>void;cancel:()=>void;add:(rules:Rule[])=>void;selected:Rule[];pick:(rules:Rule[])=>void}
export function Picker({rules,options,route,select,cancel,add,selected,pick,replace}:Props){
 const [rows,list]=useState<Item[]>([])
 const [manual,update]=useState<Item[]>([])
 const [loading,load]=useState(!!native),[message,say]=useState(''),[drag,setDrag]=useState(false)
 const [tab,filter]=useState(replace&&selected.length?'已选':'全部'),[query,search]=useState('')
 const present=(id:string)=>rules.some(r=>key(r.app)===key(id))
 const chosen=(id:string)=>selected.some(r=>key(r.app)===key(id))
 const rule=(r:Item)=>({app:r.path,name:r.name,route,enabled:true})
 const receive=useEffectEvent((data:HostReply)=>{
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
 })
 useEffect(()=>{
   if(!native)return
   const unsubscribe=onReply(receive)
   native.postMessage({op:'catalog'})
   return unsubscribe
 },[])
 const all=new Map(rows.map(r=>[key(r.path),r]))
 for(const m of manual)if(!all.has(key(m.path)))all.set(key(m.path),m)
 for(const r of selected)if(!all.has(key(r.app)))all.set(key(r.app),{name:appName(r),path:r.app,running:false})
 const sources=new Set([...selected,...rules].map(r=>key(r.app)))
 const parent=(r:Item)=>r.parents?.find(p=>sources.has(key(p)))
 const related=(r:Item)=>!present(r.path)&&!!parent(r)
 const candidates=[...all.values()]
 const count=candidates.filter(related).length
 const tabs=count||tab==='关联'?['全部','运行中','关联','已选']:['全部','运行中','已选']
 const visible=candidates.filter(r=>tab==='已选'?chosen(r.path):
   (tab==='全部'||(tab==='运行中'?r.running:related(r)))&&key(r.name+' '+r.path).includes(key(query.trim())))
 return <div className={'picker'+(drag?' dragging':'')} onDragOver={e=>{e.preventDefault();setDrag(true)}} onDragLeave={e=>{if(!(e.relatedTarget instanceof Node)||!e.currentTarget.contains(e.relatedTarget))setDrag(false)}} onDrop={e=>{
   e.preventDefault();setDrag(false)
   if(!native?.postMessageWithAdditionalObjects){say('请在桌面窗口中点击「浏览文件」。');return}
   native.postMessageWithAdditionalObjects({op:'drop'},Array.from(e.dataTransfer.files))
 }}>
  <div className="lookup"><TextInput label="搜索应用或路径" isLabelHidden placeholder="搜索应用或路径" hasAutoFocus hasClear startIcon={<Search size={15}/>}
    value={tab==='已选'?'':query} onChange={value=>{if(tab==='已选')filter('全部');search(value)}}/>
   <Button label="浏览文件" icon={<FolderOpen size={16}/>} onClick={()=>native?native.postMessage({op:'browse'}):say('请使用 Winflux 桌面窗口选择本机文件。')}/></div>
  <div className="categories">{tabs.map(t=><button key={t} aria-pressed={tab===t} onClick={()=>filter(t)}>{t}{t==='已选'?' '+selected.length:t==='关联'?' '+count:''}</button>)}</div>
  <div className="catalog" key={tab+query}>
   {visible.map(r=><AppPath path={r.path} key={r.path}><label className="candidate" data-selected={chosen(r.path)}>
    <input type={replace?'radio':'checkbox'} name={replace?'replacement':undefined} checked={chosen(r.path)||(!replace&&present(r.path))} disabled={present(r.path)} onChange={e=>pick(e.target.checked?[...(replace?[]:selected),rule(r)]:selected.filter(s=>key(s.app)!==key(r.path)))}/>
    <AppIcon icon={r.icon}/><span><strong>{r.name}</strong>{r.path!==r.name&&<ApplicationPath path={r.path}/>}</span>
    {present(r.path)?<small>已添加</small>:related(r)?<small className="related" title={parent(r)}>关联 · {appName({app:parent(r)!})}</small>:r.running?<small className="ok">{r.background?'后台运行':'运行中'}</small>:null}
   </label></AppPath>)}
   {!visible.length&&<div className="empty">{loading?'正在读取本机应用…':tab==='已选'?'还没有选择应用':'没有匹配项，可浏览文件添加'}</div>}
  </div>
  {drag&&<div className="fileDrop"><FilePlus2 size={24}/>松开以添加 .exe 或 .lnk 文件</div>}
  {(message||replace||count>0)&&<span className={message?'danger':'muted'} role="status">{message||(replace?'仅更换路径，保留线路和启用状态。':'可确认归属的助手会自动跟随，单独勾选可指定其他线路。')}</span>}
  {replace?<span className="oldPath" title={replace.app}>原路径　{replace.app}</span>:
   <div className="pickerRoute"><strong>使用线路</strong><Selector label="使用线路" isLabelHidden value={route} options={options} onChange={select}/></div>}
  <footer><Button label="取消" onClick={cancel}/><Button label={replace?'更换程序':selected.length>1?'添加 '+selected.length+' 条规则':'添加规则'} variant="primary" isDisabled={!selected.length} onClick={()=>add(selected.map(r=>({...r,route})))}/></footer>
 </div>
}
