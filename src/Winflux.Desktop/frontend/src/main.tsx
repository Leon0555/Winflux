import {useEffect,useLayoutEffect,useState, type ReactNode} from 'react'
import {createRoot} from 'react-dom/client'
import {Desktop,WindowControls,useDesktop,useFirstPaint} from './Desktop'
import {useAppKeys} from '@serein/layouts'
import {Button} from '@astryxdesign/core/Button'
import {Selector} from '@astryxdesign/core/Selector'
import {describeChanges} from './Feedback'
import {Dialog,DialogHeader} from '@astryxdesign/core/Dialog'
import {Tooltip} from '@astryxdesign/core/Tooltip'
import {LogSearch,useRuleView} from './RuleView'
import {Switch} from '@astryxdesign/core/Switch'
import {LayoutDashboard,Network,ArrowRightLeft,Settings2,Layers3,Power,Plus,ArrowUpRight,ChevronRight,Sun,Moon,Monitor,CircleAlert,Clock3,Check,Trash2,Pen,ShieldBan,CornerUpRight,Server} from 'lucide-react'
import {AppIcon,AppPath,Picker,appName,useAppMetadata} from "./Picker"
import {type Rule,editRule,ruleRows,routeName,type ProxyEntry,type Config,type RecordItem} from './Routing'
import {native,restored} from './Host'
import {useEditor} from './Editor'
import {useService} from './Service'
import {ProxyForm} from './ProxyForm'
import {ProjectLinks,useRelease,VersionRow} from './Release'
import {IconButton} from '@astryxdesign/core/IconButton'
import {PanelLeftOpen,PanelLeftClose} from 'lucide-react'
import {Badge} from '@astryxdesign/core/Badge'
import {AnimatePresence} from 'motion/react'
import {Entry,Graphic,Selection} from './Appearance'
import '@serein/ui/styles.css'
import '@serein/layouts/styles.css'
import './style.css'

const pages=['概览','规则','代理','连接']
const icons=[LayoutDashboard,Layers3,Network,ArrowRightLeft]
const empty:Config={rules:[],proxies:[]}
const emptyProxy:ProxyEntry={id:'',name:'',address:'',port:'',protocol:'HTTP'}
// The host projects current-run records as 1 and older records as 0.
const currentRun=1
const samePath=(a:string,b:string)=>a.toLowerCase()===b.toLowerCase()
const routeOptions=(c:Config)=>[...c.proxies.map(p=>({label:p.name,value:p.id})),{label:'直连',value:'direct'},{label:'阻止',value:'block'}]
function Modal({title,close,children}:{title:string;close:()=>void;children:ReactNode}){
 return <Dialog isOpen purpose="form" width={title==='添加应用'||title==='重新选择程序'?612:450} maxHeight="calc(100dvh - 32px)" onOpenChange={v=>{if(!v)close()}}>
   <DialogHeader title={title} onOpenChange={v=>{if(!v)close()}}/>
   <div className="form">{children}</div>
   <WindowControls inDialog/>
 </Dialog>
}

