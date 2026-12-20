export type ProxyEntry = { id:string; name:string; protocol:string; address:string; port:string; auth?:string }
export type Rule = { id?:string; app:string; name?:string; route:string; enabled:boolean; follow?:string }
export type Config = {proxies:ProxyEntry[]; rules:Rule[]}
export const apps = ['Microsoft Edge','Firefox','Windows Terminal','Visual Studio Code','Teams','Slack','OneDrive','Notion']
export const initial:Config = {
  proxies:[
   {id:'office', name:'办公代理', protocol:'SOCKS5', address:'192.0.2.10', port:'1080'},
   {id:'backup', name:'备用代理', protocol:'HTTP', address:'proxy.example', port:'7890'}
  ],
  rules:apps.slice(0,3).map((app,i)=>({app,route:['office','backup','direct'][i],enabled:true}))
}
export const routeName=(conf: Config,id:string)=>({direct:'直连',block:'阻止'}[id] ?? conf.proxies.find(p=>p.id===id)?.name ?? '未知代理')
export const endpoint=(p:ProxyEntry)=>JSON.stringify([p.protocol,p.address,p.port,p.auth])
export const storedKey='winflux.lab.stored.v1'
export type RecordItem = {app:string; via:string; time:string; run:number; ok:boolean; previous?:boolean; oldPath?:boolean; ruleId?:string}
export const sample:RecordItem[]=[
 {app:apps[0], via:'办公代理',time:'14:35:09',run:1,ok:true},
 {app:apps[1], via:'备用代理',time:'14:34:27',run:1,ok:true},
 {app:apps[0], via:'办公代理',time:'14:32:12',run:1,ok:true},
 {app:apps[1], via:'备用代理',time:'11:02:39',run:0,ok:true}
]
