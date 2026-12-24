'use strict'

// Offline interaction checks against the actual packaged shell, with a disposable
// profile and test pipe. Run with a Playwright installation on NODE_PATH.
const assert = require('node:assert/strict')
const { setTimeout: delay } = require('node:timers/promises')
const path = require('node:path')
const fs = require('node:fs')
const { launch } = require('./fixture.cjs')

async function until(test, description, timeout = 8000) {
  const deadline = Date.now() + timeout
  while (!await test()) {
    if (Date.now() > deadline) throw Error('Timed out waiting for ' + description)
    await delay(35)
  }
}

async function check() {
  const report = path.resolve(__dirname, '../.tmp/results')
  fs.mkdirSync(report, { recursive: true })
  const fixture = await launch()
  const { app, profile, send, messageLog: log } = fixture
  const last = op => log.findLast(item => item.op === op)
  try {
    const page = await app.firstWindow({ timeout: 9000 })
    page.setDefaultTimeout(6000)
    const errors = []
    page.on('pageerror', error => errors.push(error.message))
    await until(() => last('host.ready'), 'first paint')
    const metrics = await app.evaluate(({ app, BrowserWindow }) => {
      const window = BrowserWindow.getAllWindows()[0]
      const tab = window.webContents
      const { contextIsolation, sandbox, nodeIntegration, devTools } = tab.getLastWebPreferences()
      return {
        userData: app.getPath('userData'), persisted: tab.session.isPersistent(), pipe: process.env.WINFLUX_UI_PIPE,
        contextIsolation, sandbox, nodeIntegration, devTools, visible: window.isVisible(),
        pids: app.getAppMetrics().map(p => p.pid),
      }
    })
    assert.ok(metrics.userData.startsWith(profile + path.sep))
    assert.equal(metrics.persisted, false)
    assert.equal(metrics.pipe, undefined)
    assert.equal(metrics.visible, true)
    assert.ok(metrics.sandbox && metrics.contextIsolation && !metrics.nodeIntegration && !metrics.devTools)
    assert.deepEqual(await page.evaluate(() => [
      window.serein.edge, document.documentElement.dataset.outline, typeof window.require, typeof window.process,
      typeof window.serein.setTray, typeof window.serein.preview, typeof window.simulation,
    ]), ['18', 'custom', 'undefined', 'undefined', 'undefined', 'undefined', 'undefined'])
    assert.deepEqual(last('host.state'), { op: 'host.state', visible: true, pending: false })
    await page.getByText('代理未启动', { exact: true }).first().waitFor()
    await page.screenshot({ path: path.join(report, 'home.png'), omitBackground: true })
    const pathToFile = path.join(profile, 'offline-test.txt')
    fs.writeFileSync(pathToFile, '')
    await page.evaluate(() => {
      // These are not valid requests to the .NET client.
      window.winflux.postMessage({ op: 'host.exit' })
      window.winflux.caption('host.exit')
      window.winflux.postMessage({ op: 'drop', paths: ['forged'] })
      const input = document.createElement('input')
      input.type = 'file'
      input.id = 'fixture-file'
      document.body.appendChild(input)
    })
    await page.locator('#fixture-file').setInputFiles(pathToFile)
    await page.evaluate(() => {
      const input = document.querySelector('#fixture-file')
      window.winflux.postMessageWithAdditionalObjects({ op: 'drop' }, Array.from(input.files))
      input.remove()
    })
    await until(() => last('drop'), 'local file drop')
    assert.deepEqual(log.filter(m => m.op === 'drop'), [{ op: 'drop', paths: [pathToFile] }])
    assert.equal(last('host.exit'), undefined)
    const caption = name => page.getByRole('button', { name, exact: true })
    await caption('关闭窗口').hover()
    const hover = await caption('关闭窗口').evaluate(button => {
      const box = button.getBoundingClientRect()
      const fill = getComputedStyle(button, '::before')
      return { width: box.width, height: box.height, top: parseFloat(fill.top),
        right: parseFloat(fill.right), radius: parseFloat(fill.borderTopRightRadius) }
    })
    assert.ok(hover.width >= 45 && hover.height >= 33 && hover.top >= 4 && hover.right >= 4 && hover.radius >= 10)
    await caption('最大化').click()
    await page.waitForFunction(() => document.documentElement.dataset.outline === 'system')
    await caption('还原').click()
    await page.waitForFunction(() => document.documentElement.dataset.outline === 'custom')
    await caption('最小化').click()
    await until(() => !last('host.state').visible, 'minimize')
    send({ op: 'host.show' })
    await until(() => last('host.state').visible, 'restore')
    const navigate = target => page.locator('[data-page="' + target + '"]').click()
    const button = name => page.getByRole('button', { name, exact: true }).last().click()
    await navigate('设置')
    await button('海洋')
    await button('深色')
    await until(() => last('host.prefs')?.prefs.theme === 'dark', 'preferences')
    assert.deepEqual(last('host.prefs').prefs, { theme: 'dark', palette: 'blue', auto: false })
    await delay(400)
    await page.screenshot({ path: path.join(report, 'settings.png'), omitBackground: true })
    await navigate('代理')
    await button('添加代理')
    await until(() => last('host.state').pending, 'pending editor')
    const atCorner = await caption('关闭窗口').boundingBox()
    assert.equal(atCorner.y, 0)
    assert.equal(atCorner.x + atCorner.width, await page.evaluate(() => innerWidth))
    await caption('关闭窗口').click()
    await until(() => !last('host.state').visible, 'pending hide')
    await delay(200)
    assert.equal(last('host.park'), undefined)
    send({ op: 'host.show' })
    await until(() => last('host.state').visible, 'pending restore')
    await page.getByRole('dialog').waitFor()
    await button('取消')
    await until(() => !last('host.state').pending, 'editor closed')
    await navigate('连接')
    await caption('关闭窗口').click()
    await until(() => last('host.park'), 'clean close')
    assert.equal(last('host.park').session.page, '连接')
    await until(() => fixture.child.exitCode !== null, 'Electron exit')
    assert.equal(fixture.child.exitCode, 0)
    const alive = pid => {
      try { process.kill(pid, 0); return true } catch { return false }
    }
    await until(() => !metrics.pids.some(alive), 'all child processes exit')
    const data = fs.readdirSync(path.join(profile, 'Local/Winflux/Electron'), { recursive: true })
    fs.writeFileSync(path.join(report, 'runtime-data.json'), JSON.stringify(data, null, 2))
    assert.deepEqual(errors, [])
    console.log('PASS first paint, isolation, resize, preferences, pending close, clean exit, process cleanup')
  } catch (error) {
    console.error('ops', log.map(item => item.op))
    throw error
  } finally { await fixture.close() }
}

