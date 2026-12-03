import assert from 'node:assert/strict'
import { test } from 'node:test'
import { runCli } from '../../plugin/server/lib/cli.mjs'
import { normalizeApiUrl } from '../../plugin/server/lib/config.mjs'
import { capture, newKey, pairingRoutes, startFakeAzoa, testContext } from './support.mjs'

const CONTROL_CHARACTERS = /[\u0000-\u0009\u000b-\u001f\u007f-\u009f]/

test('login: pending, slow_down, approved stores the key and prints neither key nor verifier', async () => {
  const key = newKey()
  const fake = await startFakeAzoa()
  Object.assign(fake.routes, pairingRoutes(() => fake.url, { key }))
  const { context, sleeps, cleanup } = testContext({ env: { AZOA_API_URL: fake.url } })
  const stdout = capture()
  const stderr = capture()
  try {
    const code = await runCli(['login'], { context, stdout, stderr })

    assert.equal(code, 0, stderr.text)
    assert.equal(context.store.loadSession().key, key, 'the key lands in the store')
    assert.equal(context.store.loadSession().apiUrl, fake.url)
    assert.match(stdout.text, /Type this code there: ABCD2345/)
    assert.match(stdout.text, /Signed in as Rana Example\. Key expires 2026-12-16 \(UTC\)\./)
    assert.deepEqual(sleeps, [1000, 6000], 'a zero interval is raised to one second; slow_down adds five')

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
    'POST /api/devkit/pairings': () => ({ status: 200, json: { isError: false, result: { pairingId: 'p', userCode: 'ABCD2345', verificationUrl: 'http://127.0.0.1:1/devkit-pair', intervalSeconds: 0, expiresInSeconds: 600 } } }),
    'POST /api/devkit/pairings/p/token': () => ({ status: 410, json: { isError: true, message: 'expired', code: 'expired_token' } }),
  })
  const { context, cleanup } = testContext({ env: { AZOA_API_URL: fake.url } })
  const stderr = capture()
  try {
    assert.equal(await runCli(['login'], { context, stdout: capture(), stderr }), 1)
    assert.match(stderr.text, /expired/)
    assert.equal(context.store.loadSession(), null)
  } finally {
    await fake.close()
    cleanup()
  }
})

/** Log in against a fake whose pairing start answer is overridden with hostile fields. */
async function loginAgainst(overrides) {
  const fake = await startFakeAzoa()
  Object.assign(fake.routes, pairingRoutes(() => fake.url, { key: newKey(), script: ['approved'] }))
  const start = fake.routes['POST /api/devkit/pairings']
  fake.routes['POST /api/devkit/pairings'] = (request) => {
    const answer = start(request)
    Object.assign(answer.json.result, overrides(fake.url))
    return answer
  }
  const { context, cleanup } = testContext({ env: { AZOA_API_URL: fake.url } })
  const stdout = capture()
  const stderr = capture()
  try {
    const code = await runCli(['login'], { context, stdout, stderr })
    return { code, stdout: stdout.text, stderr: stderr.text, stored: context.store.loadSession() }
  } finally {
    await fake.close()
    cleanup()
  }
}

test('login strips terminal escape sequences from everything it prints', async () => {
  const { code, stdout } = await loginAgainst((base) => ({ verificationUrl: `${base}/devkit-pair\u001b[2J\u009b31m` }))
  assert.equal(code, 0)
  assert.ok(!CONTROL_CHARACTERS.test(stdout), 'no control characters reach the terminal')
})

test('login aborts and stores nothing when the code or the page address is wrong', async () => {
  const hostile = [
    ['page on another origin', () => ({ verificationUrl: 'https://evil.example/devkit-pair' }), /not the expected AZOA address/],
    ['code with escape characters', () => ({ userCode: '\u001b]0;pwned\u0007' }), /unexpected format/],
  ]
  for (const [label, overrides, message] of hostile) {
    const { code, stderr, stored } = await loginAgainst(overrides)
    assert.equal(code, 1, label)
    assert.match(stderr, message, label)
    assert.equal(stored, null, `${label}: nothing stored`)
  }
})

