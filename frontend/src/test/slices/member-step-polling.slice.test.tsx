import { screen, waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import MemberRunPage from '@/app/(dashboard)/approvals/runs/[runId]/page'
import DevicesPage from '@/app/account/devices/page'
import { pollTiming } from '@/components/oidc/useBackoffPolling'
import { apiUrl } from '../msw/api'
import { renderSliceWithAuth } from './render-slice'

const router = vi.hoisted(() => ({ replace: () => {}, push: () => {}, refresh: () => {}, back: () => {}, prefetch: () => {} }))
vi.mock('next/navigation', () => ({
  useRouter: () => router,
  usePathname: () => '/approvals/runs/r1',
  useSearchParams: () => new URLSearchParams(),
  useParams: () => ({ runId: 'r1' }),
}))

const deviceStep = (status: string | null, overrides: Record<string, unknown> = {}) => ({
  executionId: 'e1', stepKind: 'WalletUpdate', title: 'Change wallet Savings', facts: [{ label: 'Wallet', value: 'Savings' }], approvable: true,
  digest: 'd'.repeat(64), authorStepName: 'Tidy', tier: 'device', expiresAt: '2026-12-07T00:00:00Z', deviceApprovalId: 'su1',
  deviceApprovalStatus: status, canPreAuthorise: false, link: null, ...overrides,
})

const runBody = (step: object | null) => ({
  runId: 'r1', status: 'AwaitingReconciliation', startedAt: '2026-12-05T10:00:00Z', startedBy: { clientName: 'Claude', clientHost: 'claude.ai' },
  authorWorkflowName: 'Tidy up', waitingForYou: step ? [step] : [],
})

/** `GET /api/approvals/runs/r1` answered by `answer(callNumber)`; the time of each read is recorded. */
function runReads(answer: (call: number) => Response) {
  const times: number[] = []
  return { times, handlers: [http.get(apiUrl('/api/approvals/runs/r1'), () => { times.push(performance.now()); return answer(times.length) })] }
}

function setTabHidden(hidden: boolean) {
  Object.defineProperty(document, 'hidden', { configurable: true, get: () => hidden })
  document.dispatchEvent(new Event('visibilitychange'))
}

beforeEach(() => { pollTiming.startMs = 40; pollTiming.capMs = 160 })
afterEach(() => { pollTiming.startMs = 3000; pollTiming.capMs = 10000; setTabHidden(false) })

describe('the approval page while the authenticator is deciding', () => {
  it('reads again after a growing wait that stops growing at the cap', async () => {
    const reads = runReads(() => HttpResponse.json(runBody(deviceStep('pending'))))
    await renderSliceWithAuth(<MemberRunPage />, { apis: [reads] })

    await waitFor(() => expect(reads.times.length).toBeGreaterThanOrEqual(7), { timeout: 5000 })
    const gaps = reads.times.slice(1).map((time, index) => time - reads.times[index])
    // gaps[0] also covers the first render, so growth is read from the second wait on.
    expect(gaps[4], `gaps ${gaps.map(Math.round)}`).toBeGreaterThan(gaps[1] * 1.5)
    expect(Math.max(...gaps.slice(4))).toBeLessThan(pollTiming.capMs * 2.5)
  })

  it('never shows a rate limit as an error and waits at least Retry-After before the next read', async () => {
    const reads = runReads(call => call === 2
      ? new HttpResponse(null, { status: 429, headers: { 'Retry-After': '1' } })
      : HttpResponse.json(runBody(deviceStep(call === 1 ? 'pending' : 'approved'))))
    await renderSliceWithAuth(<MemberRunPage />, { apis: [reads] })

    expect(await screen.findByText('Approved on your authenticator. Confirm below.', {}, { timeout: 5000 })).toBeInTheDocument()
    expect(screen.queryByText(/429|failed with HTTP|Too Many/i)).not.toBeInTheDocument()
    expect(reads.times[2] - reads.times[1]).toBeGreaterThanOrEqual(900)
  })

  it('stops reading while the tab is hidden and reads at once when it is shown again', async () => {
    const reads = runReads(() => HttpResponse.json(runBody(deviceStep('pending'))))
    await renderSliceWithAuth(<MemberRunPage />, { apis: [reads] })
    await waitFor(() => expect(reads.times.length).toBeGreaterThanOrEqual(2))

    setTabHidden(true)
    await new Promise(resolve => setTimeout(resolve, 100)) // let a read already in flight land
    const whileHidden = reads.times.length
    await new Promise(resolve => setTimeout(resolve, 500))
    expect(reads.times.length).toBe(whileHidden)

    setTabHidden(false)
    await waitFor(() => expect(reads.times.length).toBeGreaterThan(whileHidden))
  })
})

describe('the approval page when a poll fails for good', () => {
  it('stops reading on a 404 and no longer claims to be waiting for the authenticator', async () => {
    const reads = runReads(call => call === 1 ? HttpResponse.json(runBody(deviceStep('pending'))) : new HttpResponse(null, { status: 404 }))
    await renderSliceWithAuth(<MemberRunPage />, { apis: [reads] })

    expect(await screen.findByText('This run was not found.')).toBeInTheDocument()
    expect(screen.queryByText('Waiting for your authenticator…')).not.toBeInTheDocument()
    const settled = reads.times.length
    await new Promise(resolve => setTimeout(resolve, 400))
    expect(reads.times.length).toBe(settled)
  })
})

describe('the approval page after a stop or for a step it cannot approve', () => {
  it('names the steps that had already run, from the typed stop answer', async () => {
    const reads = runReads(() => HttpResponse.json(runBody(deviceStep(null, { tier: 'session' }))))
    reads.handlers.push(http.post(apiUrl('/api/approvals/runs/r1/stop'), () => HttpResponse.json({
      code: 'RUN_STOPPED_AFTER_STEPS_RAN', message: 'Stopped, but these steps had already started or finished: HolonCreate "Step_0".', stepsAlreadyRan: true,
      steps: [{ nodeId: 'n0', kind: 'HolonCreate', name: 'Step_0' }] })))
    const { user } = await renderSliceWithAuth(<MemberRunPage />, { apis: [reads] })

    await user.click(await screen.findByRole('button', { name: 'Stop the run' }))

    expect(await screen.findByRole('list', { name: 'Steps that had already run' })).toHaveTextContent('HolonCreate “Step_0”')
    expect(screen.queryByText(/No step ran/)).not.toBeInTheDocument()
  })

  it('says why, and links to the page where the member can do it themselves', async () => {
    const reads = runReads(() => HttpResponse.json(runBody(deviceStep(null, {
      stepKind: 'WalletCreate', approvable: false, title: 'Add a wallet at an address the workflow names: this step cannot be approved here', link: '/wallets',
      facts: [{ label: 'Why it cannot be approved here', value: 'AZOA would only record that address.' }] }))))
    await renderSliceWithAuth(<MemberRunPage />, { apis: [reads] })

    expect(await screen.findByText('AZOA would only record that address.')).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Open the page to do it yourself' })).toHaveAttribute('href', '/wallets')
    expect(screen.queryByRole('button', { name: 'Approve' })).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Stop the run' })).toBeEnabled()
  })
})

describe('/account/devices', () => {
  it('shows when each device was added, when it can approve or be removed, and the activity with its email outcome', async () => {
    const api = {
      handlers: [
        http.get(apiUrl('/api/stepup/devices'), () => HttpResponse.json([
          { deviceId: 'd1', label: 'phone', state: 'active', enrolledAt: '2026-12-05T10:00:00Z', canApproveFrom: '2026-12-06T10:00:00Z' },
          { deviceId: 'd2', label: 'tablet', state: 'removal_pending', enrolledAt: '2026-11-01T10:00:00Z', removalEffectiveAt: '2026-12-08T10:00:00Z' },
        ])),
        http.get(apiUrl('/api/stepup/devices/events'), () => HttpResponse.json([
          { deviceId: 'd2', deviceLabel: 'tablet', event: 'removal_requested', notification: 'failed', occurredAt: '2026-12-05T09:00:00Z' },
          { deviceId: 'd1', deviceLabel: 'phone', event: 'added', notification: 'skipped', occurredAt: '2026-12-05T10:00:00Z' },
        ])),
      ],
    }
    await renderSliceWithAuth(<DevicesPage />, { apis: [api] })

    const devices = await screen.findByRole('list', { name: 'Approval devices' })
    expect(devices).toHaveTextContent(/phone[\s\S]*Added[\s\S]*Can approve from/)
    expect(devices).toHaveTextContent(/tablet[\s\S]*Removal effective/)
    const activity = await screen.findByRole('region', { name: 'Device activity' })
    expect(activity).toHaveTextContent('Removal requested: tablet (email failed)')
    expect(activity).toHaveTextContent('Added: phone (no email sent)')
  })
})
