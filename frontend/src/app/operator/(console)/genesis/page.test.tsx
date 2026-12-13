import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { beforeEach, expect, it, vi } from 'vitest'
import PlatformGenesisPage from './page'
import { OperatorRequestError } from '@/lib/operator-client'

const request = vi.hoisted(() => vi.fn())
vi.mock('@/lib/operator-client', async importOriginal => ({ ...(await importOriginal<typeof import('@/lib/operator-client')>()), operatorRequest: request }))
const id = 'a'.repeat(32)
const requestId = '11111111-1111-4111-8111-111111111111'
const view = { operationId: id, version: 5, state: 'AwaitingConsent', chainType: 'Algorand', network: 'Devnet', walletAddress: 'reserve' }
const urlParams = () => new URLSearchParams(window.location.search)
beforeEach(() => { window.history.replaceState(null, '', '/operator/genesis'); vi.resetAllMocks() })

const genesisView = { ...view, purpose: 'PlatformGenesis', network: 'Mainnet',
  definition: { name: 'Arda', unitName: 'ARDA', decimals: 2, totalBaseUnits: '1000000000000000' } }
const preview = { wouldSucceed: true, networkFeeBaseUnits: '1000', reservedBalanceBaseUnits: '100000', nativeCurrency: 'ALGO', nativeDecimals: 6,
  validFromPosition: '100', validUntilPosition: '1100', approximateValidUntilUtc: '2026-12-13T10:47:00Z',
  asset: { name: 'Arda', unitName: 'ARDA', totalBaseUnits: '1000000000000000', decimals: 2 } }

/** Routes the mocked operator client by path: refresh/read return `current`, preview returns the dry run, confirm runs `confirm`. */
function serve(current: () => object, confirm: () => Promise<object> = async () => ({ ...genesisView, state: 'Completed', version: 9, assetId: '42' })) {
  request.mockImplementation(async (path: string) => path.endsWith('/preview') ? preview : path.endsWith('/confirm') ? confirm() : current())
}
const calls = (suffix: string) => request.mock.calls.filter(call => call[0].endsWith(suffix))

async function openOperation() {
  render(<PlatformGenesisPage />)
  fireEvent.click(await screen.findByRole('button', { name: 'Recover original operation' }))
}

it('awaiting consent shows the dry run and exactly one irreversible control, enabled only by the retyped frozen total', async () => {
  window.history.replaceState(null, '', `/operator/genesis?operation=${id}`)
  serve(() => genesisView)
  await openOperation()
  expect(await screen.findByText(/Dry run succeeds/)).toBeInTheDocument()
  expect(screen.getByText(/Network fee 1000 and reserved balance 100000 atomic ALGO/)).toBeInTheDocument()
  expect(screen.getByText(/Valid until position 1100/)).toBeInTheDocument()
  for (const removed of [/Request cost quote/, /Accept exact displayed costs/, /Get fresh quote and accept/, /Authorize and continue genesis/])
    expect(screen.queryByRole('button', { name: removed })).not.toBeInTheDocument()
  const create = screen.getByRole('button', { name: 'Create token (irreversible)' })
  expect(create).toBeDisabled()
  fireEvent.change(screen.getByLabelText('Type the total to create the token'), { target: { value: '100000000000000' } })
  expect(create).toBeDisabled()
  fireEvent.change(screen.getByLabelText('Type the total to create the token'), { target: { value: '1000000000000000' } })
  fireEvent.click(create)
  await screen.findByText(/Finalized asset 42/)
  expect(calls('/confirm')).toHaveLength(1)
  expect(calls('/confirm')[0][1]).toEqual({ method: 'POST', body: { version: 5, requestId: expect.stringMatching(/^[0-9a-f-]{36}$/),
    confirmIrreversible: true, expectedTotalBaseUnits: '1000000000000000', expectedNetwork: 'Mainnet' } })
  expect(urlParams().get('command')).toBeNull()
})

it('a dry run that would fail keeps the create control disabled', async () => {
  window.history.replaceState(null, '', `/operator/genesis?operation=${id}`)
  request.mockImplementation(async (path: string) => path.endsWith('/preview') ? { ...preview, wouldSucceed: false, failureMessage: 'overspend' } : genesisView)
  await openOperation()
  await screen.findByText(/Dry run fails: overspend/)
  fireEvent.change(screen.getByLabelText('Type the total to create the token'), { target: { value: '1000000000000000' } })
  expect(screen.getByRole('button', { name: 'Create token (irreversible)' })).toBeDisabled()
})

it('a confirm that returns mid-flight stays saved and replays with the same request id', async () => {
  window.history.replaceState(null, '', `/operator/genesis?operation=${id}`)
  let confirms = 0
  serve(() => genesisView, async () => (++confirms === 1 ? { ...genesisView, state: 'Submitted', version: 8 } : { ...genesisView, state: 'Completed', version: 9, assetId: '42' }))
  await openOperation()
  await screen.findByText(/Dry run succeeds/)
  fireEvent.change(screen.getByLabelText('Type the total to create the token'), { target: { value: '1000000000000000' } })
  fireEvent.click(screen.getByRole('button', { name: 'Create token (irreversible)' }))
  fireEvent.click(await screen.findByRole('button', { name: 'Replay saved confirm' }))
  await screen.findByText(/Finalized asset 42/)
  const [first, second] = calls('/confirm')
  expect(second[1].body).toEqual(first[1].body)
  expect(urlParams().get('command')).toBeNull()
})

