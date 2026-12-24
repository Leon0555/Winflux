import {type Config,routeName} from './Routing'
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
 const proxyIds=new Set(proxies.map(({old,next})=>(next??old)!.id))
 const affected=draft.rules.filter(r=>r.enabled&&proxyIds.has(r.route)).length
 const impact=affected?'影响 '+affected+' 个应用 · ':''
 let delta=''
 if(dirty>1)delta=dirty+' 项更改'+(running?'待应用':'待保存')+(affected?' · 代理变更影响 '+affected+' 个应用':'')
 else if(rules.length){
   const {old,next}=rules[0]
   const parent=old?.follow&&saved.rules.find(r=>r.id===old.follow)
   const source=parent&&!next?.follow?'跟随 '+appName(parent):old?.enabled?routeName(saved,old.route):'停用'
   const from=old?source+' → ':'新增 · '
   if(!next){
     delta='删除规则「'+appName(old!)+'」'
   }else if(old&&old.app!==next.app)delta='更换程序路径 · '+appName(next)
   else{
     const independent=parent&&!next.follow?'独立规则 · ':''
     delta=appName(next)+'　'+from+independent+(next.enabled?routeName(draft,next.route):'停用')
   }
 }else if(proxies.length){
   const {old,next}=proxies[0]
   delta=next?impact+(old?'修改':'添加')+'代理「'+next.name+'」':'删除代理「'+old!.name+'」'
 }
 return {dirty,delta,proxyIds,rulesChanged:rules.length>0}
}

export function ChangeSummary({title,detail,alert}:{title?:string;detail?:string;alert:boolean}){
 return <div className="summary" role={alert?'alert':'status'}>
   <strong className={alert?'danger':undefined}>{title}</strong>
   {detail&&<p>{detail}</p>}
 </div>
}