async function deferredClose() {
  const fixture = await launch({ closeOnPark: false, init: { session: { page: '规则' } } })
  try {
    const page = await fixture.app.firstWindow()
    await page.locator('[data-page="规则"][aria-current="page"]').waitFor({ timeout: 5000 })
    await until(() => fixture.messageLog.some(m => m.op === 'host.ready'), 'ready')
    await page.evaluate(() => window.winflux.state(true, { page: '规则' }))
    await fixture.app.evaluate(({ BrowserWindow }) => BrowserWindow.getAllWindows()[0].close())
    await until(() => fixture.messageLog.findLast(m => m.op === 'host.state')?.visible === false, 'hide')
    await delay(180)
    assert.ok(!fixture.messageLog.some(m => m.op === 'host.park'))
    await page.evaluate(() => window.winflux.state(false, { page: '规则' }))
    await until(() => fixture.messageLog.some(m => m.op === 'host.park'), 'deferred close')
    await delay(200)
    assert.equal(fixture.child.exitCode, null)
    fixture.disconnect()
    await until(() => fixture.child.exitCode !== null, 'disconnected client exit')
    console.log('PASS restored view, deferred close after save, wait for host and exit on disconnect')
  } finally { await fixture.close() }
}

check().then(deferredClose).catch(error => { console.error(error); process.exitCode = 1 })