function Winflux(){
 const [page,go]=useState(restored.page),[selected,pick]=useState<Rule[]>([])
 const [railOverride,setRailOverride]=useState(restored.manualRail)
 const [narrow,setNarrow]=useState(()=>matchMedia('(max-width:960px)').matches)
 const railOpen=railOverride??!narrow
 const railAction=railOpen?'收起侧栏':'展开侧栏'
 useEffect(()=>{
   const query=matchMedia('(max-width:960px)')
   const resize=()=>{setNarrow(query.matches);setRailOverride(null)}
   query.addEventListener('change',resize)
   return ()=>query.removeEventListener('change',resize)
 },[])
 useAppKeys({sidebar:()=>setRailOverride(!railOpen),settings:()=>go('设置')})
 const [route,select]=useState(''), [filter,search]=useState(restored.filter)
 const historyRuleId=page==='连接'&&typeof filter==='object'?filter.ruleId:undefined
 const [notice,tell]=useState('')
 const service=useService(historyRuleId,tell)
 const {design,palette,theme,auto,remember,chooseMode,pageEntry}=useDesktop(page,tell)
 const [modal,show]=useState('')
 const updates=useRelease(tell)
 const [removeApp,setRemoveApp]=useState('')
 const [proxy,fields]=useState(emptyProxy), [error,invalid]=useState('')
 const [onlyThisRun,limit]=useState(restored.onlyThisRun)
 const editor=useEditor(service,modal,tell,auto)
 const locked=!editor.enabled
 const config=service.data?.config??empty
 const draft=editor.draft??config
 const {running,unknown}=service
 const needsReview=!!editor.draft||!!service.data?.autoIssue||(service.data?.applied??0)>=20
 const moveLabel=!running?'启动时更新路径':needsReview?'新版路径待应用':'正在更新路径'
 const changingHistory=!!service.data&&(service.data.historyRuleId??undefined)!==historyRuleId
 const history=changingHistory?[]:service.data?.history??[]
 const failure=editor.title!=='正在启动代理'&&service.failure
 const {dirty,proxyIds,rulesChanged}=describeChanges(config,draft,running)
 const activeRules=new Map(config.rules.map(r=>[r.id??r.app,r]))
 const rules=draft.rules, enabled=config.rules.filter(r=>r.enabled)
 const view=useRuleView(page==='规则',!!modal,draft)
 useLayoutEffect(()=>{
   native?.state(editor.pending,{
     page,manualRail:railOverride,filter,onlyThisRun,ruleQuery:view.query,collapsed:Array.from(view.groups)
   })
 },[editor.pending,page,railOverride,filter,onlyThisRun,view.query,view.groups])
 useFirstPaint(!service.data&&service.loading)
 const rows=page==='规则'?ruleRows(rules,activeRules,view.collapsed,view.matches):[]
 const overview=page==='概览'?ruleRows(config.rules,activeRules,new Set()).filter(row=>!row.owner).slice(0,3):[]
 const duplicate=(r:Rule)=>rules.some(x=>x!==r&&appName(x).toLowerCase()===appName(r).toLowerCase())
 const ruleLabel=(r:Rule)=>duplicate(r)?appName(r)+' · '+r.app:appName(r)
 const {image,unresolved}=useAppMetadata(rules)
 const [replacement,setReplacement]=useState<Rule>()
 const pathMissing=(r:Rule)=>unresolved(r.app)||!!(r.id&&activeRules.get(r.id)?.app===r.app&&service.data?.paths?.missing.includes(r.id))
 const suggestion=(r:Rule)=>service.data?.paths?.suggestions.find(s=>s.id===r.id&&s.from===r.app&&
   !rules.some(other=>samePath(other.app,s.to)))
 const replaceApp=(r:Rule)=>{
   const candidate=suggestion(r)
   setReplacement(r);pick(candidate?[{...r,app:candidate.to,name:undefined}]:[]);select(r.route);show('rule')
 }
 const labelFor=(id:string)=>appName(rules.find(r=>samePath(r.app,id))??{app:id})
 const newUser=!locked&&!rules.length&&!draft.proxies.length
 const {needsConsent,change}=editor
 const close=()=>{show('');invalid('');setRemoveApp('');setReplacement(undefined);pick([])}
 // A rule scopes the view to one executable. Typing returns to ordinary text search.
 const focusLog=(rule?:Rule)=>{search(rule?{path:rule.app,ruleId:rule.id}:'');limit(false);go('连接')}
 const filterPath=typeof filter==='string'?undefined:filter.path
 const filterText=typeof filter==='string'?filter:''
 const needle=filterText.trim().toLowerCase()
 const matchesLog=(path:string)=>filterPath?samePath(path,filterPath):
   !needle||path.toLowerCase().includes(needle)||labelFor(path).toLowerCase().includes(needle)
 useEffect(()=>{if(!notice)return;const t=setTimeout(()=>tell(''),2600);return()=>clearTimeout(t)},[notice])
 function update(i:number,patch:Partial<Config['rules'][number]>){
   const original=activeRules.get(rules[i].id??rules[i].app)
   change({...draft,rules:editRule(rules,i,patch,original)})
 }
 function openProxy(p?:ProxyEntry){
   if(!p&&needsConsent){show("consentProxy");return}
   fields(p||{...emptyProxy,id:crypto.randomUUID()});invalid('');show('proxy')
 }
 function validate(p:ProxyEntry){
   if(!p.address.trim()||!/^([a-z0-9-]+\.)*[a-z0-9-]+$/i.test(p.address.trim())||(/^\d+(\.\d+)+$/.test(p.address)&&(p.address.split('.').length!==4||p.address.split('.').some(n=>+n>255))))return '请填写 IPv4 地址或域名'
   if(!/^\d{1,5}$/.test(p.port)||+p.port<1||+p.port>65535)return '端口范围为 1 至 65535'
   return ''
 }
 function validateProxy(p:ProxyEntry){
   return validate(p)||(p.name.length>128?'代理名称不能超过 128 个字符':!p.name?'请填写代理名称':draft.proxies.some(q=>q.id!==p.id&&q.name===p.name)||['直连','阻止'].includes(p.name)?'请换一个代理名称':'')
 }
 function finishProxy(p:ProxyEntry){
   change({...draft,proxies:draft.proxies.some(q=>q.id===p.id)?draft.proxies.map(q=>q.id===p.id?p:q):[...draft.proxies,p]})
   close()
 }
 function openRule(){if(needsConsent){show("consentRule");return}addApplications()}
 function addApplications(){tell('');pick([]);select(draft.proxies[0]?.id??'direct');show('rule')}
 const {title:state,powerLabel,powerDisabled,power:onPower}=editor
 const checkOnly=powerLabel==='重新核查'
 const recheck=!editor.hasRecheck&&(state==='状态未知'||state==='停止待确认')
   ?<Button label="重新核查" isDisabled={!native||editor.blocked} isLoading={service.loading} onClick={service.refresh}/>:null
 const head=(s:ReactNode,extra?:ReactNode)=><div className="heading"><h2>{s}</h2>{extra}</div>
 const link=(label:string,handler:()=>void)=><button className="link" onClick={handler}>{label}<ChevronRight size={15}/></button>
 const lastHandshake=(rule:Rule)=>history.find(h=>!h.previous&&h.run===currentRun&&(!h.ruleId||h.ruleId===rule.id)&&samePath(h.app,rule.app))
 const changed=(r:Rule)=>{
   const current=activeRules.get(r.id??r.app)
   return JSON.stringify(r)!==JSON.stringify(current)||!!current&&proxyIds.has(current.route)
 }
 function helperNotice(helpers:Rule[]){
   const failed=running&&!unknown&&service.data?.recordsAvailable
     ? helpers.filter(r=>{
       const active=activeRules.get(r.id??r.app)
       const last=active?.enabled&&lastHandshake(active)
       return last&&!last.ok&&config.proxies.some(p=>p.id===active.route&&p.name===last.via)
     }).length:0
   const pending=helpers.filter(r=>changed(r)||editor.moves.some(m=>m.id===r.id)).length
   const labels=[failed?failed+' 个助手握手失败':'',pending?pending+' 个助手待'+(running?'应用':'保存'):''].filter(Boolean)
   return {failed,tone:failed?'error':pending?'pending':undefined,text:labels.join('，')}
 }
 const pendingHandshake=(rule:Rule)=>history.some(h=>h.previous&&h.run===currentRun&&h.ruleId===rule.id)
 const connectionList=history.filter(r=>(!historyRuleId||r.ruleId===historyRuleId)&&(!onlyThisRun||running&&r.run===currentRun)&&matchesLog(r.app))
 const emptyRecords=changingHistory?'正在读取连接记录…':!service.data?.recordsAvailable
    ?service.data?.recordsNotStarted?'启动代理后，这里会显示代理握手记录'
      :service.data?.historyUnavailable?'启动代理后可查看新的握手记录'
      :service.loading?'正在读取连接记录…':'暂时无法读取连接记录'
    :history.length?'暂无匹配的代理握手记录':'暂无代理握手记录'
 const records=(items:RecordItem[])=>items.length&&service.data?.recordsAvailable?<><div className="record th"><span>时间</span><span>应用</span><span>线路</span><span title="握手成功表示代理已接受连接，无法确认网页加载或账号登录结果。">代理握手</span></div>{items.map((r,i)=><div className="record" key={i}><span className="time">{r.time}</span><AppPath path={r.app}><strong tabIndex={0}>{labelFor(r.app)}</strong></AppPath><span className="path"><CornerUpRight size={15}/>{r.via}</span><span className={running&&!unknown&&r.run===currentRun&&!r.previous?(r.ok?'result ok':'result danger'):'muted'}>{!running||r.run!==currentRun?'历史 · ':r.oldPath?'旧路径 · ':r.previous?'换线前 · ':''}{r.ok?'成功':'失败'}</span></div>)}</>:<div className="empty">{emptyRecords}</div>
 function testLabel(p:ProxyEntry){
   const result=editor.result(p)
   const value=editor.probe===p.id?'测试中…':result?.label
   const tone=value?.endsWith('失败')||value==='需要认证'?'danger':value==='测试通过'?'ok':'muted'
   return <div className="probeResult"><span className={tone}>{value||'尚未测试'}</span>
     {result&&editor.probe!==p.id&&<time className="time">{result.time}</time>}</div>
 }
 function testButton(p:ProxyEntry){
   const action=<Button label="测试" isDisabled={locked||!service.stopped} onClick={()=>void editor.test(p)} isLoading={editor.probe===p.id}/>
   if(service.stopped)return action
   const reason=running?'停止代理后可测试此线路。':'确认代理已停止后可测试此线路。'
   return <Tooltip content={reason} delay={280} hasHoverIndication={false} focusTrigger="always">
     <span className="testHint" tabIndex={0} aria-label={reason}>{action}</span>
   </Tooltip>
 }
 const originalProxy=draft.proxies.find(p=>p.id===proxy.id)
 const assigned=rules.filter(r=>r.route===proxy.id)
 const deleteProxy=modal==='deleteProxy'
 const linked=deleteProxy?0:rules.filter(r=>r.follow&&r.follow===removeApp).length
 const deleting=rules.find(r=>(r.id??r.app)===removeApp)
 const deleteTarget=deleteProxy?draft.proxies.find(p=>p.id===proxy.id)?.name:deleting?appName(deleting):removeApp
 function confirmDelete(){
   if(locked||unknown||(deleteProxy&&assigned.length))return
   change(deleteProxy?{...draft,proxies:draft.proxies.filter(p=>p.id!==proxy.id)}
    :{...draft,rules:rules.filter(r=>(r.id??r.app)!==removeApp&&r.follow!==removeApp)})
   close()
 }
 const firstRoute=page==='代理'&&draft.proxies.length>0&&!rules.length
 const addRule=<Button label="添加应用" variant={dirty||unknown||newUser?'secondary':'primary'} icon={<Plus size={16}/>} isDisabled={locked||unknown} onClick={openRule}/>
 return <Desktop design={design}><div className="shell" data-compact={!railOpen||undefined} data-manual={railOverride!==null||undefined}>
 <aside id="winflux-nav">
   <div className="brand"><img src="./marks/tide.svg" width="35" height="35" alt=""/><span>Winflux</span></div>
   {pages.map((n,i)=>{
     const Icon=icons[i]
     const pending=n==='规则'?rulesChanged:n==='代理'&&proxyIds.size>0
     return <button className="nav" key={n} data-page={n} title={pending?n+' · 有待应用的更改':n} aria-current={page===n?'page':undefined} onClick={()=>{if(n==='连接')search('');go(n)}}>
       {page===n&&<Selection/>}<Icon size={18}/><span className="navLabel">{n}</span>{pending&&<i/>}
     </button>
   })}
   <button type="button" className="runStatus" data-state={failure?'error':unknown?'pending':running?'running':'stopped'}
     aria-label={state+'，查看概览'} title={state+' · 前往概览'} onClick={()=>{go('概览');document.querySelector('.pageBody')?.scrollTo(0,0)}}>
     <span className="signal" aria-hidden="true">{failure?<CircleAlert size={17}/>:unknown?<Clock3 size={16}/>:<i/>}</span>
     <span aria-live="polite">{state}</span>
   </button>
   <div className="railFooter">
     <button className="nav" data-page="设置" title="设置" aria-current={page==='设置'?'page':undefined} onClick={()=>go('设置')}>{page==='设置'&&<Selection/>}<Settings2 size={18}/><span className="navLabel">设置</span></button>
     <IconButton className="railToggle" label={railAction} aria-expanded={railOpen} aria-controls="winflux-nav"
       variant="ghost" size="sm" icon={railOpen?<PanelLeftClose size={18}/>:<PanelLeftOpen size={18}/>}
       onClick={()=>setRailOverride(!railOpen)}/>
   </div>
   <ProjectLinks update={updates}/>
 </aside>
 <main data-source={service.data?'service':'unavailable'} key={page} data-enter={pageEntry||undefined} className={page==='规则'||page==='代理'?'editable':undefined}>
   <header>
    <h1>{page}</h1>
    {page==='规则'&&<div className="ruleTools">{view.field}{addRule}</div>}
    {page==='代理'&&<Button label="添加代理" variant={dirty||unknown||firstRoute?'secondary':'primary'} icon={<Plus size={16}/>} onClick={()=>openProxy()} isDisabled={locked||unknown}/>}
    {page==='连接'&&<div className="filters"><LogSearch path={filterPath} name={filterPath?labelFor(filterPath):''} text={filterText} change={search}/><Switch label="仅本次运行" value={onlyThisRun} onChange={limit}/>
      <Button variant="ghost" label="清空记录" isIconOnly icon={<Trash2 size={16}/>} isDisabled={editor.blocked||!history.length||!service.data?.epoch} onClick={()=>show('clearHistory')}/></div>}
   </header>
   <div className="pageBody" data-list={page==='规则'||page==='代理'||page==='连接'}><div className="pageFlow">
   {!service.data&&page!=='设置'&&page!=='概览'?<div className="empty">{service.hint}{recheck}</div>:<>
   {page==='概览'&&<>
    <section className={'hero '+(running&&!unknown?'live':'')}>
     {!failure&&<Graphic/>}
     <button type="button" className="power" aria-label={checkOnly?state:powerLabel} title={checkOnly?state:powerLabel} disabled={checkOnly||powerDisabled} onClick={onPower}>
      {checkOnly?<Clock3 size={24} aria-hidden="true"/>:<Power size={26} strokeWidth={2.2} aria-hidden="true"/>}
     </button>
     {failure?<><div className="heroInfo" role="alert"><h2 className="danger">驱动加载失败，代理未启动</h2><p>应用可能直接联网。请检查安全软件的拦截记录。</p></div>
       {link('查看详情',()=>show('failure'))}</>:<div className="heroInfo"><h2>{state}</h2><p>{editor.hint?editor.hint:newUser?'先添加代理，或直接为应用选择直连或阻止。':unknown?'请核查当前状态':enabled.length?enabled.length+' 条规则已启用　·　'+config.proxies.length+' 个代理':'添加或启用规则后即可启动'}</p></div>}
     {recheck??(newUser?<Button label="添加代理" variant="primary" onClick={()=>{go('代理');openProxy()}}/>:null)}
    </section>
    {head('应用线路',config.rules.length?link('管理规则',()=>{view.reset();go('规则')}):null)}
    {config.rules.length?<div className="tiles">{overview.map(({rule:r,helpers})=>{
     const {failed}=helperNotice(helpers)
     const last=lastHandshake(r)
     const via=routeName(config,r.route)
     const proxy=config.proxies.find(p=>p.id===r.route)
     const lastMatch=proxy&&last?.via===via&&last.ok
     const ownFailure=running&&!unknown&&r.enabled&&proxy&&last?.via===via&&!last.ok
     const move=editor.moves.find(m=>m.id===r.id)
     const missing=!move&&pathMissing(r)&&!unknown
     const detail=move?(moveLabel):missing?'程序路径需核对':!service.data?.recordsAvailable&&running&&r.enabled&&proxy?'连接记录不可用':running&&r.enabled&&proxy&&last?.via===via&&!last.ok?'握手失败 · '+last.time:unknown?'请核查当前状态':!r.enabled?'规则未启用':!running?'启动代理后生效':r.route==='direct'?'无需代理握手':r.route==='block'?'阻止新连接':lastMatch?'握手成功 · '+last.time:pendingHandshake(r)?'等待新连接':'暂无本线路握手'
     return <AppPath key={r.id??r.app} path={r.app}><button className="tile" onClick={()=>{view.reveal(r);go('规则')}}><div><AppIcon icon={image(r.app)}/><strong>{labelFor(r.app)}</strong><ArrowUpRight size={15}/></div>
       <b title={via}>{!unknown&&r.enabled&&(proxy?<Server size={15}/>:r.route==='direct'?<CornerUpRight size={15}/>:<ShieldBan size={15}/>)}<span>{unknown?'线路待确认':r.enabled?via:'已停用'}</span></b>
       <small className={missing||ownFailure||failed?'danger':undefined}>
         {failed&&!move&&!missing?<><CircleAlert size={13}/>{ownFailure?'主程序及 ':''}{failed} 个助手握手失败</>
           :<>{!move&&!missing&&running&&!unknown&&r.enabled&&lastMatch&&<i/>}{detail}</>}
       </small></button></AppPath>})}</div>:<div className="empty">{!service.data?'配置尚未读取':'尚未配置规则'}　{addRule}</div>}
    {head('最近连接',link('查看全部',()=>focusLog()))}
    <div className="panel">{records(history.slice(0,3))}</div>
   </>}
   {page==='规则'&&<>
   <div className="panel">
    <div className="rule th"><span>应用</span><span>选择线路</span><span>当前状态</span><span>启用</span></div>
    <AnimatePresence initial={false}>{rows.map(({rule:r,index:i,linked,helpers})=>{
      const count=helpers.length
      const current=activeRules.get(r.id??r.app)
      const activeProxy=config.proxies.find(p=>p.id===current?.route)
      const pending=changed(r)
      const move=editor.moves.find(m=>m.id===r.id)
      const candidate=suggestion(r)
      const actual=current?.enabled?routeName(config,current.route):'已停用'
      const groupId=r.id
      const folded=!!groupId&&view.collapsed.has(groupId)
      const alert=folded?helperNotice(helpers):undefined
      const detached=current?.follow&&!r.follow
      const last=lastHandshake(r)
      const foldLabel=count?(folded?'展开':'收起')+' '+ruleLabel(r)+' 的 '+count+' 条子规则':''
      return <Entry kind="rule" branch={linked} pending={pending} key={r.id??r.app}>
       <div className="ruleIdentity" data-locate={view.target===(r.id??r.app)||undefined}>
         {count>0&&groupId&&<IconButton className="fold" label={alert?.text?foldLabel+'，'+alert.text:foldLabel} aria-expanded={!folded}
           variant="ghost" size="sm" icon={<ChevronRight size={16} aria-hidden/>}
           onClick={()=>view.toggle(groupId)}/>}
         <AppPath path={r.app}>
           <button className="app" data-linked={linked} onClick={()=>focusLog(r)}>
             <AppIcon icon={image(r.app)}/>
             <span className="identity"><strong>{appName(r)}</strong>
               {detached&&<small>将改为独立规则</small>}
             </span>
           </button>
         </AppPath>
         {count>0&&groupId&&folded&&<button className="foldCount" tabIndex={-1} data-tone={alert?.tone}
           title={alert?.text||foldLabel} aria-label={foldLabel}
           onClick={e=>{
             e.currentTarget.parentElement?.querySelector<HTMLButtonElement>('.fold')?.focus({preventScroll:true})
             view.toggle(groupId)
           }}>
           <Badge variant="neutral" icon={alert?.tone==='error'?<CircleAlert size={12}/>:alert?.tone==='pending'?<Clock3 size={12}/>:undefined} label={'+'+count}/>
         </button>}
       </div>
       <div className="routeChoice" title={routeName(draft,r.route)}><Selector label={ruleLabel(r)+' 线路'} isLabelHidden options={routeOptions(draft)} value={r.route} isDisabled={locked||unknown} onChange={v=>update(i,{route:v})}/></div>
       <div className="ruleStatus">{unknown?<span className="pending">待确认</span>:move?
         <><span className="pending" title={move.from+' → '+move.to}>{moveLabel}</span>{pending&&<small>当前 · {actual}</small>}</>:pending?
         <><span className="pending">{running?'待应用':'待保存'}</span><small>{current?(running?'当前 · ':'已保存 · ')+actual:'尚未添加'}</small></>:
         pathMissing(r)?<><span className="danger" title={r.app}>{candidate?'找到候选路径':'程序路径需核对'}</span><button className="link choosePath" title={candidate?.to} disabled={locked} onClick={()=>replaceApp(r)} aria-label={(candidate?'核对路径 ':'重新选择程序 ')+labelFor(r.app)}>{candidate?'核对路径':'重新选择'}</button></>:
         !r.enabled?'已停用':!running?'启动代理后生效':!activeProxy?actual==='直连'?'直连规则':'阻止新连接':!service.data?.recordsAvailable?'记录不可用':last&&!last.ok?<span className="result danger"><span>握手失败</span><time className="time">{last.time}</time></span>:last?<span className="result ok"><span>握手成功</span><time className="time">{last.time}</time></span>:<span className="muted">{pendingHandshake(r)?'等待新连接':'暂无握手'}</span>}
       </div>
       <div className="ruleActions"><Switch label={ruleLabel(r)+' 启用'} isLabelHidden value={r.enabled} isDisabled={locked||unknown} onChange={v=>update(i,{enabled:v})}/>
        <button className="removeRule" title="删除规则" aria-label={'删除规则 '+ruleLabel(r)} disabled={locked||unknown} onClick={()=>{setRemoveApp(r.id??r.app);show('deleteRule')}}><Trash2 size={15}/></button>
       </div>
      </Entry>})}</AnimatePresence>
    {rules.length>0&&!rows.length&&<div className="rule empty">没有匹配的规则</div>}
    {!rules.length&&<div className="rule empty">点击「添加应用」创建第一条规则</div>}
   </div></>}
   {page==='代理'&&<>
    <div className="panel">
    {draft.proxies.length>0&&<div className="proxy th"><span>名称</span><span>协议</span><span>地址</span><span>测试结果</span><span>操作</span></div>}
    <AnimatePresence initial={false}>{draft.proxies.map(p=><Entry kind="proxy" key={p.id} pending={proxyIds.has(p.id)}>
      <div className="proxyName"><span className="appIcon"><Server size={17}/></span><strong title={p.name}>{p.name}</strong></div>
      <span className="protocol">{p.protocol}</span>
      <span title={p.address+':'+p.port}>{p.address}:{p.port}</span>{testLabel(p)}
      <div className="tools">{testButton(p)}<Button label={'编辑'+p.name} isIconOnly icon={<Pen size={15}/>} variant="ghost" onClick={()=>openProxy(p)} isDisabled={locked||unknown}/></div>
    </Entry>)}</AnimatePresence>
    {!draft.proxies.length&&<div className="empty">尚未添加代理</div>}
    </div>
    {firstRoute&&<div className="next">{addRule}</div>}
   </>}
   {page==='连接'&&<>
     {!running&&!unknown&&connectionList.length>0&&service.data?.recordsAvailable&&<p className="hint">代理未启动，以下均为历史记录。</p>}
     <div className="panel">{records(connectionList)}</div>
   </>}
   {page==='设置'&&<>
    {head('外观')}<div className="panel">
     <div className="pref"><strong>主题</strong><div className="themes" role="group" aria-label="主题">{([['ember','落日'],['blue','海洋']] as const).map(([id,title])=><button key={id} aria-pressed={id===palette} onClick={()=>remember({palette:id})}><span className={'swatch '+id} aria-hidden="true"/>{title}</button>)}</div></div>
     <div className="pref"><strong>明暗模式</strong><div className="themes" role="group" aria-label="明暗模式">{([['system','系统',Monitor],['light','浅色',Sun],['dark','深色',Moon]] as const).map(([id,title,Icon])=><button key={id} aria-pressed={theme===id} onClick={()=>chooseMode(id)}><Icon size={16}/>{title}</button>)}</div></div>
    </div>
    {head('启动')}<div className="panel">
     <div className="pref"><div><strong>打开 Winflux 时自动启动代理</strong>{needsConsent&&<p className="sub">首次添加时确认代理范围。</p>}</div><Switch label="打开 Winflux 时自动启动代理" isLabelHidden value={auto} onChange={auto=>remember({auto})}/></div>
    </div>
    {head('关于')}<div className="panel">
     <div className="pref"><strong>代理范围</strong><Button label="查看说明" onClick={()=>show('scope')}/></div>
     <VersionRow update={updates}/>
    </div>
   </>}
   </>}</div></div>
   {editor.feedback}
   {notice&&<div className="toast" role="status">{notice.startsWith('无法')?<CircleAlert size={16}/>:<Check size={16}/>}{notice}</div>}
 </main>
 {modal==='clearHistory'&&<Modal title="清空全部连接记录？" close={close}>
   <p>包括筛选条件之外的记录。清空后无法恢复，不会断开连接。</p>
   <footer><Button label="取消" onClick={close}/><Button label="确认清空" variant="destructive" onClick={()=>{close();void editor.clearHistory()}}/></footer>
 </Modal>}
 {modal==='failure'&&<Modal title="启动未完成" close={close}><p>{service.data?.driverCode&&service.data.driverCode!=='unknown'?'错误 '+service.data.driverCode+' · ':''}驱动未加载。代理未启动，仍可以编辑规则和测试代理。</p><Button label="知道了" onClick={close}/></Modal>}
 {(modal==='scope'||modal==='consentProxy'||modal==='consentRule')&&<Modal title={modal==='scope'?'代理范围':'确认代理范围'} close={close}>
    <div className="scope">
     <section><span><Server size={17}/></span><div><strong>使用代理</strong><p>代理 IPv4 TCP 连接。应用直接发给腾讯或阿里公共 DNS 的常用查询也会经代理加密转发。IPv6 和其余非 TCP 流量会被阻止。</p></div></section>
     <section><span><CornerUpRight size={17}/></span><div><strong>直连与阻止</strong><p>未匹配或设为直连的应用正常联网。设为阻止的应用无法新建连接。</p></div></section>
     <section><span><Network size={17}/></span><div><strong>本机与局域网</strong><p>本机回环连接不受影响，局域网仍按规则处理。</p></div></section>
    </div>
    <footer>{modal==='scope'?<Button label="知道了" onClick={close}/>:<>
      <Button label="取消" onClick={close}/>
      <Button label="确认并继续" variant="primary" onClick={()=>{
       editor.approve(true)
       if(modal==='consentRule')addApplications()
       else{fields({...emptyProxy,id:crypto.randomUUID()});invalid('');show('proxy')}
      }}/>
    </>}</footer>
 </Modal>}
 {modal==='rule'&&<Modal title={replacement?'重新选择程序':'添加应用'} close={close}>
    <Picker rules={rules} replace={replacement} options={routeOptions(draft)} selected={selected} pick={pick} route={route} select={select} cancel={close} add={items=>{
      if(replacement){
       const index=rules.findIndex(r=>r.id===replacement.id&&r.app===replacement.app)
       if(index<0||items.length!==1||locked||unknown){close();tell('规则已变更，请重新核对。');return}
       update(index,{app:items[0].app,name:items[0].name})
      }else change({...draft,rules:[...rules,...items]})
      close();view.reset();go('规则')
    }}/>
 </Modal>}
 {deleteProxy&&assigned.length>0?<Modal title="代理仍被引用" close={()=>show('proxy')}>
   <p className="deleteCopy">请先为以下应用选择其他线路，再删除「{deleteTarget}」。</p>
   <p className="deleteCopy">{assigned.map(ruleLabel).join('、')}</p>
   <footer><Button label="返回编辑" onClick={()=>show('proxy')}/></footer>
 </Modal>:(modal==='deleteRule'||deleteProxy)&&<Modal title={deleteProxy?'删除代理？':'删除规则？'} close={deleteProxy?()=>show('proxy'):close}>
   {!deleteProxy&&deleting&&duplicate(deleting)&&<p className="oldPath deleteCopy">{deleting.app}</p>}
   <p className="deleteCopy">确认删除「{deleteTarget}」{deleteProxy?'':'的规则'}？{linked?'将同时删除 '+linked+' 个跟随助手的规则。':''}{!deleteProxy?'删除后，此应用的新连接将按默认方式直连。':''}{running?'还需点击「应用」才会生效。':''}</p>
   <footer><Button label="取消" onClick={deleteProxy?()=>show('proxy'):close}/><Button label="确认删除" variant="destructive" onClick={confirmDelete}/></footer>
 </Modal>}
 {modal==='proxy'&&<Modal title={originalProxy?'编辑代理':'添加代理'} close={close}>
   <ProxyForm proxy={proxy} original={originalProxy} edit={fields} error={error} invalid={invalid} validate={validateProxy} commit={finishProxy}
    close={close} remove={()=>show('deleteProxy')} protect={editor.protect}/>
 </Modal>}
 </div></Desktop>
}

createRoot(document.getElementById('root')!).render(<Winflux/>)
