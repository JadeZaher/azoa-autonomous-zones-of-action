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
import { kycApi } from '../msw/handlers/kyc'
import { networkApi } from '../msw/handlers/walk-on'
import { NodePostureProvider } from '@/components/shared/node-posture'
import { renderSliceWithAuth } from './render-slice'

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

    await renderSliceWithAuth(<DebugProvider><Sidebar /></DebugProvider>, { apis: [], member: { tenantAdministrator: true } })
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
    await renderSliceWithAuth(<BusinessVerificationLayout><BusinessVerificationPage /></BusinessVerificationLayout>, { apis: [api], member: { tenantAdministrator: true } })
    expect(await screen.findByRole('heading', { name: 'Business verification' })).toBeInTheDocument()
    // The page's reads have finished once its action is enabled again.
    await waitFor(() => expect(screen.getByRole('button', { name: 'Start verification' })).toBeEnabled())
    expect(screen.queryByText(ADMIN_SENTENCE)).not.toBeInTheDocument()
  })

  it('the overview never sends an ordinary member to organization verification and names no vendor', async () => {
    const chainInfo = { handlers: [http.get(apiUrl('/api/blockchain/chain-info/:chain'), () => HttpResponse.json(azoaOk({}))), http.get(apiUrl('/api/wallet/chain-info/:chain'), () => HttpResponse.json(azoaOk({})))] }
    await renderSliceWithAuth(
      <NetworkProvider><OverviewPage /></NetworkProvider>,
      { apis: [kycApi(), networkApi({ blockchainMode: 'simulated', defaultNetwork: 'devnet' }), chainInfo] },
    )
    expect(await screen.findByRole('link', { name: /Verify identity/ })).toHaveAttribute('href', '/verify-identity')
    // Both chain-status cards have finished loading, so no request outlives the test.
    await waitFor(() => expect(screen.getAllByRole('region', { name: /network status/ })).toHaveLength(2), { timeout: 10_000 })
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
    await renderSliceWithAuth(<VerifyIdentityPage />, { apis: [notStarted, kycApi()] })
    expect(await screen.findByText('You have not started a verification yet.')).toBeInTheDocument()
    expect(screen.queryByText(/could not be read/)).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Start verification' })).toBeInTheDocument()
    expect(document.body.textContent).not.toMatch(/Identomat/i)
  })
})

describe('identity verification on this node', () => {
  it('says so and disables the action when the node has no identity provider', async () => {
    await renderSliceWithAuth(<VerifyIdentityPage />, { apis: [kycApi({ providerAvailable: false })] })
    expect(await screen.findByText("Identity verification isn't available on this node yet.")).toBeInTheDocument()
    await waitFor(() => expect(screen.getByRole('button', { name: 'Start verification' })).toBeDisabled())
  })

  it('keeps the action enabled when the provider is ready', async () => {
    await renderSliceWithAuth(<VerifyIdentityPage />, { apis: [kycApi()] })
    await waitFor(() => expect(screen.getByRole('button', { name: 'Start verification' })).toBeEnabled())
    expect(screen.queryByText(/isn't available on this node/)).not.toBeInTheDocument()
  })

  it('shows an operator attestation as "Verified (test)" with the Test tag, on the page and the overview', async () => {
    const api = kycApi({ operatorAttested: true })
    const page = await renderSliceWithAuth(<NodePostureProvider posture="test"><VerifyIdentityPage /></NodePostureProvider>, { apis: [api] })
    expect(await screen.findByText('Verified (test)')).toBeInTheDocument()
    expect(screen.getByText('Test')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Start verification/ })).not.toBeInTheDocument()
    page.unmount()

    const chainInfo = { handlers: [http.get(apiUrl('/api/wallet/chain-info/:chain'), () => HttpResponse.json(azoaOk({})))] }
    await renderSliceWithAuth(
      <NodePostureProvider posture="test"><NetworkProvider><OverviewPage /></NetworkProvider></NodePostureProvider>,
      { apis: [kycApi({ operatorAttested: true }), networkApi({ blockchainMode: 'simulated', defaultNetwork: 'devnet' }), chainInfo] },
    )
    expect(await screen.findByText(/Verified \(test\)/)).toBeInTheDocument()
    expect(screen.queryByRole('link', { name: /^Verify identity/ })).not.toBeInTheDocument()
  })

  it('uses no hosted-session jargon', async () => {
    await renderSliceWithAuth(<VerifyIdentityPage />, { apis: [kycApi()] })
    await screen.findByText('You have not started a verification yet.')
    expect(document.body.textContent).not.toMatch(/hosted partner|hosted session|hosted link|hosted check/i)
  })
})

describe('/account', () => {
  it('shows an empty state when the member has signed in to no site', async () => {
    const memberships = { handlers: [
      http.get(apiUrl('/connect/account/memberships'), () => HttpResponse.json([])),
      http.get(apiUrl('/connect/account/connectors'), () => HttpResponse.json([])),
      http.get(apiUrl('/api/approvals/preauthorisations'), () => HttpResponse.json([])),
    ] }
    await renderSliceWithAuth(<AccountPage />, { apis: [memberships] })
    expect(await screen.findByText('You have not signed in to any site with AZOA yet.')).toBeInTheDocument()
    expect(screen.queryByText('Loading…')).not.toBeInTheDocument()
  })
})
