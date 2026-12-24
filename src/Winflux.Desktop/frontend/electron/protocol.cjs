'use strict'

const PIPE = /^\\\\\.\\pipe\\Winflux\.UI\.[a-f0-9]{32}$/
const MAX_FRAME = 8 * 1024 * 1024
const object = value => value !== null && typeof value === 'object' && !Array.isArray(value)
const string = value => typeof value === 'string'
const boolean = value => typeof value === 'boolean'

function preferences(value) {
  if (!object(value) || !['light', 'dark', 'system'].includes(value.theme) ||
      !['ember', 'blue'].includes(value.palette) || !boolean(value.auto)) return null
  return { theme: value.theme, palette: value.palette, auto: value.auto }
}

// Never put configuration, login data, application metadata or history into the
// tray checkpoint. The host keeps this limited view state in memory.
function viewState(value) {
  if (!object(value) || !['概览', '规则', '代理', '连接', '设置'].includes(value.page)) return null
  const { page, manualRail, filter, onlyThisRun, ruleQuery, collapsed } = value
  const view = {
    page,
    manualRail: boolean(manualRail) ? manualRail : null,
    filter: string(filter) ? filter : object(filter) && string(filter.path)
      ? { path: filter.path, ruleId: string(filter.ruleId) ? filter.ruleId : undefined } : '',
    onlyThisRun: onlyThisRun === true,
    ruleQuery: string(ruleQuery) ? ruleQuery : '',
    collapsed: Array.isArray(collapsed) ? collapsed.filter(string) : [],
  }
  return Buffer.byteLength(JSON.stringify(view)) <= 128 * 1024 ? view : null
}

function initial(message) {
  if (message?.op !== 'host.init' || !boolean(message.first)) throw Error('Expected host.init')
  const prefs = preferences(message.prefs)
  if (message.prefs !== null && !prefs) throw Error('Invalid preferences')
  return { first: message.first, prefs, session: viewState(message.session) }
}

// The renderer cannot request host lifecycle commands, raw pipe writes or
// arbitrary shell targets. The .NET client validates the application payload.
const edits = {
  'daily.start': ['runId'],
  'daily.stop': ['runId'],
  'daily.apply': ['config', 'runId', 'activeRevision', 'publication', 'pathUpdates'],
  'daily.save': ['config', 'confirmed'],
  'daily.clear': ['epoch', 'through'],
  'daily.test': ['proxyId'],
  'daily.protect': ['login'],
}

function request(message) {
  if (!object(message) || !string(message.op)) return null
  const { op, requestId, revision, ruleId, paths } = message
  if (['release.read', 'release.check', 'release.open', 'catalog', 'browse', 'github'].includes(op))
    return { op }
  if (op === 'restore') return fileList(op, paths)
  if (op === 'daily.read') return string(ruleId) ? { op, ruleId } : { op }
  if (!Object.hasOwn(edits, op) || !string(requestId) || !string(revision)) return null
  const command = { op, requestId, revision }
  for (const key of edits[op]) if (Object.hasOwn(message, key)) command[key] = message[key]
  return command
}

function fileList(op, paths) {
  if (!Array.isArray(paths) || paths.length > 512 || !paths.every(string)) return null
  return { op, paths }
}

function encode(value) {
  const text = JSON.stringify(value)
  if (Buffer.byteLength(text) > MAX_FRAME) throw Error('Frame too large')
  return text + '\n'
}

// Split bytes before decoding so a partial UTF-8 sequence remains intact. The
// limit applies to each line, including a line without a terminator.
function lines(receive) {
  const utf8 = new TextDecoder('utf-8', { fatal: true })
  let fragments = [], size = 0
  return chunk => {
    for (let start = 0; start < chunk.length;) {
      const end = chunk.indexOf(10, start)
      const part = chunk.subarray(start, end < 0 ? chunk.length : end)
      size += part.length
      if (size > MAX_FRAME) throw Error('Frame too large')
      if (end < 0) { fragments.push(part); return }
      const data = fragments.length ? Buffer.concat([...fragments, part], size) : part
      fragments = []
      size = 0
      const message = JSON.parse(utf8.decode(data))
      if (!object(message) || !string(message.op)) throw Error('Invalid host message')
      receive(message)
      start = end + 1
    }
  }
}

module.exports = { PIPE, MAX_FRAME, initial, preferences, viewState, request, fileList, encode, lines }
