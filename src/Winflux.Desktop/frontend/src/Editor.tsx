import {useEffect,useLayoutEffect,useRef,useState} from 'react'
import {Button} from '@astryxdesign/core/Button'
import {ChangeSummary,describeChanges} from './Feedback'
import type {PathChange,Snapshot,useService} from './Service'
import {native,onReply,type HostReply} from './Host'
import {endpoint,type Config,type ProxyEntry} from './Routing'

type Reply=HostReply&{requestId:string;status:string}
type Login={id:string;protocol:string;address:string;port:string;username:string;password:string}
type Job={revision:string;config:Config;confirmed:boolean}
const reasons:Record<string,string>={
 rejected:'新配置已保存，当前仍使用原线路。',
 failed:'启动失败，请核查后台状态。',limit:'本次已应用 20 次，请停止并重新启动代理。',
 empty:'请至少保留一条启用的规则。',unsupported:'当前后台暂不支持在线应用。',
 refused:'后台拒绝了操作，请检查配置与运行状态。',
 startPath:'代理未启动。请在规则页重新选择或停用无法读取的程序。',
 applyPath:'有程序路径无法读取，原线路仍生效。请重新选择程序或停用对应规则。',
 pathChanged:'程序路径又有变化，请核对最新路径后重新应用。',
 ownerCheck:'无法识别连接所属的应用，代理未启动。请检查后台服务后重试。',
 conflict:'配置已在其他窗口更改。当前编辑已保留。',
 running:'运行状态已变化，未保存。请停止代理后重试。',
 invalid:'配置无效，编辑已保留。请检查地址、应用路径和数量。',
 credentialUnavailable:'无法使用已保存的认证信息。请编辑代理，重新输入账号和密码。',
 consent:'请先确认代理范围。'
}

function send(message:{op:string;revision:string;config?:Config;confirmed?:boolean;proxyId?:string;runId?:string|null;activeRevision?:string|null;publication?:string|null;epoch?:string;through?:string;pathUpdates?:PathChange[];login?:Login}){
 return new Promise<Reply>(resolve=>{
   const requestId=crypto.randomUUID()
   function finish(reply:Reply){
     clearTimeout(timeout);unsubscribe();resolve(reply)
   }
   function receive(data:HostReply){
     if(data?.op==='daily.result'&&data.requestId===requestId&&typeof data.status==='string')finish(data as Reply)
   }
   const unavailable=()=>finish({op:'daily.result',requestId,status:'unavailable'})
   const timeout=setTimeout(unavailable,17000)
   const unsubscribe=onReply(receive)
   try{if(native)native.postMessage({...message,requestId});else unavailable()}catch{unavailable()}
 })
}

