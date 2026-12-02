import { createHash, randomBytes } from 'node:crypto'
import fs from 'node:fs'
import http from 'node:http'
import os from 'node:os'
import path from 'node:path'
import { createContext } from '../../plugin/server/lib/context.mjs'

export const ENVELOPE = (result) => ({ isError: false, message: 'Success', result })
export const FAILURE = (message, code) => ({ isError: true, message, code })
export const newKey = () => `azoa_${randomBytes(32).toString('hex')}`
export const UUID_A = '11111111-1111-4111-8111-111111111111'
export const UUID_B = '22222222-2222-4222-8222-222222222222'

/** In-process stand-in for the AZOA API: the process edge. Routes are "METHOD /path" -> (request) => { status, json }. */
export async function startFakeAzoa(routes = {}) {
  const requests = []
  const server = http.createServer((req, res) => {
    const chunks = []
    req.on('data', (chunk) => chunks.push(chunk))
    req.on('end', () => {
      const url = new URL(req.url, 'http://fake')
      const text = Buffer.concat(chunks).toString('utf8')
      const record = { method: req.method, path: url.pathname, query: url.searchParams, headers: req.headers, body: text ? JSON.parse(text) : undefined }
      requests.push(record)
      const handler = routes[`${req.method} ${url.pathname}`] ?? (() => ({ status: 404, json: FAILURE('not found') }))
      const { status, json, headers } = handler(record)
      res.on('error', () => {})
      res.writeHead(status, { 'content-type': 'application/json', ...headers })
      res.end(json === undefined ? '' : JSON.stringify(json))
    })
  })
  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve))
  const url = `http://127.0.0.1:${server.address().port}`
  return {
    url,
    requests,
    routes,
    close: () => new Promise((resolve) => { server.closeAllConnections(); server.close(resolve) }),
  }
}

/** A fake that runs the real pairing protocol: S256 check, pending, slow_down, then the key. */
export function pairingRoutes(base, { key, script = ['pending', 'slow_down', 'approved'] }) {
  let challenge
  let poll = 0
  return {
    'POST /api/devkit/pairings': (request) => {
      challenge = request.body.codeChallenge
      return { status: 200, json: ENVELOPE({ pairingId: 'pairing-1', userCode: 'ABCD2345', verificationUrl: `${base()}/devkit-pair`, intervalSeconds: 0, expiresInSeconds: 600 }) }
    },
    'POST /api/devkit/pairings/pairing-1/token': (request) => {
      const step = script[Math.min(poll++, script.length - 1)]
      if (step === 'pending') return { status: 400, json: FAILURE('Waiting for approval.', 'authorization_pending') }
      if (step === 'slow_down') return { status: 429, json: FAILURE('Slow down.', 'slow_down') }
      const proves = createHash('sha256').update(request.body.codeVerifier).digest('base64url') === challenge
      if (!proves) return { status: 400, json: FAILURE('invalid grant', 'invalid_grant') }
      return { status: 200, json: ENVELOPE({ key, keyId: UUID_A, scopes: 'dapp:develop,action:execute', expiresAt: '2026-12-16T00:00:00Z' }) }
    },
    'GET /api/devkit/whoami': (request) => request.headers['x-api-key'] === key
      ? { status: 200, json: ENVELOPE({ memberId: UUID_B, displayName: 'Rana Example', keyName: 'AZOA DevKit (Coding harness)', scopes: ['dapp:develop', 'action:execute'], expiresAt: '2026-12-16T00:00:00Z', isTestEnvironment: true }) }
      : { status: 401, json: undefined },
  }
}

/** Fresh config dir plus a context whose sleep is recorded instead of waited on. */
export function testContext(overrides = {}) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'azoa-devkit-test-'))
  const sleeps = []
  const env = { AZOA_DEVKIT_HOME: dir, ...overrides.env }
  const context = createContext(env, { sleep: async (milliseconds) => { sleeps.push(milliseconds) }, ...overrides.context })
  return { dir, sleeps, context, cleanup: () => fs.rmSync(dir, { recursive: true, force: true }) }
}

/** A capture stream for CLI output. */
export function capture() {
  let text = ''
  return { write: (chunk) => { text += chunk }, get text() { return text } }
}
