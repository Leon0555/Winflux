import { readFileSync } from 'node:fs'

const setup = new URL('../../../../integration/Winflux.Setup/', import.meta.url)
export const build = readFileSync(new URL('Version.txt', setup), 'utf8').trim()
export const release = readFileSync(new URL('Release.txt', setup), 'utf8').trim()
if (!/^\d{4}\.\d{2}\.\d{2}\.\d+$/.test(build)) throw Error('Invalid Winflux version')
if (!/^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(-rc\.(0|[1-9]\d*))?$/.test(release))
  throw Error('Invalid Winflux release')
