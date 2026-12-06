import { screen, waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import LoginPage from '@/app/(auth)/login/page'
import DashboardLayout from '@/app/(dashboard)/layout'
import MemberRunPage from '@/app/(dashboard)/approvals/runs/[runId]/page'
import { NodePostureProvider } from '@/components/shared/node-posture'
import { DebugProvider } from '@/lib/debug-context'
import { NetworkProvider } from '@/lib/network-context'
import { pageNavigation } from '@/lib/page-navigation'
import { apiUrl } from '../msw/api'
import { loginApi } from '../msw/handlers/account'
import { sessionApi } from '../msw/handlers/session'
import { networkApi } from '../msw/handlers/walk-on'
import { renderSliceWithAuth, SLICE_TENANT_ID } from './render-slice'

const navigation = vi.hoisted(() => ({
  router: { replace: vi.fn(), push: vi.fn(), refresh: vi.fn(), back: vi.fn(), prefetch: vi.fn() },
  pathname: '/approvals/runs/r1',
}))
vi.mock('next/navigation', () => ({
  useRouter: () => navigation.router,
  usePathname: () => navigation.pathname,
  useSearchParams: () => new URLSearchParams(),
  useParams: () => ({ runId: 'r1' }),
}))

const waitingStep = (overrides: object = {}) => ({
  executionId: 'e1', stepKind: 'WalletDelete', title: 'Delete empty wallet Savings', facts: [{ label: 'Wallet', value: 'sim123' }],
  approvable: true, digest: 'd'.repeat(64), authorStepName: 'Tidy up', tier: 'session', expiresAt: '2026-12-07T00:00:00Z',
  deviceApprovalId: null, deviceApprovalStatus: null, canPreAuthorise: false, ...overrides,
})

/** `GET/POST /api/approvals/runs/...` as MemberApprovalsController answers; the page's calls are recorded. */
function memberRunApi(step: object | null) {
  const calls: string[] = []
  let status = 'AwaitingReconciliation'
  const handlers = [
    http.get(apiUrl('/api/approvals/runs/r1'), () => HttpResponse.json({
      runId: 'r1', status, startedAt: '2026-12-05T10:00:00Z', startedBy: { clientName: 'zz-validation MCP client', clientHost: 'agent.example.test' },
      authorWorkflowName: 'Tidy up', waitingForYou: status === 'Failed' || !step ? [] : [step],
    })),
    http.post(apiUrl('/api/approvals/runs/r1/stop'), () => { calls.push('cancel'); status = 'Failed'; return new HttpResponse(null, { status: 204 }) }),
    http.post(apiUrl('/api/approvals/runs/r1/steps/e1/approve'), () => { calls.push('approve'); return HttpResponse.json({ isError: false }) }),
  ]
  return { handlers, calls }
}

/** The page inside the dashboard layout, with the providers the root layout supplies around it. */
const openRun = (api: ReturnType<typeof memberRunApi>, signedIn = true) =>
  renderSliceWithAuth(
    <NetworkProvider><DebugProvider><NodePostureProvider posture="unknown"><DashboardLayout><MemberRunPage /></DashboardLayout></NodePostureProvider></DebugProvider></NetworkProvider>,
    { apis: [api, networkApi({ blockchainMode: 'simulated', defaultNetwork: 'devnet' })], session: signedIn ? undefined : 'anonymous' })

let fullNavigation: ReturnType<typeof vi.spyOn>
beforeEach(() => {
  navigation.router.replace.mockClear()
  navigation.pathname = '/approvals/runs/r1'
  window.history.replaceState({}, '', '/approvals/runs/r1')
  fullNavigation = vi.spyOn(pageNavigation, 'replace').mockImplementation(() => {})
})
afterEach(() => window.history.replaceState({}, '', '/'))

describe('the approval link the assistant gives a member', () => {
  it('sends a signed-out member to sign in by a full navigation, carrying the page they asked for', async () => {
    await openRun(memberRunApi(waitingStep()), false)

    await waitFor(() => expect(fullNavigation).toHaveBeenCalledWith('/login?returnTo=%2Fapprovals%2Fruns%2Fr1'))
    expect(navigation.router.replace).not.toHaveBeenCalled()
  })

  it('lands a signed-in member directly on the step, with no detour through sign-in', async () => {
    await openRun(memberRunApi(waitingStep()))

    expect(await screen.findByRole('heading', { name: 'Approve: Delete empty wallet Savings' })).toBeInTheDocument()
    expect(fullNavigation).not.toHaveBeenCalled()
  })

  it.each([
    ['/approvals/runs/r1', '/approvals/runs/r1'],
    ['/runs/r1', '/runs/r1'],
    ['/runs/confirm/c9', '/runs/confirm/c9'],
    ['//evil.example.test/runs/r1', '/overview'],
    ['https://evil.example.test', '/overview'],
    ['/\\evil.example.test', '/overview'],
    ['/\t/evil.example.test', '/overview'],
  ])('after signing in with returnTo=%j the member goes to %s', async (returnTo, destination) => {
    window.history.replaceState({}, '', `/login?returnTo=${encodeURIComponent(returnTo)}`)
    const token = `${btoa('{"alg":"none"}')}.${btoa(JSON.stringify({ sub: SLICE_TENANT_ID, token_use: 'login' }))}.sig`.replace(/=+/g, '')
    const { user } = await renderSliceWithAuth(<LoginPage />, {
      apis: [loginApi({ email: 'member@example.test', password: 'right-password', token }), sessionApi(SLICE_TENANT_ID),
        { handlers: [http.get(apiUrl('/api/registration/policy'), () => HttpResponse.json({ mode: 'Open' }))] }],
      session: 'anonymous',
    })

    await user.type(screen.getByLabelText('Email'), 'member@example.test')
    await user.type(screen.getByLabelText('Password'), 'right-password')
    await user.click(screen.getByRole('button', { name: /Sign in/ }))

    await waitFor(() => expect(navigation.router.replace).toHaveBeenCalledWith(destination))
  })
})

describe('deciding on a parked step', () => {
  it('an unknown run says so and offers no buttons', async () => {
    const api = { calls: [] as string[], handlers: [http.get(apiUrl('/api/approvals/runs/r1'), () => new HttpResponse(null, { status: 404 }))] }
    await openRun(api)

    expect(await screen.findByText('This run was not found.')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Approve|Stop the run/ })).not.toBeInTheDocument()
  })

  it('a stop that lost the race to a running step says what ran instead of claiming nothing changed', async () => {
    const api = memberRunApi(waitingStep())
    api.handlers.unshift(http.post(apiUrl('/api/approvals/runs/r1/stop'), () => HttpResponse.json({ message: 'Run stopped, but 1 step(s) had already started or finished: e1.', stepsAlreadyRan: true })))
    const { user } = await openRun(api)

    await user.click(await screen.findByRole('button', { name: 'Stop the run' }))

    expect(await screen.findByText('Run stopped, but 1 step(s) had already started or finished: e1.')).toBeInTheDocument()
    expect(screen.queryByText(/waiting step was not run/)).not.toBeInTheDocument()
  })

  it('Stop the run stops it, says so, and leaves no button to press again', async () => {
    const api = memberRunApi(waitingStep())
    const { user } = await openRun(api)

    await user.click(await screen.findByRole('button', { name: 'Stop the run' }))

    expect(await screen.findByText('Stopped. The waiting step was not run.')).toBeInTheDocument()
    expect(api.calls).toEqual(['cancel'])
    await waitFor(() => expect(screen.queryByRole('button', { name: 'Approve' })).not.toBeInTheDocument())
  })

  it('Approve sends the digest the page showed, then disables both buttons', async () => {
    const api = memberRunApi(waitingStep())
    const { user } = await openRun(api)

    await user.click(await screen.findByRole('button', { name: 'Approve' }))

    expect(await screen.findByText('Approved. The run continues.')).toBeInTheDocument()
    expect(api.calls).toEqual(['approve'])
    expect(screen.getByRole('button', { name: 'Approve' })).toBeDisabled()
    expect(screen.getByRole('button', { name: 'Stop the run' })).toBeDisabled()
  })

  it("a step the node cannot describe says so plainly, offers no Approve, and leaves Stop the run", async () => {
    const api = memberRunApi(waitingStep({ approvable: false, title: 'This step cannot be described, so it cannot be approved here', facts: [], digest: '' }))
    await openRun(api)

    expect(await screen.findByRole('heading', { name: "This step can't be approved here" })).toBeInTheDocument()
    expect(screen.getByText('This step cannot be described, so it cannot be approved here.')).toBeInTheDocument()
    expect(screen.getByText('To complete it, run this workflow yourself from AZOA.')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Approve' })).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Stop the run' })).toBeEnabled()
  })
})
