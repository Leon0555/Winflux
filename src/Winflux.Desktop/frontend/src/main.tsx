import {useEffect,useLayoutEffect,useState, type ReactNode} from 'react'
import {createRoot} from 'react-dom/client'
import {Theme} from '@astryxdesign/core/theme'
import {neutralTheme} from '@astryxdesign/theme-neutral/built'
import {Button} from '@astryxdesign/core/Button'
import {Selector} from '@astryxdesign/core/Selector'
import {Feedback,describeChanges} from './Feedback'
import {Dialog,DialogHeader} from '@astryxdesign/core/Dialog'
import {TextInput} from '@astryxdesign/core/TextInput'
import {Switch} from '@astryxdesign/core/Switch'
import {LayoutDashboard,Network,ArrowRightLeft,Settings2,Layers3,Power,Plus,ArrowUpRight,ChevronRight,Sun,Moon,Monitor,CircleAlert,Clock3,Check,Trash2,FlaskConical,Pen,ShieldBan,CornerUpRight,Server} from 'lucide-react'
import {AppIcon,Picker,appName,native,useAppMetadata} from "./Picker"
import {type Rule,routeName,endpoint,type ProxyEntry,type Config,type RecordItem} from './Routing'
import {initial,sample} from '#startup-data'
import {useEditor} from './Editor'
import {canEdit,connected,controls,useService} from './Service'
import {ProxyForm} from './ProxyForm'
import {ProjectLinks,useRelease,VersionRow} from './Release'
import './style.css'

const pages=['概览','规则','代理','连接']
const icons=[LayoutDashboard,Layers3,Network,ArrowRightLeft]
const params=new URLSearchParams(location.search)
const bench=params.has('bench')
const persistent=!bench && !params.has('test')
const empty:Config={rules:[],proxies:[]}
const storedKey='winflux.lab.stored.v1'
const read=()=>{try{return persistent ? JSON.parse(localStorage.getItem(storedKey)??'null') as Config|null : null}catch{return null}}
const saved=connected?empty:read()
const prefs=(key:string)=>persistent ? localStorage.getItem('lab:'+key) : null
const scenarioNames=['正常运行','首次使用','换线被拒','结果待确认','启动受阻','测试失败','保存失败']
const clock=()=>new Date().toLocaleTimeString('zh-CN',{hour12:false})
const samePath=(a:string,b:string)=>a.toLowerCase()===b.toLowerCase()
const routeOptions=(c:Config)=>[...c.proxies.map(p=>({label:p.name,value:p.id})),{label:'直连',value:'direct'},{label:'阻止',value:'block'}]
function Modal({title,close,children}:{title:string;close:()=>void;children:ReactNode}){
 return <Dialog isOpen purpose="form" width={title==='添加应用'?552:450} maxHeight="calc(100dvh - 32px)" onOpenChange={v=>{if(!v)close()}}>
   <DialogHeader title={title} onOpenChange={v=>{if(!v)close()}}/>
   <div className="form">{children}</div>
 </Dialog>
}
function Graphic(){
 return <svg aria-hidden="true" className="graphic" viewBox="0 0 380 135" fill="none">
  <defs><linearGradient id="signal"><stop stopColor="currentColor" stopOpacity="0"/><stop offset=".37" stopColor="currentColor"/><stop offset=".66" stopColor="currentColor"/><stop offset="1" stopColor="currentColor" stopOpacity="0"/></linearGradient></defs>
  {[0,1,2,3,4,5,6].map(i=><path key={i} d={`M0 68 C55 68 62 ${37+i*6} 97 ${37+i*6} S130 ${103-i*6} 155 ${103-i*6} S181 ${46+i*6} 204 ${46+i*6} S229 ${103-i*6} 252 ${103-i*6} S278 ${29+i*6} 309 ${29+i*6} S345 68 380 68`} stroke="url(#signal)" strokeWidth={i?1:2} opacity={i ? .22 : .85}/>)}
  <circle cx="204" cy="46" r="10" fill="currentColor" opacity=".14"/><circle cx="204" cy="46" r="4" fill="currentColor"/>
 </svg>
}

const defaults={
 page:'概览',
 selected:[] as Rule[],
 config:(saved??initial) as Config,
 draft:(saved??initial) as Config,
 running:!persistent||(prefs('auto')==='yes'&&prefs('confirmed')==='yes'&&(saved??initial).rules.some(r=>r.enabled)),
 ack:prefs('confirmed')==='yes',
 scenario:'正常运行',
 modal:'',
 history:(persistent?[]:sample) as RecordItem[],
 session:1,
 tests:({}) as Record<string,string>,
 issue:'',
 unknown:false,
 failure:false,
 proxy:({...(initial.proxies[0] ?? {id:'',name:'',address:'',port:'',protocol:'HTTP'})}) as ProxyEntry,
 error:'',
 removeApp:'',
 route:'',
 filter:'' as string|{path:string;ruleId?:string},
 onlyThisRun:false,
 edits:0
}
declare global {
 interface Window {
   trayData?:typeof defaults
   sessionForTray?:()=>typeof defaults|null
 }
}
const seed=connected?defaults:window.trayData??defaults
delete window.trayData

