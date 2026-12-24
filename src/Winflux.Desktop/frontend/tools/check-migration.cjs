'use strict'

// Create an isolated Chromium LevelDB with the legacy WebView2 directory layout.
// Only the fixture's explicit LOCALAPPDATA tree is used, never the user's profile.
const assert = require('node:assert/strict')
const fs = require('node:fs')
const path = require('node:path')
const { createHash } = require('node:crypto')
const { launch, isolatedProfile } = require('./fixture.cjs')

async function check() {
  const profile = isolatedProfile()
  const home = path.join(profile, 'Local/Winflux')
  const legacy = path.join(home, 'WebView2/EBWebView/Default')
  const levels = path.join(legacy, 'Local Storage/leveldb')
  const originals = () => fs.readdirSync(levels).map(file => [file,
    createHash('sha256').update(fs.readFileSync(path.join(levels, file))).digest('hex')])
  const defaults = { theme: 'light', palette: 'ember', auto: false }
  async function open(prefs, fn) {
    const fixture = await launch({ profile, init: { first: true, prefs } })
    try {
      const deadline = Date.now() + 12000
      while (!fixture.messageLog.some(m => m.op === 'host.ready') && Date.now() < deadline && fixture.child.exitCode === null)
        await new Promise(resolve => setTimeout(resolve, 50))
      const page = fixture.app.windows().find(p => p.url().startsWith('file:'))
      assert.ok(page, 'Expected a visible window after migration')
      await page.locator('html[data-ready=true]').waitFor({ timeout: 8000 })
      await fn(fixture, page)
    } finally { await fixture.close() }
  }
  try {
    await open(null, async ({ messageLog }, page) => {
      assert.deepEqual(await page.evaluate(() => window.winflux.init.prefs), defaults)
      assert.deepEqual(messageLog.find(m => m.op === 'host.prefs')?.prefs, defaults)
    })
    await open(defaults, async ({ app }) => {
      await app.evaluate(async ({ session, WebContentsView }, folder) => {
        const url = 'https://winflux.test/index.html'
        const isolated = session.fromPath(folder, { cache: false })
        isolated.webRequest.onBeforeRequest((request, done) => done({ cancel: request.url !== url }))
        isolated.protocol.handle('https', () => new Response('<!doctype html>', { headers: { 'Content-Type': 'text/html' } }))
        const view = new WebContentsView({ webPreferences: { session: isolated, nodeIntegration: false, sandbox: true } })
        await view.webContents.loadURL(url)
        await view.webContents.executeJavaScript(
          "localStorage.setItem('lab:theme','dark');localStorage.setItem('lab:auto','yes');" +
          "localStorage.setItem('lab:palette','blue');localStorage.setItem('unrelated','not-a-preference')")
        isolated.flushStorageData()
        view.webContents.close()
      }, legacy)
    })
    const before = originals()
    assert.ok(before.length)
    await open(null, async ({ messageLog }, page) => {
      const expected = { theme: 'dark', palette: 'blue', auto: true }
      assert.deepEqual(await page.evaluate(() => window.winflux.init.prefs), expected)
      assert.deepEqual(messageLog.find(m => m.op === 'host.prefs')?.prefs, expected)
      assert.ok(!JSON.stringify(messageLog).includes('not-a-preference'))
      assert.ok(!messageLog.some(m => m.op === 'daily.start'))
    })
    assert.deepEqual(originals(), before)
    await open(defaults, async ({ messageLog }, page) => {
      assert.deepEqual(await page.evaluate(() => window.winflux.init.prefs), defaults)
      assert.ok(!messageLog.some(m => m.op === 'host.prefs'))
    })
    assert.deepEqual(originals(), before)
    assert.deepEqual(fs.readdirSync(path.join(home, 'Electron')), ['bounds.json'])
    console.log('PASS synthetic migration, old files unchanged, no unexpected startup, new preferences take priority')
  } finally { fs.rmSync(profile, { recursive: true, force: true, maxRetries: 5, retryDelay: 200 }) }
}
check().catch(error => { console.error(error); process.exitCode = 1 })
