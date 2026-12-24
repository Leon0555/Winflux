export type ProxyEntry = {
  id: string
  name: string
  protocol: string
  address: string
  port: string
  auth?: string
}

export type Rule = {
  id?: string
  app: string
  name?: string
  route: string
  enabled: boolean
  follow?: string
}

export type Config = { proxies: ProxyEntry[]; rules: Rule[] }

export type RecordItem = {
  app: string
  via: string
  time: string
  run: number
  ok: boolean
  previous?: boolean
  oldPath?: boolean
  ruleId?: string
}

export const routeName = (conf: Config, id: string) =>
  ({direct: '直连', block: '阻止'}[id] ?? conf.proxies.find(p => p.id === id)?.name ?? '未知代理')

export const endpoint = (p: ProxyEntry) => JSON.stringify([p.protocol, p.address, p.port, p.auth])

// Group the view only. Control callbacks still address the original draft index.
export function ruleRows(rules:Rule[],active:Map<string,Rule>,collapsed:ReadonlySet<string>,matches?:(rule:Rule)=>boolean){
 const roots=new Set(rules.filter(r=>!r.follow).map(r=>r.id))
 const rows=rules.map((rule,index)=>{
   // Keep a manual override in place until Apply, even when it stops following.
   const parent=rule.follow??(rule.id?active.get(rule.id)?.follow:undefined)
   const owner=parent&&roots.has(parent)?parent:undefined
   return {rule,index,owner,linked:!!owner&&!!rule.follow,helpers:[] as Rule[]}
 })
 const groups=new Map<string,typeof rows>()
 for(const row of rows){
   if(!row.owner)continue
   const group=groups.get(row.owner)??[]
   group.push(row)
   groups.set(row.owner,group)
 }
 const result=[]
 for(const row of rows){
   if(row.owner)continue
   const id=row.rule.id
   const group=id?groups.get(id)??[]:[]
   const matched=!matches||matches(row.rule)
   const children=matched?group:group.filter(child=>matches!(child.rule))
   if(!matched&&!children.length)continue
   result.push({...row,helpers:children.filter(child=>child.linked).map(child=>child.rule)})
   for(const child of children){
     if(!child.linked||!id||!collapsed.has(id))result.push(child)
   }
 }
 return result
}

// Only restore a link that the active configuration already owns. An assistant
// with an applied independent rule must never join a parent just by matching it.
export function editRule(rules:Rule[],index:number,patch:Partial<Rule>,original?:Rule){
 const target=rules[index]
 const parent=original?.follow && rules.find(r=>r.id===original.follow)
 const next:Rule={...target,...patch,follow:undefined}
 if(parent && next.app===original?.app && next.enabled===parent.enabled && next.route===parent.route)
   next.follow=parent.id
 return rules.flatMap((rule,i)=>{
   if(i===index)return [next]
   if(!target.id||rule.follow!==target.id)return [rule]
   if(patch.app && patch.app!==target.app)return []
   return [{...rule,...patch}]
 })
}