function Lab(){
 const [page,go]=useState(seed.page),[selected,pick]=useState(seed.selected)
 const [route,select]=useState(seed.route), [filter,search]=useState(seed.filter)
 const historyRuleId=controls&&page==='连接'&&typeof filter==='object'?filter.ruleId:undefined
 const [notice,tell]=useState('')
 const service=useService(historyRuleId,tell)
 const [palette,setPalette]=useState(prefs('palette')==='blue'?'blue':'ember')
 const paper=palette==='blue'?'mist':'neutral'
 const [theme,setTheme]=useState(prefs('theme')||'light')
 const [dark,setDark]=useState(matchMedia('(prefers-color-scheme: dark)').matches)
 const [login,setLogin]=useState(prefs('login')==='yes'),[auto,setAuto]=useState(prefs('auto')==='yes')
 const [modal,show]=useState(seed.modal)
 const mode=theme==='dark'||(theme==='system'&&dark)?'dark':'light'
 useLayoutEffect(()=>{
   document.documentElement.dataset.mode=mode
   document.documentElement.dataset.palette=palette
   document.documentElement.dataset.paper=paper
   const host=(window as Window & {chrome?:{webview?:{postMessage:(msg:string)=>void}}}).chrome?.webview
   document.documentElement.toggleAttribute('data-caption',!!host && !matchMedia('(forced-colors: active)').matches)
   host?.postMessage('frame:'+(mode==='dark'?'dark':paper)+(modal?':modal':''))
 },[mode,paper,palette,modal])
 useEffect(()=>{
   const system=matchMedia('(prefers-color-scheme: dark)')
   const onChange=()=>setDark(system.matches)
   system.addEventListener('change',onChange)
   return ()=>system.removeEventListener('change',onChange)
 },[])
 function remember(k:string,v:string){
   try{if(persistent)localStorage.setItem('lab:'+k,v);tell('已自动保存');return true}
   catch{tell('无法保存设置');return false}
 }
 const [simConfig,commit]=useState(seed.config), [simDraft,edit]=useState(seed.draft)
 const [simRunning,run]=useState(seed.running), [ack,confirm]=useState(seed.ack)
 const [scenario,setScenario]=useState(seed.scenario)
 const [simHistory,log]=useState(seed.history), [session,startSession]=useState(seed.session)
 const [tests,test]=useState(seed.tests), [issue,warn]=useState(seed.issue)
 const updates=useRelease(tell)
 const [simUnknown,wait]=useState(seed.unknown), [simFailure,fail]=useState(seed.failure), [busy,work]=useState(false)
 const [removeApp,setRemoveApp]=useState(seed.removeApp)
 const [proxy,fields]=useState(seed.proxy), [error,invalid]=useState(seed.error)
 const [onlyThisRun,limit]=useState(seed.onlyThisRun), [edits,count]=useState(seed.edits)

 useLayoutEffect(()=>{
    if(connected)return
    window.sessionForTray=()=>busy||Object.values(tests).includes('测试中…')?null:{
      page,selected,config,draft,running,ack,scenario,modal,history,session,tests,issue,unknown,failure,proxy,error,removeApp,route,filter,onlyThisRun,edits
    }
    return ()=>{delete window.sessionForTray}
 })
 const editor=useEditor(service,modal,tell,auto)
 const locked=connected&&!editor.enabled
 const config=connected?service.data?.config??empty:simConfig
 const draft=connected?editor.draft??config:simDraft
 const running=connected?service.running:simRunning
 const needsReview=!!editor.draft||!!service.data?.autoIssue||(service.data?.applied??0)>=20
 const moveLabel=!running?'启动时更新路径':needsReview?'新版路径待应用':'正在更新路径'
 const changingHistory=!!service.data&&(service.data.historyRuleId??undefined)!==historyRuleId
 const history=connected?changingHistory?[]:service.data?.history??[]:simHistory
 const unknown=connected?service.unknown:simUnknown
 const failure=controls&&editor.title==='正在启动代理'?false:connected?service.failure:simFailure
 const {dirty,delta}=connected&&!controls?{dirty:0,delta:''}:describeChanges(config,draft,running)
 const activeRules=new Map(config.rules.map(r=>[r.id??r.app,r]))
 const rules=draft.rules, enabled=config.rules.filter(r=>r.enabled)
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
 const needsConsent=connected?editor.needsConsent:newUser&&!ack
 const close=()=>{show('');invalid('');setRemoveApp('');setReplacement(undefined);pick([])}
 // A rule scopes the view to one executable. Typing returns to ordinary text search.
 const focusLog=(rule?:Rule)=>{search(rule?{path:rule.app,ruleId:rule.id}:'');limit(false);go('连接')}
 const filterPath=typeof filter==='string'?undefined:filter.path
 const filterText=typeof filter==='string'?filter:labelFor(filter.path)
 const needle=filterText.trim().toLowerCase()
 const matchesLog=(path:string)=>filterPath?samePath(path,filterPath):
   !needle||path.toLowerCase().includes(needle)||labelFor(path).toLowerCase().includes(needle)
 useEffect(()=>{if(!notice)return;const t=setTimeout(()=>tell(''),2600);return()=>clearTimeout(t)},[notice])
 useEffect(()=>{requestAnimationFrame(()=>requestAnimationFrame(()=>{document.documentElement.dataset.ready='true'}))},[])
 function save(next:Config,online=false,retry=false){
   if(connected)return false
   try{
     if(!retry&&scenario==='保存失败')throw Error()
     if(persistent)localStorage.setItem(storedKey,JSON.stringify(next))
     if(online)log(rows=>rows.map(row=>{
       const match=(c:Config)=>{const rule=c.rules.find(r=>r.app===row.app);return JSON.stringify([rule,c.proxies.find(p=>p.id===rule?.route)])}
       return match(config)===match(next)?row:{...row,previous:true}
     }))
     commit(next);warn('');tell(online?'更改已生效，只有新连接使用新线路':'已自动保存')
     return true
   }catch{warn('保存失败，编辑已保留。');return false}
 }
 function change(next:Config){
   if(connected){editor.change(next);return}
   if(unknown||busy)return
   edit(next);warn('');tell('')
   if(!running)save(next)
 }
 function update(i:number,patch:Partial<Config['rules'][number]>){
   const owner=rules[i].id
   change({...draft,rules:rules.flatMap((r,k)=>{
     if(k===i)return [{...r,...patch,follow:undefined}]
     if(!owner||r.follow!==owner)return [r]
     if(patch.app&&patch.app!==rules[i].app)return []
     return [{...r,...patch}]
   })})
 }
 function chooseScenario(s:string){
   if(busy)return
   setScenario(s);wait(false);warn('');tell('');fail(false);test({});count(0);limit(false);search('');close()
   const first=s==='首次使用',c=first?empty:initial
   commit(c);edit(c);run(!first&&!['启动受阻','保存失败'].includes(s));log(first?[]:sample);startSession(1);confirm(!first)
   if(first&&persistent)localStorage.removeItem('lab:confirmed')
   go(['换线被拒','结果待确认'].includes(s)?'规则':['测试失败','保存失败'].includes(s)?'代理':'概览')
 }
 function start(){
   if(!ack){tell('');show('confirm');return}
   begin()
 }
 function begin(){
   if(persistent)localStorage.setItem('lab:confirmed','yes')
   confirm(true);close()
   if(scenario==='启动受阻'){fail(true);return}
   startSession(session+1);run(true);count(0);fail(false);tell('代理已启动')
 }
 function stop(){
   run(false);wait(false);warn('');count(0)
   if(dirty)save(draft);else tell('代理已停止')
 }
 function finishApply(){
   wait(false)
   if(save(draft,true))count(edits+1)
 }
 async function apply(){
   if(!dirty||busy||unknown||!running)return
   work(true);tell('');warn('')
   await new Promise(r=>setTimeout(r,480));work(false)
   if(scenario==='换线被拒'&&!issue){warn('换线未通过，原线路仍然生效。');return}
   if(scenario==='结果待确认'){wait(true);return}
   finishApply()
 }
 function openProxy(p?:ProxyEntry){
   if(!p&&needsConsent){show("consentProxy");return}
   fields(p||{id:crypto.randomUUID(),name:'',address:'',port:'',protocol:'HTTP'});invalid('');show('proxy')
 }
 function validate(p:ProxyEntry){
   if(!p.address.trim()||!/^([a-z0-9-]+\.)*[a-z0-9-]+$/i.test(p.address.trim())||(/^\d+(\.\d+)+$/.test(p.address)&&(p.address.split('.').length!==4||p.address.split('.').some(n=>+n>255))))return '请填写 IPv4 地址或域名'
   if(!/^\d{1,5}$/.test(p.port)||+p.port<1||+p.port>65535)return '端口范围为 1 至 65535'
   return ''
 }
 function probe(p:ProxyEntry){
   if(connected){void editor.test(p);return}
   const reason=validate(p);invalid(reason);if(reason)return
   const k=endpoint(p), result=scenario==='测试失败'?'测试失败':'测试通过'
   test(prev=>({...prev,[k]:'测试中…'}))
   setTimeout(()=>test(prev=>prev[k]==='测试中…'?{...prev,[k]:result}:prev),400)
 }
 function validateProxy(p:ProxyEntry){
   return validate(p)||(canEdit&&p.name.length>128?'代理名称不能超过 128 个字符':!p.name?'请填写代理名称':draft.proxies.some(q=>q.id!==p.id&&q.name===p.name)||['直连','阻止'].includes(p.name)?'请换一个代理名称':'')
 }
 function finishProxy(p:ProxyEntry){
   change({...draft,proxies:draft.proxies.some(q=>q.id===p.id)?draft.proxies.map(q=>q.id===p.id?p:q):[...draft.proxies,p]})
   close()
 }
 function openRule(){if(needsConsent){show("consentRule");return}addApplications()}
 function addApplications(){tell('');pick([]);select(draft.proxies[0]?.id??'direct');show('rule')}
 function newConnection(){
   const records=enabled.filter(r=>config.proxies.some(p=>p.id===r.route)&&matchesLog(r.app)).map(r=>({app:r.app,via:routeName(config,r.route),time:clock(),run:session,ok:true}))
   if(records.length)log([...records,...history].slice(0,100));else tell('没有匹配的代理规则')
 }
 const state=controls?editor.title:connected?service.title:failure?'代理启动异常':unknown?'代理待确认':running?'代理已启动':'代理未启动'
 const powerLabel=controls?editor.powerLabel:canEdit?'配置版暂不支持启停':connected?'后台只读':running?'停止代理':failure?'重试启动':'启动代理'
 const powerDisabled=controls?editor.powerDisabled:connected||busy||(!running&&(!enabled.length||dirty>0))
 const checkOnly=controls&&powerLabel==='重新核查'
 const recheck=connected&&!editor.hasRecheck&&(state==='状态未知'||state==='停止待确认')
   ?<Button label="重新核查" isDisabled={editor.blocked} isLoading={service.loading} onClick={service.refresh}/>:null
 const onPower=controls?editor.power:running?stop:start
 const actions=<><Button label="撤销" variant="ghost" isDisabled={busy} onClick={()=>{edit(config);warn('');tell('已撤销')}}/><Button label={'应用 '+dirty+' 项更改'} variant="primary" isLoading={busy} isDisabled={edits>=20} onClick={apply}/></>
 const head=(s:ReactNode,extra?:ReactNode)=><div className="heading"><h2>{s}</h2>{extra}</div>
 const link=(label:string,handler:()=>void)=><button className="link" onClick={handler}>{label}<ChevronRight size={15}/></button>
 const lastHandshake=(rule:Rule)=>history.find(h=>!h.previous&&h.run===session&&(!h.ruleId||h.ruleId===rule.id)&&samePath(h.app,rule.app))
 const pendingHandshake=(rule:Rule)=>history.some(h=>h.previous&&h.run===session&&h.ruleId===rule.id)
 const connectionList=history.filter(r=>(!historyRuleId||r.ruleId===historyRuleId)&&(!onlyThisRun||running&&r.run===session)&&matchesLog(r.app))
 const emptyRecords=changingHistory?'正在读取连接记录…':connected&&!service.data?.recordsAvailable
    ?service.data?.recordsNotStarted?'启动代理后，这里会显示代理握手记录'
      :service.data?.historyUnavailable?'启动代理后可查看新的握手记录'
      :service.loading?'正在读取连接记录…':'暂时无法读取连接记录'
    :history.length?'暂无匹配的代理握手记录':'暂无代理握手记录'
 const records=(items:RecordItem[])=>items.length&&(!connected||service.data?.recordsAvailable)?<><div className="record th"><span>时间</span><span>应用</span><span>线路</span><span title="握手成功表示代理已接受连接，无法确认网页加载或账号登录结果。">代理握手</span></div>{items.map((r,i)=><div className="record" key={i}><span className="time">{r.time}</span><strong title={r.app}>{labelFor(r.app)}</strong><span className="path"><CornerUpRight size={15}/>{r.via}</span><span className={running&&!unknown&&r.run===session&&!r.previous?(r.ok?'result ok':'result danger'):'muted'}>{!running||r.run!==session?'历史 · ':r.oldPath?'旧路径 · ':r.previous?'换线前 · ':''}{r.ok?'成功':'失败'}</span></div>)}</>:<div className="empty">{emptyRecords}</div>
 const testLabel=(p:ProxyEntry)=>{const value=connected?editor.result(p):tests[endpoint(p)];return <span className={value?.endsWith('失败')||value==='需要认证'?'danger':value==='测试通过'?'ok':'muted'}>{connected&&!canEdit?'—':value||'尚未测试'}</span>}
 const originalProxy=draft.proxies.find(p=>p.id===proxy.id)
 const assigned=rules.filter(r=>r.route===proxy.id)
 const deleteProxy=modal==='deleteProxy'
 const linked=deleteProxy?0:rules.filter(r=>r.follow&&r.follow===removeApp).length
 const deleteTarget=deleteProxy?draft.proxies.find(p=>p.id===proxy.id)?.name:labelFor(rules.find(r=>r.id===removeApp)?.app??removeApp)
 function confirmDelete(){
   if(busy||unknown||(deleteProxy&&assigned.length))return
   change(deleteProxy?{...draft,proxies:draft.proxies.filter(p=>p.id!==proxy.id)}
    :{...draft,rules:rules.filter(r=>(r.id??r.app)!==removeApp&&r.follow!==removeApp)})
   close()
 }
 const addRule=connected&&!canEdit?null:<Button label="添加应用" variant={dirty||unknown?'secondary':'primary'} icon={<Plus size={16}/>} isDisabled={locked||busy||unknown} onClick={openRule}/>
 return <Theme theme={neutralTheme} mode={mode}><div className="shell">
 <aside>
   <div className="brand"><img src="/marks/tide.svg" width="35" height="35" alt=""/>Winflux</div>
   {pages.map((n,i)=>{const Icon=icons[i];return <button key={n} data-page={n} aria-current={page===n?'page':undefined} onClick={()=>{if(n==='连接')search('');go(n)}}><Icon size={18}/>{n}{i===1&&dirty>0&&<i/>}</button>})}
   <button type="button" className="runStatus" data-state={failure?'error':unknown?'pending':running?'running':'stopped'}
     aria-label={state+'，查看概览'} title="前往概览" onClick={()=>{go('概览');document.querySelector('.pageBody')?.scrollTo(0,0)}}>
     <span className="signal" aria-hidden="true">{failure?<CircleAlert size={17}/>:unknown?<Clock3 size={16}/>:<i/>}</span>
     <span aria-live="polite">{state}</span>
   </button>
   <button data-page="设置" aria-current={page==='设置'?'page':undefined} onClick={()=>go('设置')}><Settings2 size={18}/>设置</button>
   {!connected&&<div className="lab"><span><FlaskConical size={15}/>模拟数据</span><Selector label="模拟场景" isLabelHidden size="sm" value={scenario} options={scenarioNames} isDisabled={busy} onChange={chooseScenario}/></div>}
   <ProjectLinks update={updates}/>
 </aside>
 <main data-source={connected?(service.data?'service':'unavailable'):'demo'} key={page} className={page==='规则'||page==='代理'?'editable':undefined}>
   <header>
    <h1>{page}</h1>
    {page==='规则'&&addRule}
    {(!connected||canEdit)&&page==='代理'&&<Button label="添加代理" variant={dirty||unknown?'secondary':'primary'} icon={<Plus size={16}/>} onClick={()=>openProxy()} isDisabled={locked||busy||unknown}/>}
    {page==='连接'&&<div className="filters"><div className="logSearch" title={filterPath}><TextInput label="搜索应用" placeholder="搜索应用或路径" isLabelHidden aria-description={filterPath} value={filterText} onChange={search}/></div><Switch label="仅本次运行" value={onlyThisRun} onChange={limit}/>
      {controls&&<Button variant="ghost" label="清空记录" isIconOnly icon={<Trash2 size={16}/>} isDisabled={editor.blocked||!history.length||!service.data?.epoch} onClick={()=>show('clearHistory')}/>}</div>}
   </header>
   <div className="pageBody"><div className="pageFlow">
   {connected&&!service.data&&page!=='设置'&&page!=='概览'?<div className="empty">{service.hint}{recheck}</div>:<>
   {page==='概览'&&<>
    <section className={'hero '+(running&&!unknown?'live':'')}>
     {!failure&&<Graphic/>}
     <button type="button" className="power" aria-label={checkOnly?state:powerLabel} title={checkOnly?state:powerLabel} disabled={checkOnly||powerDisabled} onClick={onPower}>
      {checkOnly?<Clock3 size={24} aria-hidden="true"/>:<Power size={26} strokeWidth={2.2} aria-hidden="true"/>}
     </button>
     {failure?<><div className="heroInfo" role="alert"><h2 className="danger">驱动加载失败，代理未启动</h2><p>应用可能直接联网。请检查安全软件的拦截记录。</p></div>
       {link('查看详情',()=>show('failure'))}</>:<div className="heroInfo"><h2>{state}</h2><p>{connected&&editor.hint?editor.hint:newUser?'先添加代理，或直接为应用选择直连或阻止。':unknown?'请核查当前状态':enabled.length?enabled.length+' 条规则已启用　·　'+config.proxies.length+' 个代理':'添加或启用规则后即可启动'}</p></div>}
     {recheck??(newUser?<Button label="添加代理" variant="primary" onClick={()=>{go('代理');openProxy()}}/>:!enabled.length&&!running&&!unknown?addRule:null)}
    </section>
    {head(config.rules.length>3?'应用线路 · 前 3 条':'应用线路',link('管理规则',()=>go('规则')))}
    {config.rules.length?<div className="tiles">{config.rules.slice(0,3).map(r=>{
     const last=lastHandshake(r)
     const via=routeName(config,r.route)
     const proxy=config.proxies.find(p=>p.id===r.route)
     const lastMatch=proxy&&last?.via===via&&last.ok
     const move=editor.moves.find(m=>m.id===r.id)
     const missing=!move&&pathMissing(r)&&!unknown
     const detail=move?(moveLabel):missing?'程序路径需核对':connected&&!service.data?.recordsAvailable&&running&&r.enabled&&proxy?'连接记录不可用':connected&&running&&r.enabled&&proxy&&last?.via===via&&!last.ok?'握手失败 · '+last.time:unknown?'请核查当前状态':!r.enabled?'规则未启用':!running?'启动代理后生效':r.route==='direct'?'无需代理握手':r.route==='block'?'阻止新连接':lastMatch?'握手成功 · '+last.time:pendingHandshake(r)?'等待新连接':'暂无本线路握手'
     return <button key={r.id??r.app} className="tile" onClick={()=>go('规则')}><div><AppIcon name={r.app} icon={image(r.app)}/><strong title={r.app}>{labelFor(r.app)}</strong><ArrowUpRight size={15}/></div>
       <b title={via}>{!unknown&&r.enabled&&(proxy?<Server size={15}/>:r.route==='direct'?<CornerUpRight size={15}/>:<ShieldBan size={15}/>)}<span>{unknown?'线路待确认':r.enabled?via:'已停用'}</span></b>
       <small className={missing?'danger':undefined}>{!move&&!missing&&running&&!unknown&&r.enabled&&lastMatch&&<i/>}{detail}</small></button>})}</div>:<div className="empty">{connected&&!service.data?'配置尚未读取':'尚未配置规则'}　{addRule}</div>}
    {head('最近连接',link('查看全部',()=>focusLog()))}
    <div className="panel">{records(history.slice(0,3))}</div>
   </>}
   {page==='规则'&&<>
   <div className="panel">
    <div className="rule th"><span>应用</span><span>选择线路</span><span>当前状态</span><span>启用</span></div>
    {rules.map((r,i)=>{
      const current=activeRules.get(r.id??r.app)
      const activeProxy=config.proxies.find(p=>p.id===current?.route)
      const changedProxy=!!activeProxy&&JSON.stringify(activeProxy)!==JSON.stringify(draft.proxies.find(p=>p.id===current?.route))
      const pending=JSON.stringify(r)!==JSON.stringify(current)||changedProxy
      const move=editor.moves.find(m=>m.id===r.id)
      const candidate=suggestion(r)
      const actual=current?.enabled?routeName(config,current.route):'已停用'
      const owner=r.follow?rules.find(x=>x.id===r.follow):undefined
      const last=lastHandshake(r)
      return <div className="rule" key={r.id??r.app}>
       <button className="app" onClick={()=>focusLog(r)} title={r.app+' · 查看连接'}><AppIcon name={r.app} icon={image(r.app)}/><strong title={r.app}>{labelFor(r.app)}</strong></button>
       <div className="routeChoice" title={routeName(draft,r.route)}><Selector label={labelFor(r.app)+' 线路'} isLabelHidden options={routeOptions(draft)} value={r.route} isDisabled={locked||busy||unknown} onChange={v=>update(i,{route:v})}/></div>
       <div className="ruleStatus">{unknown?<span className="pending">待确认</span>:move?
         <><span className="pending" title={move.from+' → '+move.to}>{moveLabel}</span>{pending&&<small>当前 · {actual}</small>}</>:pending?
         <><span className="pending">{running?'待应用':'待保存'}</span><small>{current?(running?'当前 · ':'已保存 · ')+actual:'尚未添加'}</small></>:
         pathMissing(r)?<><span className="danger" title={r.app}>{candidate?'找到候选路径':'程序路径需核对'}</span>{canEdit&&<button className="link choosePath" title={candidate?.to} disabled={locked||busy} onClick={()=>replaceApp(r)} aria-label={(candidate?'核对路径 ':'重新选择程序 ')+labelFor(r.app)}>{candidate?'核对路径':'重新选择'}</button>}</>:
         !r.enabled?'已停用':!running?'启动代理后生效':!activeProxy?actual==='直连'?'直连规则':'阻止新连接':connected&&!service.data?.recordsAvailable?'记录不可用':last&&!last.ok?<span className="result danger">握手失败</span>:last?<span className="result ok"><span>握手成功</span><time className="time">{last.time}</time></span>:<span className="muted">{pendingHandshake(r)?'等待新连接':'暂无握手'}</span>}
         {owner&&!unknown&&!move&&!pending&&!pathMissing(r)&&<small title="单独编辑助手后，它将使用自己的规则">跟随 {labelFor(owner.app)}</small>}</div>
       <div className="ruleActions"><Switch label={labelFor(r.app)+' 启用'} isLabelHidden value={r.enabled} isDisabled={locked||busy||unknown} onChange={v=>update(i,{enabled:v})}/>
        <button className="removeRule" title="删除规则" aria-label={'删除规则 '+labelFor(r.app)} disabled={locked||busy||unknown} onClick={()=>{setRemoveApp(r.id??r.app);show('deleteRule')}}><Trash2 size={15}/></button>
       </div>
      </div>})}
    {!rules.length&&<div className="rule empty">{connected&&!canEdit?'暂无应用规则':'点击「添加应用」创建第一条规则'}</div>}
   </div></>}
   {page==='代理'&&<>
    <div className="panel">
    {draft.proxies.length>0&&<div className="proxy th"><span>名称</span><span>协议</span><span>地址</span><span>测试结果</span><span>操作</span></div>}
    {draft.proxies.map(p=><div className="proxy" key={p.id}>
      <div className="proxyName"><span className="appIcon"><Server size={17}/></span><strong title={p.name}>{p.name}</strong></div>
      <span className="protocol">{p.protocol}</span>
      <span title={p.address+':'+p.port}>{p.address}:{p.port}</span>{testLabel(p)}
      <div className="tools"><Button label="测试" isDisabled={locked||(connected&&!service.stopped)} onClick={()=>probe(p)} isLoading={connected?editor.probe===p.id:tests[endpoint(p)]==='测试中…'}/><Button label={'编辑'+p.name} isIconOnly icon={<Pen size={15}/>} variant="ghost" onClick={()=>openProxy(p)} isDisabled={locked||unknown||busy}/></div>
    </div>)}
    {!draft.proxies.length&&<div className="empty">{connected&&!canEdit?'暂无代理':'添加一个 HTTP 或 SOCKS5 代理'}</div>}
    </div>
    {draft.proxies.length>0&&!rules.length&&<div className="next">{addRule}</div>}
   </>}
   {page==='连接'&&<>
     {!running&&!unknown&&connectionList.length>0&&(!connected||service.data?.recordsAvailable)&&<p className="hint">代理未启动，以下均为历史记录。</p>}
     <div className="panel">{records(connectionList)}</div>
     {!connected&&<div className="next"><Button label="模拟新连接" onClick={newConnection} isDisabled={!running||unknown||busy}/></div>}
   </>}
   {page==='设置'&&<>
    {head('外观')}<div className="panel">
     <div className="pref"><strong>主题</strong><div className="themes" role="group" aria-label="主题">{([['ember','落日橙'],['blue','科技蓝']] as const).map(([id,title])=><button key={id} aria-pressed={id===palette} onClick={()=>{if(remember('palette',id))setPalette(id)}}><span className={'swatch '+id} aria-hidden="true"/>{title}</button>)}</div></div>
     <div className="pref"><strong>明暗模式</strong><div className="themes" role="group" aria-label="明暗模式">{([['system','跟随系统',Monitor],['light','浅色',Sun],['dark','深色',Moon]] as const).map(([id,title,Icon])=><button key={id} aria-pressed={theme===id} onClick={()=>{if(remember('theme',id))setTheme(id)}}><Icon size={16}/>{title}</button>)}</div></div>
    </div>
    {(!connected||controls)&&<>{head('启动')}<div className="panel">
     {!connected&&<div className="pref"><div><strong>登录 Windows 时启动 Winflux</strong><p className="sub">预览版仅保存偏好，不修改系统启动项。</p></div><Switch label="登录 Windows 时启动 Winflux" isLabelHidden value={login} onChange={v=>{if(remember('login',v?'yes':'no'))setLogin(v)}}/></div>}
     <div className="pref"><div><strong>打开 Winflux 时自动启动代理</strong>{(connected?needsConsent:!ack)&&<p className="sub">首次添加时确认代理范围。</p>}</div><Switch label="打开 Winflux 时自动启动代理" isLabelHidden value={auto} onChange={v=>{if(remember('auto',v?'yes':'no'))setAuto(v)}}/></div>
    </div></>}
    {head('关于')}<div className="panel">
     <div className="pref"><strong>代理范围</strong><Button label="查看说明" onClick={()=>show('scope')}/></div>
     <VersionRow update={updates}/>
    </div>
   </>}
   </>}</div></div>
   {editor.feedback}
   {!connected&&<Feedback {...{dirty,delta,issue,unknown,edits,running,actions}} recheck={finishApply} retry={()=>{if(save(draft,false,true))setScenario('正常运行')}}/>}
   {notice&&<div className="toast" role="status">{notice.startsWith('无法')?<CircleAlert size={16}/>:<Check size={16}/>}{notice}</div>}
 </main>
 {controls&&modal==='clearHistory'&&<Modal title="清空全部连接记录？" close={close}>
   <p>包括筛选条件之外的记录。清空后无法恢复，不会断开连接。</p>
   <footer><Button label="取消" onClick={close}/><Button label="确认清空" variant="destructive" onClick={()=>{close();void editor.clearHistory()}}/></footer>
 </Modal>}
 {modal==='failure'&&<Modal title="启动未完成" close={close}><p>{!connected?'模拟错误 1450 · ':service.data?.driverCode&&service.data.driverCode!=='unknown'?'错误 '+service.data.driverCode+' · ':''}驱动未加载。代理未启动，仍可以编辑规则和测试代理。</p><Button label="知道了" onClick={close}/></Modal>}
 {(modal==='confirm'||modal==='scope'||modal==='consentProxy'||modal==='consentRule')&&<Modal title={modal==='confirm'?'启动代理？':modal==='scope'?'代理范围':'确认代理范围'} close={close}>
    <div className="scope">
     <section><span><Server size={17}/></span><div><strong>使用代理</strong><p>代理 IPv4 TCP 连接。应用直接发给腾讯或阿里公共 DNS 的常用查询也会经代理加密转发。IPv6 和其余非 TCP 流量会被阻止。</p></div></section>
     <section><span><CornerUpRight size={17}/></span><div><strong>直连与阻止</strong><p>未匹配或设为直连的应用正常联网。设为阻止的应用无法新建连接。</p></div></section>
     <section><span><Network size={17}/></span><div><strong>本机与局域网</strong><p>本机回环连接不受影响，局域网仍按规则处理。</p></div></section>
    </div>
    <footer>{modal==='confirm'?<><Button label="暂不启动" onClick={close}/><Button label="确认并启动" variant="primary" onClick={begin}/></>:modal==='scope'?<Button label="知道了" onClick={close}/>:<>
      <Button label="取消" onClick={close}/>
      <Button label="确认并继续" variant="primary" onClick={()=>{
       if(connected)editor.approve(true)
       else{if(persistent)localStorage.setItem('lab:confirmed','yes');confirm(true)}
       if(modal==='consentRule')addApplications()
       else{fields({id:crypto.randomUUID(),name:'',address:'',port:'',protocol:'HTTP'});invalid('');show('proxy')}
      }}/>
    </>}</footer>
 </Modal>}
 {modal==='rule'&&<Modal title={replacement?'重新选择程序':'添加应用'} close={close}>
    <Picker rules={rules} replace={replacement} options={routeOptions(draft)} selected={selected} pick={pick} route={route} select={select} cancel={close} add={items=>{
      if(replacement){
       const index=rules.findIndex(r=>r.id===replacement.id&&r.app===replacement.app)
       if(index<0||items.length!==1||locked||busy||unknown){close();tell('规则已变更，请重新核对。');return}
       update(index,{app:items[0].app,name:items[0].name})
      }else change({...draft,rules:[...rules,...items]})
      close();go('规则')
    }}/>
 </Modal>}
 {deleteProxy&&assigned.length>0?<Modal title="代理仍被引用" close={()=>show('proxy')}>
   <p className="deleteCopy">请先为以下应用选择其他线路，再删除「{deleteTarget}」。</p>
   <p className="deleteCopy">{assigned.map(appName).join('、')}</p>
   <footer><Button label="返回编辑" onClick={()=>show('proxy')}/></footer>
 </Modal>:(modal==='deleteRule'||deleteProxy)&&<Modal title={deleteProxy?'删除代理？':'删除规则？'} close={deleteProxy?()=>show('proxy'):close}>
   <p className="deleteCopy">确认删除「{deleteTarget}」{deleteProxy?'':'的规则'}？{linked?'将同时删除 '+linked+' 个跟随助手的规则。':''}{!deleteProxy?'删除后，此应用的新连接将按默认方式直连。':''}{running?'还需点击「应用」才会生效。':''}</p>
   <footer><Button label="取消" onClick={deleteProxy?()=>show('proxy'):close}/><Button label="确认删除" variant="destructive" onClick={confirmDelete}/></footer>
 </Modal>}
 {modal==='proxy'&&<Modal title={originalProxy?'编辑代理':'添加代理'} close={close}>
   <ProxyForm proxy={proxy} original={originalProxy} edit={fields} error={error} invalid={invalid} validate={validateProxy} commit={finishProxy}
    close={close} remove={()=>show('deleteProxy')} protect={canEdit?editor.protect:undefined}
    preview={!connected&&<><Button label="测试" onClick={()=>probe(proxy)}/>{tests[endpoint(proxy)]&&testLabel(proxy)}</>}/>
 </Modal>}
 </div></Theme>
}

createRoot(document.getElementById('root')!).render(<Lab/>)
