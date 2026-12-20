import type {Config, RecordItem} from '../../../src/Winflux.Desktop/frontend/src/Routing'

const apps = ['Microsoft Edge','Firefox','Windows Terminal','Visual Studio Code','Teams','Slack','OneDrive','Notion']
export const demo=apps.map((name,i)=>({name,path:name,running:i<3}))
export const initial:Config = {
  proxies:[
   {id:'office', name:'办公代理', protocol:'SOCKS5', address:'192.0.2.10', port:'1080'},
   {id:'backup', name:'备用代理', protocol:'HTTP', address:'proxy.example', port:'7890'}
  ],
  rules:apps.slice(0,3).map((app,i)=>({app,route:['office','backup','direct'][i],enabled:true}))
}
export const sample:RecordItem[]=[
 {app:apps[0], via:'办公代理',time:'14:35:09',run:1,ok:true},
 {app:apps[1], via:'备用代理',time:'14:34:27',run:1,ok:true},
 {app:apps[0], via:'办公代理',time:'14:32:12',run:1,ok:true},
 {app:apps[1], via:'备用代理',time:'11:02:39',run:0,ok:true}
]
