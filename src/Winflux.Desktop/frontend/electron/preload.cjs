'use strict'

// Adapted from Serein 1.0.1 preload.cjs (Apache-2.0, c7d225b) for the fixed
// Winflux APIs. Main verifies the exact top-level URL and WebContents
// before returning the seed or accepting any of these fixed actions.
const { contextBridge, ipcRenderer, webUtils } = require('electron')

if (process.isMainFrame && location.protocol === 'file:') {
  const init = ipcRenderer.sendSync('winflux:init')
  if (!init) throw Error('Untrusted window')
  const listeners = new Set()
  const receive = data => {
    for (const handle of listeners) handle(data)
  }
  ipcRenderer.on('winflux:reply', (_, data) => receive(data))
  // A close request passes through the renderer event queue so any pending
  // editor state update reaches main before it decides whether to release it.
  ipcRenderer.on('winflux:closing', (_, ticket) => ipcRenderer.send('winflux:closed', ticket))
  contextBridge.exposeInMainWorld('winflux', {
    init,
    subscribe: handle => {
      if (typeof handle !== 'function') throw TypeError('Expected listener')
      listeners.add(handle)
      return () => { listeners.delete(handle) }
    },
    postMessage: message => ipcRenderer.send('winflux:request', message),
    postMessageWithAdditionalObjects: (message, files) => {
      if (message?.op !== 'drop' || !Array.isArray(files)) return
      if (files.length > 512) {
        receive({ op: 'drop', error: '每次最多选择 512 个文件。' })
        return
      }
      try {
        const paths = files.map(file => webUtils.getPathForFile(file))
        ipcRenderer.send('winflux:drop', paths)
      } catch {
        receive({ op: 'drop', error: '读取失败，请重新选择本机应用。' })
      }
    },
    state: (pending, session) => ipcRenderer.send('winflux:state', pending, session),
    prefs: prefs => ipcRenderer.send('winflux:prefs', prefs),
    painted: () => ipcRenderer.send('winflux:painted'),
    caption: action => {
      if (action === 'minimize' || action === 'maximize' || action === 'close')
        ipcRenderer.send('winflux:caption', action)
    },
  })
  contextBridge.exposeInMainWorld('serein', {
    role: 'main', edge: '18', comparing: false, settings: true, commands: false,
    style: (dark, edge, language) => ipcRenderer.invoke('serein:style', dark, edge, language),
    listen: handler => {
      const receive = (_, info) => handler(info)
      ipcRenderer.on('serein:metrics', receive)
      return () => { ipcRenderer.removeListener('serein:metrics', receive) }
    },
  })
}
