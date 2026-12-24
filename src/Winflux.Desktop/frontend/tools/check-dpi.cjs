'use strict'

const assert = require('node:assert/strict')
const path = require('node:path')
const fs = require('node:fs')
const { launch } = require('./fixture.cjs')
const { setTimeout: delay } = require('node:timers/promises')

async function check(scale) {
  const fixture = await launch({ args: ['--force-device-scale-factor=' + scale] })
  try {
    const { app } = fixture
    const page = await app.firstWindow({ timeout: 10000 })
    await page.locator('html[data-ready=true]').waitFor({ timeout: 8000 })
    await delay(300)
    const chrome = await page.evaluate(() => ({
      scale: devicePixelRatio, overlay: navigator.windowControlsOverlay?.visible,
      drag: getComputedStyle(document.querySelector('.dragArea')).webkitAppRegion,
    }))
    assert.equal(chrome.scale, scale)
    assert.ok(!chrome.overlay, 'native hover would paint over the rounded corner')
    assert.equal(chrome.drag, 'drag')
    const close = page.getByRole('button', { name: '关闭窗口', exact: true })
    const corner = () => app.evaluate(async ({ BrowserWindow }) => {
      const image = await BrowserWindow.getAllWindows()[0].webContents.capturePage()
      const bitmap = image.toBitmap()
      const { width } = image.getSize()
      const edge = []
      let red = 0
      for (let y = 0; y < 54; y++) for (let x = 1; x <= 70; x++) {
        const i = 4 * (width * (y + 1) - x)
        if (x <= 4 || y < 4) edge.push(bitmap.readUInt32LE(i))
        if (bitmap[i + 2] > 160 && bitmap[i + 1] < 70 && bitmap[i] < 85) red++
      }
      return { edge, red }
    })
    await page.mouse.move(260, 80)
    await delay(160)
    const idle = await corner()
    await close.hover()
    await delay(160)
    const hover = await corner()
    assert.ok(idle.red === 0 && hover.red > 500, 'missing close highlight')
    assert.deepEqual(hover.edge, idle.edge, 'close highlight touched the outer edge')
    await page.mouse.move(260, 80)
    const result = await app.evaluate(async ({ BrowserWindow, BaseWindow, screen }) => {
      const window = BrowserWindow.getAllWindows()[0]
      const area = screen.getPrimaryDisplay().workArea
      const width = Math.min(area.width, 1040), height = Math.min(area.height, 700)
      const x = area.x + Math.round((area.width - width) / 2)
      const y = area.y + Math.round((area.height - height) / 2)
      const sleep = ms => new Promise(resolve => setTimeout(resolve, ms))
      const frames = []
      for (const [dx, dy] of [[-1, 0], [1, 0], [0, -1], [0, 1], [-1, -1], [-1, 1], [1, -1], [1, 1]]) {
        for (const n of [0, 21, 49, 75, 96, 75, 49, 21, 0]) {
          window.setBounds({
            x: x + (dx === -1 ? n : 0), y: y + (dy === -1 ? n : 0),
            width: width - Math.abs(dx) * n, height: height - Math.abs(dy) * n,
          })
          await sleep(24)
          const image = await window.webContents.capturePage()
          const { width: a, height: b } = image.getSize()
          const rgba = image.toBitmap()
          const alpha = (i, j) => rgba[4 * (i + a * j) + 3]
          const corners = [alpha(0, 0), alpha(a - 1, 0), alpha(0, b - 1), alpha(a - 1, b - 1), alpha(45, 45)]
          const pane = BaseWindow.getAllWindows().find(w => w !== window)
          const c = window.getContentBounds(), p = pane?.getBounds()
          const aligned = pane?.isVisible() && Math.max(Math.abs(c.x - p.x - 60), Math.abs(c.y - p.y - 60),
            Math.abs(c.width + 120 - p.width), Math.abs(c.height + 120 - p.height)) <= 1
          frames.push({ dx, dy, n, corners, aligned })
        }
      }
      return { frames }
    })
    const failed = result.frames.filter(frame => !frame.aligned || frame.corners.join() !== '0,0,0,0,255')
    const out = path.join(__dirname, '../.tmp/results')
    fs.mkdirSync(out, { recursive: true })
    fs.writeFileSync(path.join(out, 'dpi-' + scale + '.json'), JSON.stringify({ chrome, ...result }, null, 2))
    console.log('scale', scale, 'samples', result.frames.length, 'failed', failed.length, failed.slice(0, 3))
    assert.equal(failed.length, 0)
  } finally { await fixture.close() }
}
check(1.25).then(() => check(1.5)).catch(error => { console.error(error); process.exitCode = 1 })
