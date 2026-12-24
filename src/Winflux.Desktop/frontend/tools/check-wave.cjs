'use strict'

const assert = require('node:assert/strict')
const { setTimeout: delay } = require('node:timers/promises')
const { launch } = require('./fixture.cjs')

// Inspect the actual composited pixels. The broken and clear states have identical DOM and styles.
async function sharpness(app, page) {
  await page.getByRole('button', { name: '停止代理', exact: true }).waitFor()
  await delay(500)
  const graphic = page.locator('.hero .graphic')
  const moving = await graphic.evaluate(el => el.getAnimations({ subtree: true }).some(
    animation => animation.playState === 'running' && animation.currentTime > 0 &&
      animation.effect.getTiming().iterations === Infinity))
  assert.ok(moving, 'the live wave must still move')
  const bounds = await graphic.boundingBox()
  return app.evaluate(async ({ BrowserWindow }, rect) => {
    const window = BrowserWindow.getAllWindows()[0]
    const frame = await window.webContents.capturePage()
    const bitmap = frame.toBitmap()
    const { width } = frame.getSize()
    const scale = width / window.getContentBounds().width
    // On the light sunset theme, red minus blue isolates the waves from the neutral card.
    // Normalize vertical edge energy so drifting and overlapping paths need no pixel snapshots.
    let edges = 0, ink = 0
    for (let x = Math.ceil((rect.x + rect.width * .2) * scale); x < (rect.x + rect.width * .8) * scale; x++) {
      let previous = 0
      for (let y = Math.ceil((rect.y + rect.height * .2) * scale); y < (rect.y + rect.height * .8) * scale; y++) {
        const i = 4 * (width * y + x)
        const value = Math.max(0, bitmap[i + 2] - bitmap[i] - 6)
        edges += (value - previous) ** 2
        ink += value ** 2
        previous = value
      }
    }
    return edges / ink
  }, bounds)
}

async function main() {
  const config = {
    proxies: [{ id: 'a', name: '办公代理', protocol: 'SOCKS5', address: '192.0.2.10', port: '1080' }],
    rules: [{ id: 'r1', app: 'C:\\Example\\App.exe', name: 'App', route: 'a', enabled: true }],
  }
  let view = { state: 'Stopped', phase: 'None', revision: '5', config, history: [], recordsAvailable: true, different: false }
  const { app, close } = await launch({
    args: ['--force-device-scale-factor=1'],
    init: { prefs: { theme: 'light', palette: 'ember', auto: false } },
    onMessage(message, send) {
      if (message.op === 'daily.read') send({ op: 'daily.snapshot', data: view })
      if (!['daily.start', 'daily.stop'].includes(message.op)) return
      const start = message.op === 'daily.start'
      view = { ...view, state: start ? 'Running' : 'Stopped', phase: start ? 'Confirmed' : 'None',
        runId: start ? 'run' : null, publication: start ? 'pub' : null, activeRevision: start ? '5' : null }
      send({ op: 'daily.result', requestId: message.requestId, status: start ? 'started' : 'stopped', view })
    },
  })
  try {
    const page = await app.firstWindow({ timeout: 10000 })
    page.setDefaultTimeout(5000)
    await page.emulateMedia({ reducedMotion: 'no-preference' })
    const button = name => page.getByRole('button', { name, exact: true })
    async function start() {
      await button('启动代理').waitFor()
      await delay(400) // Let the stopped artwork settle before resuming the same layers.
      await button('启动代理').click()
      return sharpness(app, page)
    }
    const first = await start()
    await button('规则').click()
    await button('概览').click()
    const remounted = await sharpness(app, page)
    await button('停止代理').click()
    const restarted = await start()
    console.log('Overview wave sharpness', { first, remounted, restarted })
    assert.ok(remounted > .35, 'reference wave missing or blurry')
    assert.ok(first > .65 * remounted, 'blurry wave on first start')
    assert.ok(restarted > .65 * remounted, 'blurry wave after restart')
  } finally {
    await close()
  }
}

main().catch(error => { console.error(error); process.exitCode = 1 })
