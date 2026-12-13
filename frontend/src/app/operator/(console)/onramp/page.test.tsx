import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { beforeEach, expect, it, vi } from 'vitest'
import OnRampPage from './page'
import { OperatorRequestError } from '@/lib/operator-client'

const request = vi.hoisted(() => vi.fn())
vi.mock('@/lib/operator-client', async importOriginal => ({ ...(await importOriginal<typeof import('@/lib/operator-client')>()), operatorRequest: request }))

const token = { definition: { chainType: 'Algorand', network: 'Devnet', assetId: '777', name: 'Arda', unitName: 'ARDA', decimals: 2, totalSupply: '100000000000000000' } }
const partition = { name: 'on-ramp', declared: '1000000', issued: '20000', held: '5000', returned: '0', available: '975000' }
const partitions = { assetId: '777', unitName: 'ARDA', decimals: 2, totalSupply: '100000000000000000', version: 3, partitions: [partition] }
const daysAgo = (days: number) => new Date(Date.now() - days * 86_400_000).toISOString()
const price = { chainType: 'Algorand', assetId: '777', currencyCode: 'USD', version: 2, unitsPerMinorUnit: '100', source: 'memo', status: 'Active',
  declaredAt: daysAgo(10), registeredAt: daysAgo(10) }
const capabilities = { rail: { providerKey: 'stripe', available: true, missingConfigurationKeys: [] }, nodeCredit: { canCredit: false, detail: 'No current price.', operatorAction: 'Register a price.' } }

/** Serves the mocked operator client by path; `overrides` replace a route's answer (a function answer may throw). */
function serve(overrides: Record<string, () => unknown> = {}) {
  const answers: Record<string, () => unknown> = {
    'platform-token': () => token,
    'onramp/partitions': () => partitions,
    'onramp/price-schedule/Algorand/777': () => price,
    'onramp/price-schedule/Algorand/777/versions?limit=20': () => [price],
    'onramp/checkout-capabilities': () => capabilities,
    ...overrides,
  }
  request.mockImplementation(async (path: string) => { const answer = answers[path]; if (!answer) throw new Error(`unexpected ${path}`); return answer() })
}
const posts = (path: string) => request.mock.calls.filter(call => call[0] === path && call[1]?.method === 'POST')
beforeEach(() => vi.resetAllMocks())

it('shows partitions in whole tokens and base units, the current price with days left, and readiness', async () => {
  serve()
  render(<OnRampPage />)
  expect(await screen.findByText(/Version 2 \(Active\): 100 base units per cent, so \$1 buys 100 ARDA\./)).toBeInTheDocument()
  expect(screen.getByText(/20 of 30 days left/)).toBeInTheDocument()
  expect(screen.getByText('(1000000 base)')).toBeInTheDocument()
  expect(screen.getByText('(25000 base)')).toBeInTheDocument()
  expect(screen.getByText(/This node cannot credit a cleared payment: No current price\. Register a price\./)).toBeInTheDocument()
})

it('sets the on-ramp budget only after the retyped amount matches, converting 100B tokens to 10000000000000 base units', async () => {
  serve()
  render(<OnRampPage />)
  const save = await screen.findByRole('button', { name: 'Set on-ramp budget' })
  fireEvent.change(screen.getByLabelText('On-ramp budget (ARDA, whole tokens)'), { target: { value: '100000000000' } })
  expect(screen.getByText('100000000000 ARDA = 10000000000000 base units.')).toBeInTheDocument()
  expect(save).toBeDisabled()
  fireEvent.change(screen.getByLabelText('Type the budget again to confirm'), { target: { value: '100000000000' } })
  expect(save).toBeEnabled()
  request.mockImplementation(async (path: string, init?: { method?: string }) => init?.method === 'POST'
    ? { ...partitions, partitions: [{ ...partition, declared: '10000000000000' }] } : serveFallback(path))
  fireEvent.click(save)
  await screen.findByText(/On-ramp budget is now 100000000000 ARDA \(10000000000000 base units\)/)
  expect(posts('onramp/partitions')).toEqual([['onramp/partitions', { method: 'POST', body: { partitions: { 'on-ramp': '10000000000000' } } }]])
})
function serveFallback(path: string) { return path === 'platform-token' ? token : partitions }

