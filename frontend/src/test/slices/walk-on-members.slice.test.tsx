import { screen, waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { describe, expect, it, vi } from 'vitest'
import BusinessVerificationLayout from '@/app/(dashboard)/business-verification/layout'
import BusinessVerificationPage from '@/app/(dashboard)/business-verification/page'
import KycLayout from '@/app/(dashboard)/kyc/layout'
import KycPage from '@/app/(dashboard)/kyc/page'
import PayoutBalanceLayout from '@/app/(dashboard)/payout-balance/layout'
import PayoutBalancePage from '@/app/(dashboard)/payout-balance/page'
import OverviewPage from '@/app/(dashboard)/overview/page'
import VerifyIdentityPage from '@/app/(dashboard)/verify-identity/page'
import AccountPage from '@/app/account/page'
import { Sidebar } from '@/components/layout/sidebar'
import { DebugProvider } from '@/lib/debug-context'
import { NetworkProvider } from '@/lib/network-context'
import { apiUrl, azoaError, azoaOk } from '../msw/api'
import { businessVerificationApi } from '../msw/handlers/business-verification'
import { networkApi } from '../msw/handlers/walk-on'
import { renderSliceWithAuth, SLICE_TENANT_ID } from './render-slice'

vi.mock('next/navigation', () => ({
  useRouter: () => ({ replace: vi.fn(), push: vi.fn(), refresh: vi.fn(), back: vi.fn(), prefetch: vi.fn() }),
  usePathname: () => '/overview',
  useSearchParams: () => new URLSearchParams(),
}))

const TENANT_ADMIN_ENTRIES = ['Business verification', 'KYC Provider', 'Payout balance']
const ADMIN_SENTENCE = 'This page is for organization administrators.'

const entry = (name: string) => screen.queryByRole('link', { name, hidden: true })

describe('what each kind of member is offered', () => {
  it('an ordinary member sees no tenant-administration entries; a tenant administrator does', async () => {
    const ordinary = await renderSliceWithAuth(<DebugProvider><Sidebar /></DebugProvider>, { apis: [] })
    await waitFor(() => expect(entry('Wallets')).toBeInTheDocument())
    for (const name of TENANT_ADMIN_ENTRIES) expect(entry(name)).not.toBeInTheDocument()
    ordinary.unmount()

    await renderSliceWithAuth(<DebugProvider><Sidebar /></DebugProvider>, { apis: [], member: { ownerTenantId: SLICE_TENANT_ID } })
    for (const name of TENANT_ADMIN_ENTRIES) expect(await screen.findByRole('link', { name, hidden: true })).toBeInTheDocument()
  })

  it('keeps builder pages in a collapsed group that also holds the debug toggle', async () => {
    await renderSliceWithAuth(<DebugProvider><Sidebar /></DebugProvider>, { apis: [] })
    const group = (await screen.findByText('Builder & Advanced')).closest('details')!
    expect(group).not.toHaveAttribute('open')
    expect(group).toContainElement(screen.getByRole('combobox', { name: 'Toggle debug mode', hidden: true }))
    expect(group).toContainElement(screen.getByRole('link', { name: 'API Keys', hidden: true }))
  })

  it.each([
    { name: 'business verification', page: <BusinessVerificationLayout><BusinessVerificationPage /></BusinessVerificationLayout> },
    { name: 'tenant identity policy', page: <KycLayout><KycPage /></KycLayout> },
    { name: 'tenant payout balance', page: <PayoutBalanceLayout><PayoutBalancePage /></PayoutBalanceLayout> },
  ])('an ordinary member who opens $name gets one sentence and no tenant request', async ({ page }) => {
    const { network } = await renderSliceWithAuth(page, { apis: [] })
    expect(await screen.findByText(ADMIN_SENTENCE)).toBeInTheDocument()
    expect(network.calls.filter((call) => call.path.startsWith('/api/tenant'))).toEqual([])
  })

  it('a tenant administrator who opens business verification gets the page', async () => {
    const api = businessVerificationApi()
    await renderSliceWithAuth(<BusinessVerificationLayout><BusinessVerificationPage /></BusinessVerificationLayout>, { apis: [api], member: { ownerTenantId: SLICE_TENANT_ID } })
    expect(await screen.findByRole('heading', { name: 'Business verification' })).toBeInTheDocument()
    expect(screen.queryByText(ADMIN_SENTENCE)).not.toBeInTheDocument()
  })

  it('the overview never sends an ordinary member to organization verification and names no vendor', async () => {
    const chainInfo = { handlers: [http.get(apiUrl('/api/blockchain/chain-info/:chain'), () => HttpResponse.json(azoaOk({}))), http.get(apiUrl('/api/wallet/chain-info/:chain'), () => HttpResponse.json(azoaOk({})))] }
    await renderSliceWithAuth(
      <NetworkProvider><OverviewPage /></NetworkProvider>,
      { apis: [networkApi({ blockchainMode: 'simulated', defaultNetwork: 'devnet' }), chainInfo] },
    )
    expect(await screen.findByRole('link', { name: /Verify identity/ })).toHaveAttribute('href', '/verify-identity')
    expect(screen.queryByRole('link', { name: /Business verification/ })).not.toBeInTheDocument()
    expect(document.body.textContent).not.toMatch(/Identomat|first-mile|ride-along/i)
  })
})

/** The live node answers 404 `KYC_NOT_FOUND` for a member who has not started. */
describe('a member who has not started identity verification', () => {
  it('sees "not started", not an error, and no vendor name', async () => {
    const notStarted = {
      handlers: [http.get(apiUrl('/api/kyc/status'), () => HttpResponse.json(azoaError('KYC_NOT_FOUND: No KYC submission found for this user.'), { status: 404 }))],
    }
    await renderSliceWithAuth(<VerifyIdentityPage />, { apis: [notStarted] })
    expect(await screen.findByText('You have not started a verification yet.')).toBeInTheDocument()
    expect(screen.queryByText(/could not be read/)).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Start verification' })).toBeInTheDocument()
    expect(document.body.textContent).not.toMatch(/Identomat/i)
  })
})

describe('/account', () => {
  it('shows an empty state when the member has signed in to no site', async () => {
    const memberships = { handlers: [http.get(apiUrl('/connect/account/memberships'), () => HttpResponse.json([]))] }
    await renderSliceWithAuth(<AccountPage />, { apis: [memberships] })
    expect(await screen.findByText('You have not signed in to any site with AZOA yet.')).toBeInTheDocument()
    expect(screen.queryByText('Loading…')).not.toBeInTheDocument()
  })
})
