'use strict'

// Read the single-use endpoint before starting any renderer or utility process.
// The desktop client owns identity, the tray and the privileged service channel.
const pipe = process.env.WINFLUX_UI_PIPE
delete process.env.WINFLUX_UI_PIPE
const { app, ipcMain, Menu } = require('electron')
const { lstatSync, mkdirSync } = require('node:fs')
const net = require('node:net')
const path = require('node:path')
const { createWindow } = require('./window.cjs')
const { migrate } = require('./migrate.cjs')
const { PIPE, MAX_FRAME, initial, preferences, viewState, request, fileList, encode, lines } = require('./protocol.cjs')

const replies = new Set([
  'daily.snapshot', 'daily.result', 'daily.auto', 'daily.tray',
  'release.read', 'release.check', 'release.open', 'catalog', 'browse', 'drop', 'restore', 'github',
])

function start(local) {
  const home = path.join(local, 'Winflux', 'Electron')
  mkdirSync(home, { recursive: true })
  if (lstatSync(path.dirname(home)).isSymbolicLink() || lstatSync(home).isSymbolicLink())
    throw Error('Invalid window data path')
  // Only bounds.json is persistent here. The desktop client removes the
  // per-launch Chromium directory after this exact child process exits.
  const profile = path.join(home, 'session-' + pipe.slice(-32))
  mkdirSync(profile)
  app.setName('Winflux')
  app.setAppUserModelId('Winflux.Desktop')
  app.setPath('userData', profile)
  app.setPath('sessionData', profile)
  app.enableSandbox()

  const socket = net.connect({ path: pipe })
  let frame, seed, closing = false, presented = false, parking = false
  let pending = true, checkpoint = null, lastState, ticket = 0
  const timeout = setTimeout(() => finish(1), 30000)

  function finish(code) {
    if (closing) return
    closing = true
    clearTimeout(timeout)
    if (presented) frame.remember()
    socket.destroy()
    if (frame && !frame.window.isDestroyed()) frame.window.destroy()
    app.exit(code)
  }
  function send(message) {
    if (!message || closing || parking) return
    try {
      const line = encode(message)
      if (socket.writableLength > MAX_FRAME * 2) return finish(1)
      socket.write(line)
    } catch { finish(1) }
  }
  function state() {
    if (!frame || closing || parking) return
    const visible = presented && frame.window.isVisible() && !frame.window.isMinimized()
    const busy = !presented || pending
    if (lastState?.visible === visible && lastState.pending === busy) return
    lastState = { op: 'host.state', pending: busy, visible }
    send(lastState)
  }
  async function open() {
    await app.whenReady()
    if (closing) return
    Menu.setApplicationMenu(null)
    const initializePrefs = seed.first && seed.prefs === null
    if (initializePrefs) {
      seed.prefs = await migrate(local, home, pipe.slice(-32)) ??
        { theme: 'light', palette: 'ember', auto: false }
      if (closing) return
    }
    frame = createWindow(home, seed.prefs)
    const { window, tab, trusted } = frame
    let painted = false, ready = false, closeConfirmed = 0
    function parkIfIdle() {
      if (!closeConfirmed || closeConfirmed !== ticket || window.isVisible() || pending || parking) return
      send({ op: 'host.park', session: checkpoint })
      parking = true
    }
    function present() {
      if (closing || presented || !painted || !ready) return
      clearTimeout(timeout)
      presented = true
      frame.show(true)
      state()
      if (initializePrefs) send({ op: 'host.prefs', prefs: seed.prefs })
      send({ op: 'host.ready' })
    }
    function on(channel, action) {
      ipcMain.on('winflux:' + channel, (event, ...args) => {
        if (!closing && !parking && trusted(event)) action(...args)
      })
    }
    ipcMain.on('winflux:init', event => {
      event.returnValue = !closing && !parking && trusted(event) ? seed : null
    })
    on('request', message => send(request(message)))
    on('caption', action => {
      if (!presented || !window.isVisible() || window.isMinimized()) return
      if (action === 'minimize') window.minimize()
      if (action === 'maximize') {
        if (window.isMaximized()) window.unmaximize()
        else window.maximize()
      }
      // Reuse the ordinary close path, including pending edits and tray parking.
      if (action === 'close') window.close()
    })
    on('drop', paths => send(fileList('drop', paths)))
    on('state', (busy, view) => {
      if (typeof busy !== 'boolean') return
      pending = busy
      checkpoint = viewState(view)
      state()
      parkIfIdle()
    })
    on('prefs', value => {
      const prefs = preferences(value)
      if (prefs) send({ op: 'host.prefs', prefs })
    })
    on('painted', () => { painted = true; present() })
    window.once('ready-to-show', () => { ready = true; present() })
    for (const event of ['show', 'hide', 'minimize', 'restore']) window.on(event, state)
    window.on('close', event => {
      if (closing) return
      event.preventDefault()
      if (parking || !presented) return
      frame.remember()
      window.hide()
      tab.send('winflux:closing', ++ticket)
    })
    on('closed', serial => {
      if (serial !== ticket) return
      closeConfirmed = serial
      parkIfIdle()
    })
    window.once('closed', () => finish(1))
    tab.once('render-process-gone', () => finish(1))
    tab.once('preload-error', () => finish(1))
    state()
    await frame.load()
  }

  const read = lines(message => {
    if (closing) return
    if (!seed) {
      seed = initial(message)
      void open().catch(() => finish(1))
      return
    }
    if (message.op === 'host.exit') return finish(0)
    if (parking) return
    if (message.op === 'host.show') {
      ++ticket
      if (presented) frame.show(false)
    } else if (frame && replies.has(message.op)) {
      frame.tab.send('winflux:reply', message)
    }
  })
  socket.on('data', chunk => {
    try { read(chunk) } catch { finish(1) }
  })
  for (const event of ['error', 'end', 'close']) socket.on(event, () => finish(1))
  app.on('before-quit', () => finish(0))
}

const local = process.env.LOCALAPPDATA
if (!PIPE.test(pipe) || !local || !path.isAbsolute(local)) app.exit(2)
else {
  try { start(local) } catch { app.exit(1) }
}