it('ignores a malformed command in the URL instead of replaying it', async () => {
  window.history.replaceState(null, '', `/operator/genesis?operation=${id}&command=confirm&version=5&request=not-a-uuid`)
  serve(() => genesisView)
  await openOperation()
  await screen.findByRole('button', { name: 'Create token (irreversible)' })
  expect(screen.queryByRole('button', { name: /Replay saved/ })).not.toBeInTheDocument()
})

it('reconciles a saved confirm only once the server has fenced its version', async () => {
  window.history.replaceState(null, '', `/operator/genesis?operation=${id}&command=confirm&version=5&request=${requestId}`)
  let reads = 0
  serve(() => (++reads <= 2 ? genesisView : { ...genesisView, state: 'Completed', version: 9 }))
  await openOperation()
  const reconcile = await screen.findByRole('button', { name: 'Reconcile saved command with server' })
  fireEvent.click(reconcile)
  await screen.findByText(/server has not fenced this saved version/)
  expect(urlParams().get('request')).toBe(requestId)
  fireEvent.click(reconcile)
  await waitFor(() => expect(urlParams().get('command')).toBeNull())
  expect(calls('/confirm')).toHaveLength(0)
})

it('maps a stale operator session to a sign-in link and shows other refusals as-is', async () => {
  window.history.replaceState(null, '', `/operator/genesis?operation=${id}`)
  serve(() => genesisView, async () => { throw new OperatorRequestError('Sign in again, then retry.', 400, 'STALE_OPERATOR_SESSION') })
  await openOperation()
  await screen.findByText(/Dry run succeeds/)
  fireEvent.change(screen.getByLabelText('Type the total to create the token'), { target: { value: '1000000000000000' } })
  fireEvent.click(screen.getByRole('button', { name: 'Create token (irreversible)' }))
  expect(await screen.findByRole('link', { name: 'Sign in' })).toHaveAttribute('href', '/operator/login')
  serve(() => genesisView, async () => { throw new OperatorRequestError('A prior attempt may still land.', 400, 'GENESIS_LOOKUP_PENDING') })
  fireEvent.click(screen.getByRole('button', { name: 'Replay saved confirm' }))
  await screen.findByText(/A prior attempt may still land/)
  expect(screen.queryByRole('link', { name: 'Sign in' })).not.toBeInTheDocument()
})


it('claim needs a typed-in total, a network and the total typed back; nothing is defaulted', async () => {
  render(<PlatformGenesisPage />)
  const claim = await screen.findByRole('button', { name: 'Claim definition and inspect costs' })
  expect(screen.getByLabelText(/Total atomic units/)).toHaveValue('')
  expect(screen.getByLabelText('expectedNetwork')).toHaveValue('')
  fireEvent.click(screen.getByLabelText(/I understand supply/))
  fireEvent.change(screen.getByLabelText(/Total atomic units/), { target: { value: '1000000000000000' } })
  fireEvent.change(screen.getByLabelText('expectedNetwork'), { target: { value: 'Mainnet' } })
  expect(claim).toBeDisabled()
  fireEvent.change(screen.getByLabelText('Type the total again to confirm'), { target: { value: '1000000000000000' } })
  expect(claim).toBeEnabled()
  expect(screen.getByText(/1000000000000000 base units = 10,000,000,000,000 ARDA/)).toBeInTheDocument()
})

it('shows the frozen definition and discards an unsent claim: clears the URL journal and resets the form', async () => {
  window.history.replaceState(null, '', `/operator/genesis?operation=${id}`)
  const wrongTotal = { ...genesisView, definition: { ...genesisView.definition, totalBaseUnits: '2000000000' } }
  serve(() => wrongTotal, async () => ({}))
  await openOperation()
  expect(await screen.findByText(/Total 2000000000 base units = 20,000,000 ARDA at 2 decimals/)).toBeInTheDocument()
  const discard = screen.getByRole('button', { name: 'Discard this unsent claim' })
  expect(discard).toBeDisabled()
  fireEvent.change(screen.getByLabelText('Reason for discarding this claim'), { target: { value: 'Wrong total claimed; owner chose 1000000000000000.' } })
  fireEvent.click(screen.getByLabelText(/Nothing was sent to the chain/))
  fireEvent.click(discard)
  await waitFor(() => expect(urlParams().get('operation')).toBeNull())
  expect(calls('/discard')).toHaveLength(1)
  expect(calls('/discard')[0][1].body).toEqual({ version: 5, reason: 'Wrong total claimed; owner chose 1000000000000000.', confirmDiscard: true })
  expect(screen.getByLabelText(/Total atomic units/)).toHaveValue('')
  expect(screen.getByLabelText('expectedNetwork')).toHaveValue('Mainnet')
  expect(screen.queryByRole('button', { name: 'Discard this unsent claim' })).not.toBeInTheDocument()
})
