import assert from 'node:assert/strict'
import { test } from 'node:test'
import { runCli } from '../../plugin/server/lib/cli.mjs'
import { normalizeApiUrl } from '../../plugin/server/lib/config.mjs'
import { capture, newKey, pairingRoutes, startFakeAzoa, testContext } from './support.mjs'

test('login: pending, slow_down, approved stores the key and prints neither key nor verifier', async () => {
  const key = newKey()
  const fake = await startFakeAzoa()
  Object.assign(fake.routes, pairingRoutes(() => fake.url, { key }))
  const { context, dir, sleeps, cleanup } = testContext()
  const stdout = capture()
  const stderr = capture()
  try {
    const code = await runCli(['login', '--api-url', fake.url], { context, stdout, stderr })

    assert.equal(code, 0, stderr.text)
    assert.equal(context.store.loadSession().key, key, 'the key lands in the store')
    assert.equal(context.store.loadSession().apiUrl, fake.url)
    assert.match(stdout.text, /Type this code there: ABCD2345/)
    assert.match(stdout.text, /Signed in as Rana Example\. Key expires 2026-12-16\./)
    assert.deepEqual(sleeps, [0, 5000], 'slow_down adds five seconds to the poll interval')

    const verifier = fake.requests.find((request) => request.path.endsWith('/token')).body.codeVerifier
    assert.equal(verifier.length, 43)
    for (const output of [stdout.text, stderr.text]) {
      assert.ok(!output.includes(key) && !output.includes(verifier), 'nothing printed contains the key or the verifier')
    }
  } finally {
    await fake.close()
    cleanup()
  }
})

test('login: an expired code ends the sign-in without storing anything', async () => {
  const fake = await startFakeAzoa({
    'POST /api/devkit/pairings': () => ({ status: 200, json: { isError: false, result: { pairingId: 'p', userCode: 'ABCD2345', verificationUrl: 'x', intervalSeconds: 0, expiresInSeconds: 600 } } }),
    'POST /api/devkit/pairings/p/token': () => ({ status: 410, json: { isError: true, message: 'expired', code: 'expired_token' } }),
  })
  const { context, cleanup } = testContext()
  const stderr = capture()
  try {
    assert.equal(await runCli(['login', '--api-url', fake.url], { context, stdout: capture(), stderr }), 1)
    assert.match(stderr.text, /expired/)
    assert.equal(context.store.loadSession(), null)
  } finally {
    await fake.close()
    cleanup()
  }
})

test('login --paste refuses when stdin is not a terminal', async () => {
  const { context, cleanup } = testContext()
  const stderr = capture()
  try {
    assert.equal(await runCli(['login', '--paste'], { context, stdin: { isTTY: false }, stdout: capture(), stderr }), 1)
    assert.match(stderr.text, /interactive terminal/)
    assert.equal(context.store.loadSession(), null)
  } finally {
    cleanup()
  }
})

test('logout deletes the stored key whether or not the server call works', async () => {
  const key = newKey()
  const cases = [
    { label: 'server revokes', route: () => ({ status: 200, json: { isError: false, result: true } }), expected: /Signed out/ },
    { label: 'server fails', route: () => ({ status: 500, json: { isError: true, message: 'boom' } }), expected: /could not confirm/ },
  ]
  for (const { label, route, expected } of cases) {
    const fake = await startFakeAzoa({ 'DELETE /api/devkit/session': route })
    const { context, cleanup } = testContext()
    const stdout = capture()
    try {
      context.store.saveSession({ apiUrl: fake.url, key })
      assert.equal(await runCli(['logout'], { context, stdout, stderr: capture() }), 0, label)
      assert.match(stdout.text, expected, label)
      assert.equal(context.store.loadSession(), null, `${label}: key is gone`)
      assert.equal(fake.requests[0].headers['x-api-key'], key, `${label}: the key revoked itself`)
    } finally {
      await fake.close()
      cleanup()
    }
  }
})

test('logout removes the key even when the server is unreachable', async () => {
  const fake = await startFakeAzoa()
  const deadUrl = fake.url
  await fake.close()
  const { context, cleanup } = testContext()
  try {
    context.store.saveSession({ apiUrl: deadUrl, key: newKey() })
    assert.equal(await runCli(['logout'], { context, stdout: capture(), stderr: capture() }), 0)
    assert.equal(context.store.loadSession(), null)
  } finally {
    cleanup()
  }
})

test('API URL must be https except loopback', () => {
  for (const refused of ['http://azoa.example.com', 'ftp://localhost', 'not a url']) assert.throws(() => normalizeApiUrl(refused), undefined, refused)
  for (const accepted of ['https://azoa.example.com/path', 'http://localhost:5000', 'http://127.0.0.1:8080']) assert.doesNotThrow(() => normalizeApiUrl(accepted), accepted)
  assert.equal(normalizeApiUrl('https://azoa.example.com/api/x'), 'https://azoa.example.com')
})
