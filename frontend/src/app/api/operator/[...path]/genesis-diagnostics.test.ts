import { beforeEach, expect, it, vi } from 'vitest'
import { NextRequest } from 'next/server'
import { POST } from './route'
const bridge = vi.hoisted(() => ({ upstream: vi.fn() }))
vi.mock('next/headers', () => ({ cookies: async () => ({ get: () => ({ value: 'operator-cookie' }) }) }))
vi.mock('@/lib/operator-bff', async importOriginal => ({ ...(await importOriginal<typeof import('@/lib/operator-bff')>()),
  operatorUpstreamFetch: bridge.upstream, requireSameOriginMutation: () => null }))
const id = '95435590fff19b494fc267ebbf83aba4e0d320a29de9a4c28199b1e8d07a4a92'
const refusal = (message: string, status = 400) => new Response(JSON.stringify({ isError: true, message, result: null }),
  { status, headers: { 'Content-Type': 'application/json' } })
const send = (path: string[], body: unknown) => POST(new NextRequest('https://console.example/api/operator/' + path.join('/'),
  { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) }), { params: Promise.resolve({ path }) })
beforeEach(() => vi.resetAllMocks())

it('forwards a trimmed, bounded upstream refusal on genesis creation routes', async () => {
  bridge.upstream.mockResolvedValueOnce(refusal('  The quote expired or current authority changed before acceptance.' + 'x'.repeat(400)))
  const response = await send(['platform-token', 'creation', id, 'accept-quote'], { version: 1, quoteId: 'b'.repeat(64) })
  expect(response.status).toBe(400)
  const { message } = await response.json()
  expect(message).toMatch(/^The quote expired/)
  expect(message).toHaveLength(300)
})

it('keeps every non-genesis route on the generic sentence', async () => {
  bridge.upstream.mockResolvedValueOnce(refusal('internal detail that must not leak'))
  const response = await send(['session', 'revoke'], {})
  expect(response.status).toBe(400)
  expect(await response.json()).toEqual({ message: 'Check the information and try again.' })
})

it('forwards the stable authorize-and-accept refusal code and no unknown code', async () => {
  const coded = (code: string) => new Response(JSON.stringify({ isError: true, code, message: 'Sign in again, then retry.', result: null }),
    { status: 400, headers: { 'Content-Type': 'application/json' } })
  const body = { version: 1, requestId: '11111111-1111-4111-8111-111111111111', maxNetworkFeeBaseUnits: '1', maxMinimumBalanceBaseUnits: '1', expectedPayerAddress: 'r' }
  const path = ['platform-token', 'creation', id, 'authorize-and-accept']
  bridge.upstream.mockResolvedValueOnce(coded('STALE_OPERATOR_SESSION')).mockResolvedValueOnce(coded('SOMETHING_ELSE'))
  expect(await (await send(path, body)).json()).toEqual({ code: 'STALE_OPERATOR_SESSION', message: 'Sign in again, then retry.' })
  expect(await (await send(path, body)).json()).toEqual({ message: 'Sign in again, then retry.' })
})
