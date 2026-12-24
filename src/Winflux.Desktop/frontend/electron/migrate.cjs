'use strict'

// One-time import of Winflux's own three WebView2 preferences. Chromium only
// opens a private copy. Never navigate a network session to the old origin.
const fs = require('node:fs')
const path = require('node:path')
const { session, WebContentsView } = require('electron')
const { preferences } = require('./protocol.cjs')

const origin = 'https://winflux.test/index.html'
function legacyStore(local) {
  let folder = local
  for (const name of ['Winflux', 'WebView2', 'EBWebView', 'Default', 'Local Storage', 'leveldb']) {
    folder = path.join(folder, name)
    const stat = fs.lstatSync(folder)
    if (stat.isSymbolicLink() || !stat.isDirectory()) return null
  }
  return folder
}

function snapshot(source, temp) {
  const db = path.join(temp, 'Local Storage', 'leveldb')
  fs.mkdirSync(db, { recursive: true })
  let bytes = 0
  const files = fs.readdirSync(source)
  if (files.length > 256 || !files.includes('CURRENT')) return false
  for (const name of files) {
    if (!/^(CURRENT|MANIFEST-\d+|\d+\.(log|ldb|sst))$/.test(name)) continue
    const file = path.join(source, name)
    const stat = fs.lstatSync(file)
    bytes += stat.size
    if (!stat.isFile() || stat.isSymbolicLink() || stat.nlink !== 1 || bytes > 16 * 1024 * 1024) return false
    fs.copyFileSync(file, path.join(db, name), fs.constants.COPYFILE_EXCL)
  }
  const manifest = fs.readFileSync(path.join(db, 'CURRENT'), 'utf8')
  return /^MANIFEST-\d+\n$/.test(manifest) && files.includes(manifest.trim())
}

async function read(profile) {
  const isolated = session.fromPath(profile, { cache: false })
  isolated.setPermissionRequestHandler((_, __, answer) => answer(false))
  isolated.setPermissionCheckHandler(() => false)
  isolated.webRequest.onBeforeRequest((request, done) => done({ cancel: request.url !== origin }))
  isolated.protocol.handle('https', request => request.url === origin
    ? new Response('<!doctype html><title>Winflux</title>', {
      headers: { 'Content-Type': 'text/html', 'Content-Security-Policy': "default-src 'none'" },
    }) : Response.error())
  const view = new WebContentsView({ webPreferences: {
    session: isolated, devTools: false, nodeIntegration: false, contextIsolation: true, sandbox: true, spellcheck: false,
  } })
  const tab = view.webContents
  tab.setWindowOpenHandler(() => ({ action: 'deny' }))
  tab.on('will-navigate', event => event.preventDefault())
  let timeout
  try {
    const load = async () => {
      await tab.loadURL(origin)
      if (tab.getURL() !== origin) return null
      const [theme, palette, auto] = await tab.executeJavaScript(
        "['lab:theme','lab:palette','lab:auto'].map(key => localStorage.getItem(key))")
      if (theme === null && palette === null && auto === null) return null
      if (auto !== null && auto !== 'yes' && auto !== 'no') return null
      // The old release uses light, ember and disabled for absent keys.
      return preferences({ theme: theme ?? 'light', palette: palette ?? 'ember', auto: auto === 'yes' })
    }
    return await Promise.race([load(), new Promise(resolve => { timeout = setTimeout(() => resolve(null), 4000) })])
  } finally {
    clearTimeout(timeout)
    if (!tab.isDestroyed()) tab.close()
    isolated.protocol.unhandle('https')
    await isolated.clearData().catch(() => {})
  }
}

async function migrate(local, home, instance) {
  try {
    const source = legacyStore(local)
    if (!source || !/^[a-f0-9]{32}$/.test(instance) || fs.lstatSync(home).isSymbolicLink()) return null
    // Chromium retains an open database lock even after clearData(). The .NET
    // client deletes this one instance directory after waiting for child exit.
    const temp = path.join(home, 'migration-' + instance)
    fs.mkdirSync(temp)
    if (!snapshot(source, temp)) return null
    return await read(temp)
  } catch {
    return null
  }
}

module.exports = { migrate }
