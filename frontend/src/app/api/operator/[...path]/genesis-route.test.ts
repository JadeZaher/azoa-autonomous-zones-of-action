import { beforeEach, expect, it, vi } from 'vitest'
import { NextRequest, NextResponse } from 'next/server'
import { GET, POST } from './route'
const bridge = vi.hoisted(() => ({ upstream: vi.fn(), origin: vi.fn() }))
vi.mock('next/headers', () => ({ cookies: async () => ({ get: () => ({ value: 'operator-cookie' }) }) }))
vi.mock('@/lib/operator-bff', () => ({ OPERATOR_COOKIE_NAME: 'operator', operatorUpstreamFetch: bridge.upstream,
  requireSameOriginMutation: bridge.origin, readSmallJson: (request: Request) => request.json(), sanitizedOperatorResponse: (response: Response) => response,
  isPlatformGenesisPath: () => true }))
const definition = { chainType: 'Algorand', name: 'Arda', unitName: 'ARDA', total: '18446744073709551615', decimals: 2, expectedNetwork: 'Devnet', confirmIrreversible: true }
const send = (path: string[], body: unknown) => POST(new NextRequest('https://console.example/api/operator/' + path.join('/'),
  { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) }), { params: Promise.resolve({ path }) })
beforeEach(() => { vi.resetAllMocks(); bridge.upstream.mockResolvedValue(NextResponse.json({ result: {} })) })
it('preserves exact integer supply and strips caller-supplied signing authority', async () => {
  await send(['platform-token', 'genesis'], { ...definition, authenticationWitness: { ownerAuthority: true } })
  expect(bridge.upstream).toHaveBeenCalledWith('platform-token/genesis', 'operator-cookie', { method: 'POST', body: definition })
})
it('rejects unsupported genesis cancellation and malformed consent without egress', async () => {
  expect((await send(['platform-token', 'creation', 'a'.repeat(32), 'cancel'], {})).status).toBe(404)
  expect((await send(['platform-token', 'genesis'], { ...definition, total: 18446744073709551615 })).status).toBe(400)
  expect((await send(['platform-token', 'genesis'], { ...definition, confirmIrreversible: false })).status).toBe(400)
  expect(bridge.upstream).not.toHaveBeenCalled()
})
it('permits only exact recovery verbs and safe expected versions', async () => {
  const id = 'a'.repeat(32)
  const body = { requestId: '11111111-1111-1111-1111-111111111111', version: 7 }
  await send(['platform-token', 'creation', id, 'continue'], body)
  expect(bridge.upstream).toHaveBeenCalledWith(`platform-token/creation/${id}/continue`, 'operator-cookie', { method: 'POST', body })
  expect((await send(['platform-token', 'creation', id, 'replace'], { ...body, version: Number.MAX_SAFE_INTEGER + 1 })).status).toBe(400)
  const read = new NextRequest(`https://console.example/api/operator/platform-token/creation/${id}?actor=forged`)
  expect((await GET(read, { params: Promise.resolve({ path: ['platform-token', 'creation', id] }) })).status).toBe(404)
})
it('routes a real SHA-256 genesis operation id (64 hex) to quote acceptance and reads, but not 33..63 hex', async () => {
  const id = '95435590fff19b494fc267ebbf83aba4e0d320a29de9a4c28199b1e8d07a4a92'
  const body = { version: 1, quoteId: 'b'.repeat(64) }
  expect((await send(['platform-token', 'creation', id, 'accept-quote'], body)).status).toBe(200)
  expect(bridge.upstream).toHaveBeenCalledWith(`platform-token/creation/${id}/accept-quote`, 'operator-cookie', { method: 'POST', body })
  const read = new NextRequest(`https://console.example/api/operator/platform-token/creation/${id}`)
  expect((await GET(read, { params: Promise.resolve({ path: ['platform-token', 'creation', id] }) })).status).toBe(200)
  expect((await send(['platform-token', 'creation', id.slice(0, 40), 'accept-quote'], body)).status).toBe(404)
})
it('forwards authorize-and-accept only with exact digit caps, a payer and a request id', async () => {
  const id = 'a'.repeat(64)
  const body = { version: 3, requestId: '11111111-1111-4111-8111-111111111111', maxNetworkFeeBaseUnits: '10000',
    maxMinimumBalanceBaseUnits: '100000', expectedPayerAddress: 'RESERVEADDR' }
  const path = ['platform-token', 'creation', id, 'authorize-and-accept']
  expect((await send(path, { ...body, forged: 'x' })).status).toBe(200)
  expect(bridge.upstream).toHaveBeenCalledWith(`platform-token/creation/${id}/authorize-and-accept`, 'operator-cookie', { method: 'POST', body })
  bridge.upstream.mockClear()
  for (const bad of [{ ...body, maxNetworkFeeBaseUnits: '1e4' }, { ...body, maxMinimumBalanceBaseUnits: 100000 },
    { ...body, expectedPayerAddress: '' }, { ...body, requestId: 'nope' }, { version: 3 }])
    expect((await send(path, bad)).status).toBe(400)
  expect(bridge.upstream).not.toHaveBeenCalled()
})
it('reads the genesis preview and forwards confirm only with consent, a request id and a digit total on a known network', async () => {
  const id = 'a'.repeat(64)
  const read = new NextRequest(`https://console.example/api/operator/platform-token/creation/${id}/preview`)
  expect((await GET(read, { params: Promise.resolve({ path: ['platform-token', 'creation', id, 'preview'] }) })).status).toBe(200)
  const body = { version: 5, requestId: '11111111-1111-4111-8111-111111111111', confirmIrreversible: true,
    expectedTotalBaseUnits: '1000000000000000', expectedNetwork: 'Mainnet' }
  const path = ['platform-token', 'creation', id, 'confirm']
  expect((await send(path, { ...body, forged: 'x' })).status).toBe(200)
  expect(bridge.upstream).toHaveBeenCalledWith(`platform-token/creation/${id}/confirm`, 'operator-cookie', { method: 'POST', body })
  bridge.upstream.mockClear()
  for (const bad of [{ ...body, confirmIrreversible: false }, { ...body, expectedTotalBaseUnits: '1e15' }, { ...body, expectedNetwork: 'mainnet-beta' },
    { ...body, requestId: 'nope' }, { version: 5 }])
    expect((await send(path, bad)).status).toBe(400)
  expect(bridge.upstream).not.toHaveBeenCalled()
})
it('forwards discard only with a 20-500 character reason and an explicit confirmation, stripping extras', async () => {
  const id = 'a'.repeat(64)
  const body = { version: 1, reason: 'Wrong total claimed; owner chose 1000000000000000.', confirmDiscard: true }
  const path = ['platform-token', 'creation', id, 'discard']
  expect((await send(path, { ...body, forged: 'x' })).status).toBe(200)
  expect(bridge.upstream).toHaveBeenCalledWith(`platform-token/creation/${id}/discard`, 'operator-cookie', { method: 'POST', body })
  bridge.upstream.mockClear()
  for (const bad of [{ ...body, reason: 'too short' }, { ...body, reason: 'x'.repeat(501) }, { ...body, confirmDiscard: false },
    { version: 1, reason: body.reason }, { ...body, version: -1 }])
    expect((await send(path, bad)).status).toBe(400)
  expect(bridge.upstream).not.toHaveBeenCalled()
})
