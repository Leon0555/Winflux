import {useEffect,useLayoutEffect,useRef,useState} from 'react'
import {TextInput} from '@astryxdesign/core/TextInput'
import {Search,X} from 'lucide-react'
import {restored} from './Host'
import {AppPath,appName} from './Picker'
import {routeName,type Config,type Rule} from './Routing'

export function useRuleView(visible:boolean,modalOpen:boolean,draft:Config){
 const [query,setQuery]=useState(restored.ruleQuery)
 const [collapsed,collapse]=useState(()=>new Set(restored.collapsed))
 const [filtered,foldMatches]=useState(new Set<string>())
 const [target,locate]=useState<string>()
 const input=useRef<HTMLInputElement>(null)
 const needle=query.trim().toLowerCase()
 const matches=needle?(rule:Rule)=>[appName(rule),rule.app,routeName(draft,rule.route)].some(text=>text.toLowerCase().includes(needle)):undefined
 function search(value:string){
   setQuery(value)
   foldMatches(new Set())
   locate(undefined)
 }
 function toggle(id:string){
   const set=needle?foldMatches:collapse
   set(previous=>{
     const next=new Set(previous)
     if(next.has(id))next.delete(id)
     else next.add(id)
     return next
   })
 }
 function reveal(rule:Rule){
   search('')
   const owner=rule.follow||rule.id
   if(owner)collapse(previous=>{const next=new Set(previous);next.delete(owner);return next})
   locate(rule.id??rule.app)
 }
 useLayoutEffect(()=>{
   if(!visible||!target)return
   const row=document.querySelector<HTMLElement>('.ruleIdentity[data-locate="true"]')
   row?.scrollIntoView({block:'nearest'})
   const timer=setTimeout(()=>locate(undefined),1450)
   return ()=>clearTimeout(timer)
 },[visible,target])
 useEffect(()=>{
   if(!visible||modalOpen)return
   function find(e:KeyboardEvent){
     if(e.ctrlKey&&!e.altKey&&e.key.toLowerCase()==='f'){
       e.preventDefault()
       input.current?.focus()
       input.current?.select()
     }
   }
   window.addEventListener('keydown',find)
   return ()=>window.removeEventListener('keydown',find)
 },[visible,modalOpen])
 const field=<div className="ruleSearch">
   <TextInput label="搜索规则" isLabelHidden ref={input} startIcon={<Search size={15}/>}
     placeholder="搜索应用、路径或线路" value={query} onChange={search} hasClear
     onKeyDown={e=>{if(e.key==='Escape'&&!e.nativeEvent.isComposing)search('')}}/>
   {!query&&<kbd>Ctrl F</kbd>}
 </div>
 return {query,groups:collapsed,matches,collapsed:needle?filtered:collapsed,toggle,reveal,target,field,reset:()=>search('')}
}

export function LogSearch({path,name,text,change}:{path?:string;name:string;text:string;change:(value:string)=>void}){
 const input=useRef<HTMLInputElement>(null)
 return <div className="logSearch">
   {path&&<AppPath path={path}>
     <button className="scopeChip" aria-label={'取消精确筛选 '+name} onClick={()=>{change('');input.current?.focus()}}>
       <span>{name}</span><X size={14} aria-hidden/>
     </button>
   </AppPath>}
   <TextInput ref={input} label="搜索应用" placeholder={path?'搜索全部应用':'搜索应用或路径'}
     isLabelHidden hasClear startIcon={<Search size={15}/>} value={text} onChange={change}/>
 </div>
}
