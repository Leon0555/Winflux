'use strict'

// Offline test host. This module is deliberately outside the packaged app.
// Only use synthetic data. No service, installed profile or external browser.
const { randomBytes } = require('node:crypto')
const { once } = require('node:events')
const fs = require('node:fs')
const net = require('node:net')
const path = require('node:path')
const { encode, lines } = require('../electron/protocol.cjs')

const base = path.resolve(__dirname, '..')
function isolatedProfile() {
  const parent = path.join(base, '.tmp')
  fs.mkdirSync(parent, { recursive: true })
  return fs.mkdtempSync(path.join(parent, 'test-'))
}

async function launch({
  playwright = require('playwright'), profile, init = {}, onMessage, args = [],
  executablePath = path.join(base, 'dist-installed', 'Winflux.UI.exe'), closeOnPark = true,
} = {}) {
  const remove = !profile
  profile = profile ? path.resolve(profile) : isolatedProfile()
  const pipe = '\\\\.\\pipe\\Winflux.UI.' + randomBytes(16).toString('hex')
  const messageLog = []
  let socket, app, child
  function send(message) {
    if (!socket || socket.destroyed) throw Error('Fixture is not connected')
    socket.write(encode(message))
  }
  const server = net.createServer(client => {
    socket = client
    client.on('error', () => {})
    client.on('data', lines(message => {
      messageLog.push(message.op === 'daily.protect' ? { op: message.op, requestId: message.requestId } : message)
      if (onMessage) onMessage(message, send)
      else if (message.op === 'daily.read') {
        send({ op: 'daily.snapshot', data: {
          revision: '0', state: 'Stopped', phase: 'None', driverCode: null, different: false,
          config: { rules: [], proxies: [] }, history: [], recordsAvailable: true,
        } })
      }
      if (message.op === 'host.park' && closeOnPark) send({ op: 'host.exit' })
    }))
    send({ first: false, prefs: null, session: null, ...init, op: 'host.init' })
  })
  server.maxConnections = 1
  server.listen(pipe)
  await once(server, 'listening')
  const env = Object.fromEntries(Object.entries(process.env)
    .filter(([key]) => !/^(NODE_|ELECTRON_|WINFLUX_|CHROME_LOG_FILE$|LOCALAPPDATA$|APPDATA$)/i.test(key)))
  env.LOCALAPPDATA = path.join(profile, 'Local')
  env.APPDATA = path.join(profile, 'Roaming')
  env.WINFLUX_UI_PIPE = pipe
  for (const dir of [env.LOCALAPPDATA, env.APPDATA]) fs.mkdirSync(dir, { recursive: true })
  const close = async () => {
    try {
      if (child && child.exitCode === null && child.signalCode === null) {
        const exited = once(child, 'exit')
        if (socket && !socket.destroyed) send({ op: 'host.exit' })
        else await app.close().catch(() => {})
        const fallback = setTimeout(() => { if (child.exitCode === null) child.kill() }, 5000)
        try { await exited } finally { clearTimeout(fallback) }
      }
    } finally {
      socket?.destroy()
      server.close()
      for (const role of ['migration-', 'session-']) {
        const copy = path.join(env.LOCALAPPDATA, 'Winflux', 'Electron', role + pipe.slice(-32))
        fs.rmSync(copy, { recursive: true, force: true, maxRetries: 4, retryDelay: 100 })
      }
      if (remove) fs.rmSync(profile, { recursive: true, force: true, maxRetries: 4, retryDelay: 100 })
    }
  }
  try {
    app = await playwright._electron.launch({
      executablePath, args: ['--user-data-dir=' + path.join(profile, 'Browser'), ...args],
      cwd: path.dirname(executablePath), env, timeout: 35000,
    })
    child = app.process()
    return { app, child, profile, send, messageLog, close, disconnect: () => socket?.destroy() }
  } catch (error) {
    await close()
    throw error
  }
}

module.exports = { launch, isolatedProfile }