it('hints below-committed and over-supply budgets inline, and rejects extra decimals', async () => {
  serve()
  render(<OnRampPage />)
  const field = await screen.findByLabelText('On-ramp budget (ARDA, whole tokens)')
  fireEvent.change(field, { target: { value: '100' } })
  expect(screen.getByText(/Below what is already committed \(250 ARDA\)/)).toBeInTheDocument()
  fireEvent.change(field, { target: { value: '2000000000000000' } })
  expect(screen.getByText(/Over the supply/)).toBeInTheDocument()
  fireEvent.change(field, { target: { value: '1.234' } })
  expect(screen.getByText(/at most 2 digits after the point/)).toBeInTheDocument()
})

it('registers a price entered as USD per token, showing the conversion first and quoting the current version', async () => {
  serve({ 'onramp/price-schedule/Algorand/777': () => { throw new OperatorRequestError('No node-wide price is registered for that asset.', 404) } })
  render(<OnRampPage />)
  fireEvent.change(await screen.findByLabelText(/Price \(USD per ARDA\)/), { target: { value: '0.01' } })
  fireEvent.change(screen.getByLabelText('Source of this price'), { target: { value: 'treasury memo' } })
  expect(screen.getByText(/\$0\.01 per ARDA = 100 base units per cent\. \$1 buys 100 ARDA\. This is the first price\./)).toBeInTheDocument()
  const register = screen.getByRole('button', { name: 'Register price' })
  expect(register).toBeEnabled()
  fireEvent.click(register)
  await waitFor(() => expect(posts('onramp/price-schedule')).toHaveLength(1))
  expect(posts('onramp/price-schedule')[0][1].body).toEqual({ chainType: 'Algorand', assetId: '777', currencyCode: 'USD', unitsPerMinorUnit: '100', source: 'treasury memo' })
})

it('quotes the current version when replacing a price', async () => {
  serve()
  render(<OnRampPage />)
  fireEvent.change(await screen.findByLabelText(/Price \(USD per ARDA\)/), { target: { value: '0.02' } })
  fireEvent.change(screen.getByLabelText('Source of this price'), { target: { value: 'memo 2' } })
  expect(screen.getByText(/Replaces version 2/)).toBeInTheDocument()
  fireEvent.click(screen.getByRole('button', { name: 'Register price' }))
  await waitFor(() => expect(posts('onramp/price-schedule')).toHaveLength(1))
  expect(posts('onramp/price-schedule')[0][1].body).toMatchObject({ unitsPerMinorUnit: '50', expectedCurrentVersion: 2 })
})

it('shows a node refusal verbatim and prompts a fresh sign-in on a stale operator session', async () => {
  serve()
  render(<OnRampPage />)
  fireEvent.change(await screen.findByLabelText(/Price \(USD per ARDA\)/), { target: { value: '0.02' } })
  fireEvent.change(screen.getByLabelText('Source of this price'), { target: { value: 'memo' } })
  request.mockImplementation(async (_path: string, init?: { method?: string }) => {
    if (init?.method === 'POST') throw new OperatorRequestError('The price changed to version 3; reload and retry.', 409)
    return serveFallback(_path)
  })
  fireEvent.click(screen.getByRole('button', { name: 'Register price' }))
  expect(await screen.findByText(/The price changed to version 3; reload and retry\./)).toBeInTheDocument()
  request.mockImplementation(async (_path: string, init?: { method?: string }) => {
    if (init?.method === 'POST') throw new OperatorRequestError('Sign in again to confirm this sensitive operator action.', 403, 'RECENT_OPERATOR_LOGIN_REQUIRED')
    return serveFallback(_path)
  })
  fireEvent.click(screen.getByRole('button', { name: 'Register price' }))
  expect(await screen.findByRole('link', { name: 'Sign in' })).toHaveAttribute('href', '/operator/login')
})

it('marks a price older than 30 days as stale', async () => {
  serve({ 'onramp/price-schedule/Algorand/777': () => ({ ...price, declaredAt: daysAgo(40) }) })
  render(<OnRampPage />)
  expect(await screen.findByText(/Stale: the node refuses to price with it/)).toBeInTheDocument()
})
