import { screen, waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { describe, expect, it, vi } from 'vitest'
import ActionRequiredPage from '@/app/(dashboard)/approvals/page'
import MemberRunPage from '@/app/(dashboard)/approvals/runs/[runId]/page'
import AccountPage from '@/app/account/page'
import { apiUrl } from '../msw/api'
import { renderSliceWithAuth } from './render-slice'

if (!('PointerEvent' in globalThis)) Object.assign(globalThis, { PointerEvent: MouseEvent })

const router = vi.hoisted(() => ({ replace: () => {}, push: () => {}, refresh: () => {}, back: () => {}, prefetch: () => {} }))
vi.mock('next/navigation', () => ({
  useRouter: () => router,
  usePathname: () => '/approvals',
  useSearchParams: () => new URLSearchParams(),
  useParams: () => ({ runId: 'r1' }),
}))

/** Shapes from Services/Actions/Workflow/MemberApprovalGate.cs (MemberRunView, MemberStepView, PendingApprovalSummary). */
function step(overrides: Record<string, unknown>) {
  return {
    executionId: 'e1', nodeId: 'n1', stepKind: 'WalletDelete', title: 'Delete empty wallet Savings',
    facts: [{ label: 'Wallet', value: 'simabc' }], approvable: true, digest: 'd'.repeat(64), authorStepName: 'Tidy',
    expectedVersion: 3, intentHash: 'h'.repeat(64), approvalId: 'a1', tier: 'device', expiresAt: '2026-12-07T00:00:00Z',
    deviceApprovalId: null as string | null, deviceApprovalStatus: null as string | null, canPreAuthorise: false, ...overrides,
  }
}

function runApi(initial: ReturnType<typeof step>) {
  let current = initial
  const posted: { path: string; body: unknown }[] = []
  return {
    posted,
    handlers: [
      http.get(apiUrl('/api/approvals/runs/r1'), () => HttpResponse.json({
        runId: 'r1', status: 'AwaitingReconciliation', startedAt: '2026-12-05T10:00:00Z', startedBy: { clientName: 'Claude', clientHost: 'claude.ai' },
        authorWorkflowName: 'Tidy up', waitingForYou: [current] })),
      http.post(apiUrl('/api/approvals/runs/r1/steps/e1/device-request'), async ({ request }) => {
        posted.push({ path: 'device-request', body: await request.json() })
        current = { ...current, deviceApprovalId: 'su1', deviceApprovalStatus: 'approved' }
        return HttpResponse.json({ state: 'requested', deviceApprovalId: 'su1', expiresAt: null, message: 'Approve it in the AZOA Authenticator, then come back here.' })
      }),
      http.post(apiUrl('/api/approvals/runs/r1/steps/e1/approve'), async ({ request }) => {
        posted.push({ path: 'approve', body: await request.json() })
        return HttpResponse.json({ isError: false })
      }),
    ],
  }
}

describe('/approvals Action required', () => {
  it('lists each waiting step with its app and tier and links to it', async () => {
    const api = { handlers: [http.get(apiUrl('/api/approvals'), () => HttpResponse.json([{
      approvalId: 'a1', runId: 'r1', executionId: 'e1', workflowName: 'Tidy up', stepKind: 'WalletDelete', title: 'Delete empty wallet Savings',
      tier: 'device', expiresAt: '2026-12-07T00:00:00Z', askedBy: { clientName: 'Claude', clientHost: 'claude.ai' } }]))] }
    await renderSliceWithAuth(<ActionRequiredPage />, { apis: [api] })

    const link = await screen.findByRole('link', { name: /Delete empty wallet Savings/ })
    expect(link).toHaveAttribute('href', '/approvals/runs/r1')
    expect(screen.getByText('Authenticator')).toBeInTheDocument()
  })
})

describe('/approvals/runs/[runId]', () => {
  it('keeps a custody step unapprovable until the authenticator approved it, then sends the shown digest', async () => {
    const api = runApi(step({}))
    const { user } = await renderSliceWithAuth(<MemberRunPage />, { apis: [api] })

    const approve = await screen.findByRole('button', { name: 'Approve' })
    expect(approve).toBeDisabled()
    await user.click(screen.getByRole('button', { name: 'Send to my authenticator' }))
    expect(await screen.findByText('Approved on your authenticator. Confirm below.')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Approve' }))

    await waitFor(() => expect(api.posted.map(entry => entry.path)).toEqual(['device-request', 'approve']))
    expect(api.posted[1].body).toEqual({ digest: 'd'.repeat(64), alsoAllowThisKind: false })
  })

  it('titles an undescribable step honestly and offers only Stop', async () => {
    const api = runApi(step({ approvable: false, title: 'This step cannot be described, so it cannot be approved here', facts: [] }))
    await renderSliceWithAuth(<MemberRunPage />, { apis: [api] })

    expect(await screen.findByRole('heading', { name: "This step can't be approved here" })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Approve' })).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Stop the run' })).toBeEnabled()
  })

  it('offers the pre-authorisation only for a kind that allows it and sends it with the approval', async () => {
    const api = runApi(step({ stepKind: 'LoanOpen', title: 'Open loan Invoice 7', tier: 'session', canPreAuthorise: true }))
    const { user } = await renderSliceWithAuth(<MemberRunPage />, { apis: [api] })

    await user.click(await screen.findByRole('checkbox'))
    await user.click(screen.getByRole('button', { name: 'Approve' }))

    await waitFor(() => expect(api.posted).toEqual([{ path: 'approve', body: { digest: 'd'.repeat(64), alsoAllowThisKind: true } }]))
  })
})

describe('/account connected AI tools pre-authorisations', () => {
  it('lists a step pre-authorisation under its connection and withdraws it', async () => {
    let standing = [{ id: 'p1', grantId: 'g1', clientHost: 'claude.ai', workflowName: 'Invoice', versionHash: 'abcdef123456', stepKind: 'LoanOpen', title: 'Open a ledger owing 12000 base units of USD', expiresAt: '2027-01-04T00:00:00Z' }]
    const api = { handlers: [
      http.get(apiUrl('/connect/account/memberships'), () => HttpResponse.json([])),
      http.get(apiUrl('/connect/account/connectors'), () => HttpResponse.json([{ grantId: 'g1', clientName: 'Claude', clientHost: 'claude.ai',
        scopes: ['mcp:read'], connectedAt: '2026-12-01T00:00:00Z', lastUsedAt: null, expiresAt: '2026-12-31T00:00:00Z' }])),
      http.get(apiUrl('/api/approvals/preauthorisations'), () => HttpResponse.json(standing)),
      // A run page from the previous test may still be re-reading when this one starts.
      http.get(apiUrl('/api/approvals/runs/r1'), () => new HttpResponse(null, { status: 404 })),
      http.delete(apiUrl('/api/approvals/preauthorisations/p1'), () => { standing = []; return new HttpResponse(null, { status: 204 }) }),
    ] }
    const { user } = await renderSliceWithAuth(<AccountPage />, { apis: [api] })

    await user.click(await screen.findByRole('button', { name: 'Withdraw Open a ledger owing 12000 base units of USD for Invoice' }))

    await waitFor(() => expect(screen.queryByRole('button', { name: 'Withdraw Open a ledger owing 12000 base units of USD for Invoice' })).not.toBeInTheDocument())
  })
})