export function useEditor(service:ReturnType<typeof useService>,modal:string,tell:(message:string)=>void,auto:boolean){
 const [job,setJob]=useState<Job|null>(null)
 const [issue,setIssue]=useState('')
 const [probe,setProbe]=useState('')
 const [results,setResults]=useState<Record<string,{key:string;label:string;time:string}>>({})
 const [approved,approve]=useState(false)
 const working=useRef(false)
 const open=!!modal
 const [online,stage]=useState<{base:Snapshot;config:Config;operation?:string|null}|null>(null)
 const [action,act]=useState('')
 const [warning,warn]=useState('')
 const [stopAttempt,markStop]=useState<string|null>(null)
 const {data,running,stopped}=service
 // Keep probes only for unchanged endpoints in the last confirmed configuration.
 useEffect(()=>{
   const proxies=data?.config.proxies
   if(!proxies)return
   setResults(prev=>{
     const keep=Object.entries(prev).filter(([id,result])=>proxies.some(p=>p.id===id&&endpoint(p)===result.key))
     return keep.length===Object.keys(prev).length?prev:Object.fromEntries(keep)
   })
 },[data?.config.proxies])
 const waiting=!!action
 const blocked=!!job||!!probe||waiting
 const applying=data?.phase==='Applying'||data?.phase==='Unknown'
 const stale=!!online&&(!data||data.revision!==online.base.revision||
   (!stopped&&(data.runId!==online.base.runId||data.activeRevision!==online.base.activeRevision||data.publication!==online.base.publication)))
 const live=running&&stopAttempt!==data?.runId&&!applying&&!data?.stopPending&&!!data?.publication&&!!data?.activeRevision
 // The native watcher owns automatic changes, including while this window is closed.
 // A pending manual edit can include a verified path change in its single Apply.
 const draft=online?.config??data?.config
 const moves=!stale&&!data?.different&&(live||stopped)&&draft
   ?data?.paths?.updates.filter(m=>draft.rules.some(r=>r.id===m.id&&r.app===m.from)&&
       !draft.rules.some(r=>r.app.toLowerCase()===m.to.toLowerCase()))??[]:[]
 const updating=live&&!!moves.length&&!!data&&!!draft
 const decision=updating&&(online||data.autoIssue)?{base:online?.base??data,config:{...draft,rules:draft.rules.map(r=>{
   const move=moves.find(m=>m.id===r.id)
   return move?{...r,app:move.to}:r
 })}}:online
 const enabled=!blocked&&!stale&&(stopped?!online:live)
 useLayoutEffect(()=>{
   service.locked.current=(blocked&&!(job&&issue&&!waiting))||open
 },[blocked,open,service.locked,issue,job,waiting])
 const retryStop=!!data?.runId&&!stopped&&(data.stopPending||stopAttempt===data.runId)
 const canStop=!!data?.runId&&!stopped&&data.state!=='Unavailable'
 const canStart=stopped&&!!data?.config.rules.some(r=>r.enabled)&&!online&&!job
 const powerLabel=canStop?(retryStop?'重试停止':'停止代理'):!stopped?'重新核查':service.failure?'重试启动':'启动代理'
 const powerDisabled=waiting||!!probe||(!canStop&&(stopped?!canStart:service.loading))
 const title=action==='stop'?'正在停止代理':action==='start'?'正在启动代理':action==='apply'?'正在应用更改':
   retryStop?'停止待确认':service.title
 const hint=retryStop?'尚未确认停止，请重新核查或重试停止。':service.hint||
   (stopped&&moves.length?'启动时将自动更新 '+moves.length+' 条程序路径。':'')
 const first=useRef(native?.init.first===true&&auto)
 useEffect(()=>{
   if(!first.current||service.loading)return
   first.current=false
   if(canStart&&!open&&!service.failure)void execute('start')
 },[service.loading])
 useEffect(()=>{
   if(stopped&&stopAttempt){markStop(null);warn('')}
   if(!online?.operation||!data||data.runId!==online.base.runId||data.operation!==online.operation||!running)return
   if(data.phase==='Confirmed'&&data.activeRevision===data.revision&&data.publication!==online.base.publication){
     stage(null);warn('');tell('已应用，新连接使用新规则')
   }else if(data.phase==='Rejected'&&data.publication===online.base.publication){
     stage({base:data,config:online.config});warn(reasons.rejected)
   }
 },[data,online,running,stopped,stopAttempt])
 async function execute(kind:'start'|'stop'|'apply'){
   if(working.current||!data)return
   const apply=kind==='apply'
   if(apply&&(!decision||stale||!live||data.applied>=20))return
   if(kind==='start'&&!canStart||kind==='stop'&&!canStop)return
   working.current=true;service.pause();act(kind);warn('');tell('')
   const reply=await send({op:'daily.'+kind,revision:data.revision,runId:data.runId,
     ...(apply?{config:decision!.config,activeRevision:data.activeRevision,publication:data.publication,
       ...(updating?{pathUpdates:moves}:{})}:{})})
   working.current=false;act('');service.locked.current=false
   const view=reply.view??null
   if(!['ownerCheck','startPath','applyPath'].includes(reply.status))service.replace(view)
   if(kind==='stop')markStop(reply.status==='stopped'?null:data.runId)
   if(reply.status==='applied'){stage(null);tell('已应用，新连接使用新规则')}
   else if(reply.status==='started')tell(reply.pathNotice?'代理已启动 · '+reply.pathNotice:'代理已启动')
   else if(reply.status==='stopped')tell('代理已停止')
   else{
     if(apply&&decision){
       if(reply.status==='rejected'&&view)stage({base:view,config:decision.config})
       else if(reply.operation)stage({...decision,operation:reply.operation})
     }
     if(!view?.driverCode&&kind!=='stop')warn(reasons[reply.status]||'操作结果待确认，请重新核查。')
   }
   service.refresh()
 }
 async function clearHistory(){
   if(working.current||!data?.epoch||!data.through)return
   working.current=true;service.pause();act('clear');warn('');tell('')
   const reply=await send({op:'daily.clear',revision:data.revision,epoch:data.epoch,through:data.through})
   working.current=false;act('');service.locked.current=false
   if(reply.status==='cleared')tell('已清空此前的连接记录')
   else warn('尚未确认清空结果，请重新核查。')
   service.refresh()
 }
 const power=()=>canStop?execute('stop'):stopped?execute('start'):service.refresh()
 const dirty=decision?describeChanges(decision.base.config,decision.config,!stopped):null
 const delta=updating?(online?dirty!.delta+'，含 ':'发现新版，')+moves.length+' 条程序路径待更新':dirty?.delta
 const capped=running&&(data?.applied??0)>=20
 const message=online&&(!data||applying)?'正在核查运行状态，草稿已保留。':stale?'后台状态已变化。请核对当前配置，草稿尚未覆盖后台。':
   warning||(capped?'本次已应用 20 次，请停止并重新启动代理。':!online&&running?data?.autoIssue:'')
 const hasRecheck=!!warning&&!(decision&&!stale&&live)&&!job&&!(online&&!stale&&stopped&&data)
 const rejected=!!decision&&!stale&&live&&warning===reasons.rejected
 const changes=(decision||message)?<section className="decision" aria-label="更改操作">
   <ChangeSummary title={message||delta} alert={!!message}
     detail={!decision?undefined:rejected?(capped?'本次应用次数已用完，重启代理后生效。':'可重新应用，或在下次启动代理时生效。'):message?delta:stopped?'代理已停止，修改仍保留在此窗口。':updating?'应用前新版可能直接联网。已有连接保持原线路。':'仅对新连接生效，已有连接保持原线路。'}/>
   <div className="tools">
    {online&&<Button variant="ghost" label={rejected?'稍后处理':stale||data?.different?'放弃草稿':'撤销'} isDisabled={waiting}
      onClick={()=>{stage(null);warn('');service.refresh()}}/>}
    {online&&!stale&&stopped&&data?<Button label="保存修改" variant="primary" isDisabled={waiting}
      onClick={()=>{stage(null);warn('');void submit({revision:data.revision,config:online.config,confirmed:false})}}/>:
    decision&&!stale&&live?<Button label={rejected?'重新应用':'应用 '+dirty!.dirty+' 项更改'} variant="primary" isDisabled={waiting||capped}
      isLoading={action==='apply'} onClick={()=>execute('apply')}/>:
    hasRecheck&&<Button label="重新核查" isDisabled={waiting} onClick={()=>{warn('');service.refresh()}}/>}
   </div>
 </section>:null
 const revision=service.data?.revision
 const needsConsent=revision==='0'&&!approved
 async function submit(task:Job){
   if(working.current)return
   working.current=true;service.pause()
   setIssue('');setJob(task);tell('')
   const reply=await send({op:'daily.save',...task})
   working.current=false
   if(reply.status==='saved'&&reply.revision){
     service.saved(reply.revision,task.config)
     setJob(null);tell('已自动保存')
   }else setIssue(reply.status)
 }
 function change(config:Config){
   if(!enabled||!revision||needsConsent)return
   const rules=config.rules.map(r=>r.id?r:{...r,id:crypto.randomUUID()})
   if(live&&data){
     const base=online?.base??data
     const next={...config,rules}
     stage(describeChanges(base.config,next,true).dirty?{base,config:next}:null)
     warn('');tell('');return
   }
   void submit({revision,config:{...config,rules},confirmed:approved})
 }
 async function protect(p:ProxyEntry,username:string,password:string){
   if(!enabled||!revision||working.current)return
   const {id,protocol,address,port}=p
   const reply=await send({op:'daily.protect',revision,login:{id,protocol,address,port,username,password}})
   return reply.status==='protected'&&reply.auth&&/^[A-F0-9]{64}$/.test(reply.auth)?reply.auth:undefined
 }
 async function test(p:ProxyEntry){
   if(!enabled||!stopped||working.current||!revision)return
   service.pause();working.current=true;setProbe(p.id)
   const reply=await send({op:'daily.test',revision,proxyId:p.id})
   working.current=false
   const label=reply.status==='passed'?'测试通过':reply.status==='authFailed'?(p.auth?'认证失败':'需要认证'):reply.status==='tlsFailed'?'TLS 验证失败':reply.status==='failed'?'测试失败':'暂时无法测试'
   const time=new Date().toTimeString().slice(0,5)
   setResults(prev=>({...prev,[p.id]:{key:endpoint(p),label,time}}))
   setProbe('')
   if(reply.status==='conflict'||reply.status==='running'){
     tell('配置或运行状态已改变，正在重新读取')
     service.locked.current=false;service.refresh()
   }
 }
 function discard(){
   setJob(null);setIssue('');service.locked.current=false;service.refresh()
 }
 const feedback=job?<section className="decision" aria-label="保存配置">
   <div className="summary" role={issue?'alert':'status'}>
    <strong className={issue?'danger':undefined}>{issue?(reasons[issue]||'无法确认保存结果，编辑已保留。'):'正在保存…'}</strong>
   </div>
   {issue&&<div className="tools">
     <Button variant="ghost" label="放弃编辑并刷新" onClick={discard}/>
     {issue!=='conflict'&&<Button variant="primary" label="重试保存" onClick={()=>submit(job)}/>}
   </div>}
 </section>:changes
 return {pending:blocked||open||!!online,protect,clearHistory,hasRecheck,power,powerLabel,powerDisabled,title,hint,change,enabled,blocked,needsConsent,approve,feedback,moves,draft:job?.config??online?.config,test,probe,
   result:(p:ProxyEntry)=>results[p.id]?.key===endpoint(p)?results[p.id]:undefined}
}
