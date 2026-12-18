import type {ReactNode} from 'react'
import {Button} from '@astryxdesign/core/Button'
import {CircleAlert,Clock3} from 'lucide-react'
import {type Config,routeName} from '../../mocks/fixtures'
import {appName} from './Picker'

// Compare by identity so removing one row doesn't mark every subsequent row dirty.
function diff<T>(saved:T[],draft:T[],id:(item:T)=>string){
 const before=new Map(saved.map(item=>[id(item),item]))
 const after=new Map(draft.map(item=>[id(item),item]))
 const changes=[]
 for(const key of new Set([...before.keys(),...after.keys()])){
   const old=before.get(key),next=after.get(key)
   if(JSON.stringify(old)!==JSON.stringify(next))changes.push({old,next})
 }
 return changes
}

export function describeChanges(saved:Config,draft:Config,running:boolean){
 const rules=diff(saved.rules,draft.rules,r=>r.id??r.app)
 const proxies=diff(saved.proxies,draft.proxies,p=>p.id)
 const dirty=rules.length+proxies.length
 let delta=''
 if(dirty>1)delta=dirty+' 项更改'+(running?'待应用':'待保存')
 else if(rules.length){
   const {old,next}=rules[0]
   const from=old?(old.enabled?routeName(saved,old.route):'停用')+' → ':'新增 · '
   delta=old&&next&&old.app!==next.app?'更换程序路径 · '+appName(next):next?appName(next)+'　'+from+(next.enabled?routeName(draft,next.route):'停用'):'删除规则「'+appName(old!)+'」'
 }else if(proxies.length){
   const {old,next}=proxies[0]
   const apps=draft.rules.filter(r=>r.enabled&&r.route===next?.id).map(appName)
   delta=next?(old?'修改':'添加')+'代理「'+next.name+'」'+(apps.length?' · 影响 '+apps.join('、'):''):'删除代理「'+old!.name+'」'
 }
 return {dirty,delta}
}

type FeedbackProps={
 dirty:number;delta:string;issue:string;unknown:boolean;edits:number;running:boolean
 actions:ReactNode;recheck:()=>void;retry:()=>void
}
export function Feedback({dirty,delta,issue,unknown,edits,running,actions,recheck,retry}:FeedbackProps){
 const limit=edits>=20?'本次已应用 20 次。请停止后重新启动。':edits===19?'本次运行还可应用 1 次更改。':''
 if(!dirty&&!unknown&&!limit)return null
 const title=unknown?'无法确认换线结果':issue||delta||limit
 const detail=unknown||issue?delta:dirty?(limit||'仅对新连接生效，已有连接保持原线路。'):''
 return <section className="decision" aria-label="更改操作">
   {unknown?<Clock3 size={17} aria-hidden="true"/>:issue?<CircleAlert className="danger" size={17} aria-hidden="true"/>:null}
   <div className="summary" role={issue||unknown?'alert':'status'}>
     <strong title={title} className={issue?'danger':undefined}>{title}</strong>
     {detail&&<p title={detail}>{detail}</p>}
   </div>
   <div className="tools">
    {unknown?<Button label="重新核查" onClick={recheck}/>:!dirty?null:running?actions:<Button label="重试保存" variant="primary" onClick={retry}/>}
   </div>
 </section>
}
