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

it('recovers a command saved in the page URL using exact server version evidence without signing', async () => {
  window.history.replaceState(null, '', `/operator/genesis?operation=${id}&command=continue&version=5&request=${requestId}`)
  request.mockResolvedValueOnce(view).mockResolvedValueOnce(view).mockResolvedValueOnce({ ...view, version: 6 })
  render(<PlatformGenesisPage />)
  fireEvent.click(await screen.findByRole('button', { name: 'Recover original operation' }))
  const reconcile = await screen.findByRole('button', { name: 'Reconcile saved command with server' })
  fireEvent.click(reconcile)
  await screen.findByText(/server has not fenced this saved version/)
  expect(urlParams().get('request')).toBe(requestId)
  fireEvent.click(reconcile)
  await waitFor(() => expect(urlParams().get('command')).toBeNull())
  expect(urlParams().get('operation')).toBe(id)
  expect(request.mock.calls.map(call => call[0])).toEqual([
    `platform-token/creation/${id}/refresh`, `platform-token/creation/${id}`, `platform-token/creation/${id}`,
  ])
})

it('replays the exact saved command body after a lost response', async () => {
  window.history.replaceState(null, '', `/operator/genesis?operation=${id}`)
  request.mockResolvedValueOnce({ ...view, state: 'Admitted' })
    .mockRejectedValueOnce(new Error('Response was lost'))
    .mockResolvedValueOnce({ ...view, state: 'Preparing', version: 6 })
  render(<PlatformGenesisPage />)
  fireEvent.click(await screen.findByRole('button', { name: 'Recover original operation' }))
  fireEvent.click(await screen.findByRole('button', { name: 'Authorize and continue genesis' }))
  await screen.findByText('Response was lost')
  const saved = urlParams()
  expect(saved.get('command')).toBe('continue')
  fireEvent.click(screen.getByRole('button', { name: 'Replay saved continue' }))
  await waitFor(() => expect(urlParams().get('command')).toBeNull())
  const continues = request.mock.calls.filter(call => call[0].endsWith('/continue'))
  expect(continues).toHaveLength(2)
  expect(continues[1][1].body).toEqual(continues[0][1].body)
  expect(continues[0][1].body).toEqual({ version: 5, requestId: saved.get('request') })
})

it('ignores a malformed command in the URL instead of replaying it', async () => {
  window.history.replaceState(null, '', `/operator/genesis?operation=${id}&command=continue&version=5&request=not-a-uuid`)
  request.mockResolvedValueOnce(view)
  render(<PlatformGenesisPage />)
  fireEvent.click(await screen.findByRole('button', { name: 'Recover original operation' }))
  await screen.findByRole('button', { name: 'Request cost quote' })
  expect(screen.queryByRole('button', { name: /Replay saved/ })).not.toBeInTheDocument()
})

const quoteOf = (quoteId: string, networkFeeBaseUnits: string, minimumBalanceBaseUnits: string) =>
  ({ quoteId, networkFeeBaseUnits, minimumBalanceBaseUnits, currency: 'ALGO', decimals: 6, payerAddress: 'reserve', expiresAt: 'soon' })

async function openAwaitingConsent() {
  window.history.replaceState(null, '', `/operator/genesis?operation=${id}`)
  request.mockResolvedValueOnce(view)
  render(<PlatformGenesisPage />)
  fireEvent.click(await screen.findByRole('button', { name: 'Recover original operation' }))
  await screen.findByRole('button', { name: 'Get fresh quote and accept' })
}

const caps = 'I accept network fee up to 0.01 ALGO and 0.1 ALGO minimum balance'

it('one click is a single authorize-and-accept call carrying the caps and payer, gated by the fee checkbox, and never continues', async () => {
  await openAwaitingConsent()
  const button = screen.getByRole('button', { name: 'Get fresh quote and accept' })
  expect(button).toBeDisabled()
  fireEvent.click(screen.getByLabelText(caps))
  request.mockResolvedValueOnce({ ...view, state: 'Admitted', version: 8, quote: quoteOf('c'.repeat(64), '1000', '100000') })
  fireEvent.click(button)
  await screen.findByText(/Admitted/)
  expect(request).toHaveBeenCalledTimes(2)
  const [path, init] = request.mock.calls[1]
  expect(path).toBe(`platform-token/creation/${id}/authorize-and-accept`)
  expect(init.body).toEqual({ version: 5, requestId: expect.stringMatching(/^[0-9a-f-]{36}$/), maxNetworkFeeBaseUnits: '10000',
    maxMinimumBalanceBaseUnits: '100000', expectedPayerAddress: 'reserve' })
})

it('drops a saved accept-quote the server has moved past instead of deadlocking the console', async () => {
  const stale = 'f'.repeat(64)
  window.history.replaceState(null, '', `/operator/genesis?operation=${id}&command=accept-quote&version=4&quote=${stale}`)
  request.mockResolvedValueOnce(view)
  render(<PlatformGenesisPage />)
  fireEvent.click(await screen.findByRole('button', { name: 'Recover original operation' }))
  await screen.findByRole('button', { name: 'Renew this operation\'s operator authority' })
  expect(screen.queryByRole('button', { name: /Replay saved/ })).not.toBeInTheDocument()
  expect(urlParams().get('command')).toBeNull()
})

it('lets the atomic button replace a saved accept-quote that is still at the current version', async () => {
  window.history.replaceState(null, '', `/operator/genesis?operation=${id}&command=accept-quote&version=5&quote=${'f'.repeat(64)}`)
  request.mockResolvedValueOnce(view).mockResolvedValueOnce({ ...view, state: 'Admitted', version: 8 })
  render(<PlatformGenesisPage />)
  fireEvent.click(await screen.findByRole('button', { name: 'Recover original operation' }))
  fireEvent.click(await screen.findByLabelText(caps))
  fireEvent.click(screen.getByRole('button', { name: 'Get fresh quote and accept' }))
  await waitFor(() => expect(request).toHaveBeenCalledTimes(2))
  expect(request.mock.calls[1][0]).toBe(`platform-token/creation/${id}/authorize-and-accept`)
  expect(urlParams().get('command')).toBeNull()
})

it('maps a stale operator session to a sign-in link and shows server cap refusals as-is', async () => {
  await openAwaitingConsent()
  fireEvent.click(screen.getByLabelText(caps))
  request.mockRejectedValueOnce(new OperatorRequestError('Sign in again, then retry.', 400, 'STALE_OPERATOR_SESSION'))
  fireEvent.click(screen.getByRole('button', { name: 'Get fresh quote and accept' }))
  expect(await screen.findByRole('link', { name: 'Sign in' })).toHaveAttribute('href', '/operator/login')
  request.mockRejectedValueOnce(new OperatorRequestError('The quote exceeds the network fee or minimum balance cap.', 400, 'QUOTE_OVER_CAP'))
  fireEvent.click(screen.getByRole('button', { name: 'Get fresh quote and accept' }))
  await screen.findByText(/exceeds the network fee/)
  expect(screen.queryByRole('link', { name: 'Sign in' })).not.toBeInTheDocument()
})

it('counts down the displayed quote expiry', async () => {
  window.history.replaceState(null, '', `/operator/genesis?operation=${id}`)
  request.mockResolvedValueOnce({ ...view, quote: { ...quoteOf('c'.repeat(64), '1000', '100000'), expiresAt: new Date(Date.now() + 125_000).toISOString() } })
  render(<PlatformGenesisPage />)
  fireEvent.click(await screen.findByRole('button', { name: 'Recover original operation' }))
  await screen.findByText(/2:0\d left/)
})
