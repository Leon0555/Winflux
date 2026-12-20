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