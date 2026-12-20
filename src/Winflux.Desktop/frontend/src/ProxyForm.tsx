import {useEffect,useRef,useState,type ReactNode} from 'react'
import {Button} from '@astryxdesign/core/Button'
import {TextInput} from '@astryxdesign/core/TextInput'
import {Selector} from '@astryxdesign/core/Selector'
import {Switch} from '@astryxdesign/core/Switch'
import {Trash2} from 'lucide-react'
import type {ProxyEntry} from '../../mocks/fixtures'

type Props={
 proxy:ProxyEntry; original?:ProxyEntry; error:string
 edit:(p:ProxyEntry)=>void; invalid:(error:string)=>void; validate:(p:ProxyEntry)=>string
 commit:(p:ProxyEntry)=>void; close:()=>void; remove:()=>void; preview?:ReactNode
 protect?:(p:ProxyEntry,user:string,password:string)=>Promise<string|undefined>
}

function loginError(protocol:string,user:string,password:string){
 if(!user.trim()||!password)return '请填写账号和密码'
 if(protocol!=='SOCKS5'&&user.includes(':'))return 'HTTP 和 HTTPS 的账号不能含冒号'
 if(/[\x00-\x1f\x7f-\x9f]/.test(user+password))return '账号或密码含有控制字符'
 if([user,password].some(value=>new TextEncoder().encode(value).length>255))return '账号和密码各自不能超过 255 字节'
 return ''
}

// Secret input never enters the proxy draft, the tray snapshot, or browser storage.
export function ProxyForm({proxy,original,error,edit,invalid,validate,commit,close,remove,preview,protect}:Props){
 const [enabled,enable]=useState(!!proxy.auth)
 const [replace,setReplace]=useState(false)
 const [user,setUser]=useState(''),[password,setPassword]=useState('')
 const [fault,setFault]=useState(''),[working,wait]=useState(false)
 const live=useRef(true)
 useEffect(()=>{live.current=true;return ()=>{live.current=false}},[])
 const same=original&&original.protocol===proxy.protocol&&original.address.trim().toLowerCase()===proxy.address.trim().toLowerCase()&&+original.port===+proxy.port
 const reuse=!!original?.auth&&same&&!replace
 const named=error==='代理名称不能超过 128 个字符'||error==='请填写代理名称'||error==='请换一个代理名称'
 const bad=(value:string)=>error===value?{type:'error' as const}:undefined
 const clear=()=>{setUser('');setPassword('');setFault('')}
 function change(update:Partial<ProxyEntry>){
   if(working)return
   if(!('name' in update))clear()
   edit({...proxy,...update});invalid('')
 }
 async function submit(){
   if(working)return
   const p={...proxy,address:proxy.address.trim(),name:proxy.name.trim()}
   const problem=validate(p)
   if(problem){invalid(problem);return}
   if(enabled&&!reuse){
     const issue=loginError(p.protocol,user,password)
     if(issue){setFault(issue);return}
     wait(true);setFault('')
     const key=await protect?.(p,user,password)
     if(!live.current)return
     wait(false)
     if(!key){setFault('无法加密保存认证信息，请核查后台后重试');return}
     p.auth=key
   }
   if(!enabled)delete p.auth
   clear();commit(p)
 }
 return <>
   <div className="fieldBox"><TextInput label="名称" placeholder="例如 办公代理" value={proxy.name} isDisabled={working} status={named?{type:'error'}:undefined} onChange={name=>change({name})}/>
    <small className="fieldError" role="alert">{named&&error}</small></div>
   <Selector label="协议" value={proxy.protocol} options={['HTTP','HTTPS','SOCKS5']} isDisabled={working} onChange={protocol=>change({protocol})}/>
   <div className="fieldBox"><div className="endpoint">
     <TextInput label="地址" status={bad('请填写 IPv4 地址或域名')} placeholder="IPv4 或域名" value={proxy.address} isDisabled={working} onChange={address=>change({address})}/>
     <TextInput label="端口" status={bad('端口范围为 1 至 65535')} value={proxy.port} isDisabled={working} onChange={port=>change({port})}/>
   </div><small className="fieldError" role="alert" style={{textAlign:error.startsWith('端口')?'right':'left'}}>{!named&&error}</small></div>
   {protect&&<div className="proxyLogin">
     <div className="authChoice"><strong>账号密码认证</strong>
       {enabled&&reuse&&<><span className="sub">已设置</span><button type="button" className="link" onClick={()=>setReplace(true)}>更换</button></>}
       {enabled&&replace&&same&&<button type="button" className="link" disabled={working} onClick={()=>{clear();setReplace(false)}}>保留原凭据</button>}
       <Switch label="账号密码认证" isLabelHidden value={enabled} isDisabled={working} onChange={value=>{clear();enable(value);setReplace(false)}}/>
     </div>
     {enabled&&!reuse&&<>
       <div className="loginPair">
         <TextInput label="账号" value={user} autoComplete="off" hasAutoCorrect={false} isDisabled={working} onChange={v=>{setUser(v);setFault('')}}/>
         <TextInput label="密码" type="password" value={password} autoComplete="new-password" isDisabled={working} onChange={v=>{setPassword(v);setFault('')}}/>
       </div>
       <small role="alert" className={fault?'danger':'muted'}>{fault||(original?.auth&&!same?'代理地址、端口或协议已变更，请重新填写认证信息。':
        proxy.protocol==='HTTPS'?'凭据仅在本机加密保存。':'此协议不加密传给代理服务器的账号密码。')}</small>
     </>}
   </div>}
   <footer>
     {original&&<button type="button" className="deleteProxy" title="删除代理" aria-label="删除代理" disabled={working} onClick={remove}><Trash2 size={16}/></button>}
     {preview}<div style={{flex:1}}/><Button label="取消" variant="ghost" onClick={close}/>
     <Button label={original?'完成':'添加代理'} variant="primary" isLoading={working} onClick={submit}/>
   </footer>
 </>
}
