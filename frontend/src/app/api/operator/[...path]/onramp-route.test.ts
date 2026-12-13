import { beforeEach, expect, it, vi } from 'vitest'
import { NextRequest, NextResponse } from 'next/server'
import { GET, POST } from './route'

const bridge = vi.hoisted(() => ({ upstream: vi.fn(), sanitize: vi.fn() }))
vi.mock('next/headers', () => ({ cookies: async () => ({ get: () => ({ value: 'operator-cookie' }) }) }))
vi.mock('@/lib/operator-bff', () => ({ OPERATOR_COOKIE_NAME: 'operator', operatorUpstreamFetch: bridge.upstream,
  requireSameOriginMutation: () => null, readSmallJson: (request: Request) => request.json(), sanitizedOperatorResponse: bridge.sanitize,
  isPlatformGenesisPath: () => false }))

const post = (path: string[], body: unknown) => POST(new NextRequest('https://console.example/api/operator/' + path.join('/'),
  { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) }), { params: Promise.resolve({ path }) })
const get = (path: string[], query = '') => GET(new NextRequest(`https://console.example/api/operator/${path.join('/')}${query}`), { params: Promise.resolve({ path }) })
const price = { chainType: 'Algorand', assetId: '123', currencyCode: 'USD', unitsPerMinorUnit: '100', source: 'treasury memo', expectedCurrentVersion: 2 }

beforeEach(() => { vi.resetAllMocks(); bridge.upstream.mockResolvedValue(new Response('{}')); bridge.sanitize.mockResolvedValue(NextResponse.json({ result: {} })) })

it('sets only the on-ramp partition, as exact base units, on the platform-token admin route, forwarding refusals verbatim', async () => {
  expect((await post(['onramp', 'partitions'], { partitions: { 'on-ramp': '10000000000000' }, tenant: 'forged' })).status).toBe(400)
  expect(bridge.upstream).not.toHaveBeenCalled()
  expect((await post(['onramp', 'partitions'], { partitions: { 'on-ramp': '10000000000000' } })).status).toBe(200)
  expect(bridge.upstream).toHaveBeenCalledWith('/api/admin/platform-token/partitions', 'operator-cookie',
    { method: 'POST', body: { partitions: { 'on-ramp': '10000000000000' } } })
  expect(bridge.sanitize).toHaveBeenCalledWith(expect.anything(), { bare: false, forwardClientErrorMessage: true })
})

it.each([
  ['another partition name', { partitions: { 'other': '1' } }],
  ['two partitions', { partitions: { 'on-ramp': '1', other: '2' } }],
  ['a fractional budget', { partitions: { 'on-ramp': '1.5' } }],
  ['a number instead of a string', { partitions: { 'on-ramp': 5 } }],
  ['a leading zero', { partitions: { 'on-ramp': '007' } }],
])('refuses a partition body with %s without egress', async (_name, body) => {
  expect((await post(['onramp', 'partitions'], body)).status).toBe(400)
  expect(bridge.upstream).not.toHaveBeenCalled()
})

it('registers a node price with the exact rate string and expected version, dropping unknown fields', async () => {
  expect((await post(['onramp', 'price-schedule'], price)).status).toBe(200)
  expect(bridge.upstream).toHaveBeenCalledWith('/api/operator/fiat/price-schedule', 'operator-cookie', { method: 'POST', body: price })
})

it.each([
  ['a numeric rate', { ...price, unitsPerMinorUnit: 100 }],
  ['an exponent rate', { ...price, unitsPerMinorUnit: '1e2' }],
  ['a zero rate', { ...price, unitsPerMinorUnit: '0.000' }],
  ['a non-USD currency', { ...price, currencyCode: 'EUR' }],
  ['a path-traversing asset', { ...price, assetId: '../x' }],
  ['a caller-chosen version', { ...price, version: 9 }],
  ['no source', { ...price, source: ' ' }],
])('refuses a price body with %s without egress', async (_name, body) => {
  expect((await post(['onramp', 'price-schedule'], body)).status).toBe(400)
  expect(bridge.upstream).not.toHaveBeenCalled()
})

it('reads partitions, the current price, history and readiness from the exact upstream routes, and nothing else', async () => {
  const reads: Array<[string[], string, string]> = [
    [['onramp', 'partitions'], '', '/api/admin/platform-token/partitions'],
    [['onramp', 'checkout-capabilities'], '', '/api/operator/fiat/checkout-capabilities'],
    [['onramp', 'price-schedule', 'Algorand', '123'], '', '/api/operator/fiat/price-schedule/Algorand/123'],
    [['onramp', 'price-schedule', 'Algorand', '123', 'versions'], '?limit=20', '/api/operator/fiat/price-schedule/Algorand/123/versions?limit=20'],
  ]
  for (const [path, query, upstream] of reads) {
    bridge.upstream.mockClear()
    expect((await get(path, query)).status).toBe(200)
    expect(bridge.upstream.mock.calls[0][0]).toBe(upstream)
  }
  bridge.upstream.mockClear()
  expect((await get(['onramp', 'price-schedule', 'Algorand', '123'], '?tenant=x')).status).toBe(404)
  expect((await get(['onramp', 'price-schedule', 'Algorand', '..%2Fx'])).status).toBe(404)
  expect(bridge.upstream).not.toHaveBeenCalled()
})
