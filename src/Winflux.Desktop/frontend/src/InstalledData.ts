import type {Config, RecordItem} from './Routing'

// Until the host has replied, the installed app has no local fallback rules or activity.
export const initial: Config = {proxies: [], rules: []}
export const sample: RecordItem[] = []
export const demo: {name: string; path: string; running: boolean}[] = []