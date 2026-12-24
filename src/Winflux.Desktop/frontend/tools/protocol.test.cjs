'use strict'

const { test } = require('node:test')
const assert = require('node:assert/strict')
const { PIPE, MAX_FRAME, initial, preferences, viewState, request, encode, lines } = require('../electron/protocol.cjs')

test('only accepts local per-instance pipe names and explicit first frames', () => {
  const prefix = '\\\\.\\pipe\\Winflux.UI.'
  const id = 'abcdef01'.repeat(4)
  assert.ok(PIPE.test(prefix + id))
  for (const name of ['other', prefix + id + '0', prefix + id.toUpperCase(), prefix + '../' + id, '\\\\server\\pipe\\Winflux.UI.' + id])
    assert.ok(!PIPE.test(name))
  const frame = { op: 'host.init', first: true, session: null, prefs: null }
  assert.deepEqual(initial(frame), { first: true, session: null, prefs: null })
  for (const fields of [{ op: 'host.exit' }, { first: 'true' }, { prefs: {} }])
    assert.throws(() => initial({ ...frame, ...fields }))
})

test('UTF-8 line framing handles split code points, multiple messages and oversized data', () => {
  const values = [{ op: 'daily.snapshot', title: '应用 → 线路' }, { op: 'host.exit' }]
  const bytes = Buffer.from(values.map(encode).join(''))
  for (let split = 0; split <= bytes.length; split++) {
    const received = []
    const consume = lines(message => received.push(message))
    consume(bytes.subarray(0, split))
    consume(bytes.subarray(split))
    assert.deepEqual(received, values)
  }
  const read = lines(() => assert.fail())
  read(Buffer.alloc(MAX_FRAME, 32))
  assert.throws(() => read(Buffer.from(' ')))
  assert.throws(() => encode({ op: 'daily.save', x: '中'.repeat(MAX_FRAME / 3) }))
  for (const data of [Buffer.from([0xff, 10]), Buffer.from('[]\n'), Buffer.from('{"op":2}\n'), Buffer.from('\n')])
    assert.throws(() => lines(() => assert.fail())(data))
})

test('only known product commands can cross the bridge', () => {
  for (const op of ['host.init', 'host.park', 'host.exit', 'host.prefs', 'drop', 'serein:style', 'openURL', 'daily.fake', '__proto__'])
    assert.equal(request({ op }), null)
  for (const op of ['release.open', 'github', 'catalog', 'browse'])
    assert.deepEqual(request({ op, target: 'other' }), { op })
  assert.deepEqual(request({ op: 'daily.read', ruleId: 'id' }), { op: 'daily.read', ruleId: 'id' })
  assert.equal(request({ op: 'restore', paths: Array(513).fill('abc') }), null)
  const save = { op: 'daily.save', requestId: 'id', config: {}, revision: '0', confirmed: true }
  assert.deepEqual(request({ ...save, login: {} }), save)
  assert.equal(request({ ...save, requestId: null }), null)
})

test('tray and preferences contain only known fields and bounded view data', () => {
  const prefs = { theme: 'system', palette: 'blue', auto: false }
  assert.deepEqual(preferences({ ...prefs, ignored: true }), prefs)
  assert.equal(preferences({ ...prefs, auto: 'true' }), null)
  const view = {
    page: '连接', manualRail: null, filter: { path: 'file', ruleId: 'id' },
    onlyThisRun: true, ruleQuery: 'search', collapsed: ['one'],
  }
  assert.deepEqual(viewState({ ...view, config: {}, login: {}, history: [] }), view)
  assert.equal(viewState({ ...view, ruleQuery: 'a'.repeat(128 * 1024) }), null)
  assert.equal(viewState({ ...view, page: 'unknown' }), null)
})