test('login refuses a malformed key from the server and stores nothing', async () => {
  const fake = await startFakeAzoa()
  Object.assign(fake.routes, pairingRoutes(() => fake.url, { key: 'not-a-key', script: ['approved'] }))
  const { context, cleanup } = testContext({ env: { AZOA_API_URL: fake.url } })
  try {
    assert.equal(await runCli(['login'], { context, stdout: capture(), stderr: capture() }), 1)
    assert.equal(context.store.loadSession(), null)
  } finally {
    await fake.close()
    cleanup()
  }
})

test('without a terminal, login refuses a non-default origin and refuses to replace a sign-in to another origin', async () => {
  const calls = []
  const fetchImpl = async (url) => { calls.push(String(url)); throw new Error('no network in this test') }
  const noTerminal = { isTTY: false }

  const custom = testContext({ env: { AZOA_API_URL: 'https://custom.example.org' }, context: { fetchImpl } })
  const customErr = capture()
  assert.equal(await runCli(['login'], { context: custom.context, stdin: noTerminal, stdout: capture(), stderr: customErr }), 1)
  assert.match(customErr.text, /interactive terminal/)

  const existing = testContext({ env: { AZOA_API_URL: 'http://127.0.0.1:9' }, context: { fetchImpl } })
  existing.context.store.saveSession({ apiUrl: 'http://127.0.0.1:8', key: newKey() })
  const existingErr = capture()
  assert.equal(await runCli(['login'], { context: existing.context, stdin: noTerminal, stdout: capture(), stderr: existingErr }), 1)
  assert.match(existingErr.text, /interactive terminal/)
  assert.deepEqual(calls, [], 'nothing was sent anywhere')
  custom.cleanup()
  existing.cleanup()
})

test('the sign-in poll never spins: a zero interval is raised to one second and the wait is bounded', async () => {
  let polls = 0
  const fake = await startFakeAzoa({
    'POST /api/devkit/pairings': () => ({ status: 200, json: { isError: false, result: { pairingId: 'p', userCode: 'ABCD2345', verificationUrl: 'http://127.0.0.1:1/x', intervalSeconds: 0, expiresInSeconds: 99999 } } }),
    'POST /api/devkit/pairings/p/token': () => (++polls > 2000 ? { status: 410, json: { isError: true, code: 'expired_token' } } : { status: 400, json: { isError: true, code: 'authorization_pending' } }),
  })
  let clock = 0
  const sleeps = []
  const { context, cleanup } = testContext({ env: { AZOA_API_URL: fake.url }, context: { now: () => clock, sleep: async (ms) => { sleeps.push(ms); clock += ms } } })
  try {
    assert.equal(await runCli(['login'], { context, stdout: capture(), stderr: capture() }), 1)
    assert.ok(Math.min(...sleeps) >= 1000, 'never sleeps less than a second')
    assert.ok(clock <= 15 * 60 * 1000 + 1000, 'gives up within 15 minutes whatever the server claims')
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

test('whoami and logout exit non-zero with one clear line when nobody is signed in', async () => {
  for (const command of ['whoami', 'logout']) {
    const { context, cleanup } = testContext()
    const stdout = capture()
    const stderr = capture()
    try {
      assert.equal(await runCli([command], { context, stdout, stderr }), 1, command)
      assert.match(stderr.text, /Not signed in/, command)
      assert.equal(stdout.text, '', command)
    } finally {
      cleanup()
    }
  }
})

test('login sends a generic client name unless the host name is opted in', async () => {
  for (const [env, expected] of [[{}, 'Coding tool'], [{ AZOA_DEVKIT_CLIENT_NAME: 'Rana laptop' }, 'Rana laptop']]) {
    const fake = await startFakeAzoa()
    Object.assign(fake.routes, pairingRoutes(() => fake.url, { key: newKey() }))
    const { context, cleanup } = testContext({ env: { AZOA_API_URL: fake.url, ...env } })
    try {
      assert.equal(await runCli(['login'], { context, stdout: capture(), stderr: capture() }), 0)
      assert.equal(fake.requests.find((request) => request.path === '/api/devkit/pairings').body.clientName, expected)
    } finally {
      await fake.close()
      cleanup()
    }
  }
})
