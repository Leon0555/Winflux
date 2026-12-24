'use strict'

// Adapted for Winflux from Serein 1.0.1 packages/electron/src/index.cjs
// (Apache-2.0, c7d225b). One window, no tray. The renderer draws the caption
// inside its rounded surface. The native window still owns all window actions.
const { BrowserWindow, screen, nativeTheme, session, ipcMain } = require('electron')
const fs = require('node:fs')
const path = require('node:path')
const { pathToFileURL } = require('node:url')
const { cornerRegion, fitWindow } = require('./geometry.cjs')
const { createShadow } = require('./shadow.cjs')

const radius = 18
const root = path.join(__dirname, '..')
const dist = path.join(root, 'dist')
const entry = pathToFileURL(path.join(dist, 'index.html')).href

function isolatedSession() {
  const profile = session.fromPartition('winflux', { cache: false })
  const urls = new Set([entry, pathToFileURL(path.join(dist, 'marks', 'tide.svg')).href])
  for (const file of fs.readdirSync(path.join(dist, 'assets'))) {
    if (/^[A-Za-z0-9_-]+\.(js|css)$/.test(file))
      urls.add(pathToFileURL(path.join(dist, 'assets', file)).href)
  }
  profile.webRequest.onBeforeRequest((details, done) => {
    const allowed = details.method === 'GET' && (urls.has(details.url) ||
      (details.resourceType === 'image' && details.url.startsWith('data:image/')))
    done({ cancel: !allowed })
  })
  profile.setPermissionRequestHandler((_, __, answer) => answer(false))
  profile.setPermissionCheckHandler(() => false)
  profile.on('will-download', event => event.preventDefault())
  return profile
}

function createWindow(home, prefs) {
  const file = path.join(home, 'bounds.json')
  let stored
  try { stored = JSON.parse(fs.readFileSync(file, 'utf8')) } catch {}
  let dark = prefs?.theme === 'system' ? nativeTheme.shouldUseDarkColors : prefs?.theme === 'dark'
  const fit = rect => fitWindow(rect, screen.getAllDisplays(), screen.getPrimaryDisplay())
  const window = new BrowserWindow({
    ...fit(stored?.rect),
    title: 'Winflux', icon: path.join(root, 'Winflux.ico'), show: false, autoHideMenuBar: true,
    frame: false,
    roundedCorners: false, thickFrame: true, backgroundMaterial: 'none', backgroundColor: '#00000000',
    webPreferences: {
      session: isolatedSession(), preload: path.join(__dirname, 'preload.cjs'),
      nodeIntegration: false, contextIsolation: true, sandbox: true, webSecurity: true,
      webviewTag: false, spellcheck: false, devTools: false,
    },
  })
  const shadow = createShadow(window)
  const tab = window.webContents
  const trusted = event => !window.isDestroyed() && event.sender === tab &&
    event.senderFrame === tab.mainFrame && event.senderFrame?.url === entry
  tab.setWindowOpenHandler(() => ({ action: 'deny' }))
  for (const event of ['will-navigate', 'will-frame-navigate', 'will-attach-webview', 'will-redirect'])
    tab.on(event, e => e.preventDefault())

  let mask = '', last
  function metrics() {
    const rect = window.getBounds()
    const client = window.getContentBounds()
    const scale = screen.getDisplayMatching(rect).scaleFactor
    const maximized = window.isMaximized() || window.isFullScreen()
    const snapped = window.isSnapped()
    const key = maximized || snapped ? '' : [rect.width, rect.height, scale, client.width].join(':')
    if (key !== mask) {
      try {
        // Keep the invisible Windows resize frame outside the painted surface.
        window.setShape(key ? cornerRegion(rect.width + 16, rect.height + 8, radius) : [])
        mask = key
      } catch {
        if (mask) window.setShape([])
        mask = ''
      }
    }
    const visible = shadow.update(client, mask ? radius : 0, dark, scale)
    return { width: client.width, height: client.height, maximized, snapped, scale, shaped: !!mask, shadow: visible }
  }

  function sync() {
    if (window.isDestroyed()) return
    if (window.isMinimized() || !window.isVisible()) return shadow.hide()
    const next = metrics()
    if (last && Object.keys(next).every(key => next[key] === last[key])) return
    last = next
    tab.send('serein:metrics', next)
  }

  ipcMain.handle('serein:style', (event, nextDark, edge, language) => {
    if (!trusted(event) || typeof nextDark !== 'boolean' || edge !== '18' || language !== 'zh-CN')
      throw Error('Invalid window style')
    dark = nextDark
    return metrics()
  })
  for (const event of ['resize', 'resized', 'maximize', 'unmaximize', 'restore', 'minimize',
                       'show', 'hide', 'move', 'moved', 'enter-full-screen', 'leave-full-screen'])
    window.on(event, sync)
  window.once('closed', shadow.dispose)
  screen.on('display-metrics-changed', sync)
  screen.on('display-removed', () => {
    if (window.isDestroyed() || window.isMaximized()) return
    const { minWidth, minHeight, x, y, width, height } = fit(window.getBounds())
    window.setMinimumSize(minWidth, minHeight)
    window.setBounds({ x, y, width, height })
    sync()
  })

  function remember() {
    if (window.isDestroyed()) return
    const data = { rect: window.getNormalBounds(), maximized: window.isMaximized() }
    try { fs.writeFileSync(file, JSON.stringify(data)) } catch {}
  }
  function show(first) {
    if (window.isDestroyed()) return
    if (first && stored?.maximized === true) window.maximize()
    if (window.isMinimized()) window.restore()
    metrics()
    window.show()
    window.focus()
    sync()
  }
  return { window, tab, trusted, show, remember, load: () => window.loadURL(entry) }
}

module.exports = { createWindow }
