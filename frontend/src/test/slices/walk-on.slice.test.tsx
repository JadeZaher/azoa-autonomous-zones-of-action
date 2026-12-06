import { type ReactElement } from 'react'
import { screen, waitFor, within } from '@testing-library/react'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import RegisterPage from '@/app/(auth)/register/page'
import TermsPage from '@/app/terms/page'
import DashboardLayout from '@/app/(dashboard)/layout'
import UsersPage from '@/app/(dashboard)/users/page'
import { Sidebar } from '@/components/layout/sidebar'
import { NodePostureProvider } from '@/components/shared/node-posture'
import { readNodePosture } from '@/lib/node-posture'
import { pageNavigation } from '@/lib/page-navigation'
import { DebugProvider } from '@/lib/debug-context'
import { NetworkProvider } from '@/lib/network-context'
import { SLICE_API_ORIGIN } from '../msw/api'
import { networkApi, registrationApi, type NetworkAnswer, type RegistrationAnswer } from '../msw/handlers/walk-on'
import { renderSlice, renderSliceWithAuth } from './render-slice'
import { currentNetwork } from './lifecycle'

const navigation = vi.hoisted(() => ({
  router: { replace: vi.fn(), push: vi.fn(), refresh: vi.fn(), back: vi.fn(), prefetch: vi.fn() },
  pathname: '/',
}))
vi.mock('next/navigation', () => ({
  useRouter: () => navigation.router,
  usePathname: () => navigation.pathname,
  useSearchParams: () => new URLSearchParams(),
}))

const TEST_BANNER = 'Test network — nothing here has real value. Accounts and balances may be reset.'
const UNAVAILABLE_BANNER = 'Network status unavailable — do not treat anything here as real until it is confirmed.'

/** Mounts `page` the way the root layout does: node posture read from the (faked) node, providers around the page. */
async function openOnNode(page: ReactElement, node: NetworkAnswer, options: { signedIn: boolean; apis?: Parameters<typeof renderSlice>[1]['apis'] }) {
  const network = networkApi(node)
  currentNetwork().use(...network.handlers)
  const posture = await readNodePosture(SLICE_API_ORIGIN)
  const tree = (
    <NetworkProvider>
      <DebugProvider>
        <NodePostureProvider posture={posture}>{page}</NodePostureProvider>
      </DebugProvider>
    </NetworkProvider>
  )
  const apis = options.apis ?? []
  return options.signedIn
    ? renderSliceWithAuth(tree, { apis })
    : renderSliceWithAuth(tree, { apis, session: 'anonymous' })
}

beforeEach(() => {
  navigation.router.replace.mockClear()
  navigation.pathname = '/'
})

const banner = () => screen.queryByRole('region', { name: 'Network status' })

describe('network status marker', () => {
  it('a simulated node is marked on a public page, a signed-in page and the sign-up page', async () => {
    const simulated: NetworkAnswer = { blockchainMode: 'simulated', defaultNetwork: 'devnet' }

    const publicPage = await openOnNode(<TermsPage />, simulated, { signedIn: false })
    expect(within(banner()!).getByText(TEST_BANNER)).toBeInTheDocument()
    publicPage.unmount()

    navigation.pathname = '/users'
    const signedInPage = await openOnNode(
      <DashboardLayout><UsersPage /></DashboardLayout>,
      simulated,
      { signedIn: true, apis: [{ handlers: [] }] },
    )
    expect(await screen.findByRole('heading', { name: /users|profile|account/i })).toBeInTheDocument()
    expect(within(banner()!).getByText(TEST_BANNER)).toBeInTheDocument()
    signedInPage.unmount()

    const registration = registrationApi({ kind: 'created' })
    await openOnNode(<RegisterPage />, simulated, { signedIn: false, apis: [registration] })
    // The page's provider discovery must be answered before the test ends, or it lands after handlers reset.
    await waitFor(() => expect(currentNetwork().calls.map((call) => call.path)).toContain('/auth/oauth/providers'))
    expect(within(banner()!).getByText(TEST_BANNER)).toBeInTheDocument()
    expect(screen.getByText('Your account and anything in it may be reset.')).toBeInTheDocument()
  })

  it.each<{ name: string; node: NetworkAnswer; expected: 'test' | 'unavailable' | 'none' }>([
    { name: 'live chain on devnet', node: { blockchainMode: 'live', defaultNetwork: 'devnet' }, expected: 'test' },
    { name: 'live chain on testnet', node: { blockchainMode: 'live', defaultNetwork: 'testnet' }, expected: 'test' },
    { name: 'simulated even on mainnet', node: { blockchainMode: 'simulated', defaultNetwork: 'mainnet' }, expected: 'test' },
    { name: 'live chain on mainnet is real value', node: { blockchainMode: 'live', defaultNetwork: 'mainnet' }, expected: 'none' },
    { name: 'a node that does not say its mode', node: { defaultNetwork: 'mainnet' }, expected: 'unavailable' },
    { name: 'the read fails', node: 'unavailable', expected: 'unavailable' },
  ])('$name', async ({ node, expected }) => {
    await openOnNode(<TermsPage />, node, { signedIn: false })
    if (expected === 'none') expect(banner()).not.toBeInTheDocument()
    else expect(within(banner()!).getByText(expected === 'test' ? TEST_BANNER : UNAVAILABLE_BANNER)).toBeInTheDocument()
  })

  it('stays on screen: it offers no way to dismiss it', async () => {
    await openOnNode(<TermsPage />, { blockchainMode: 'simulated', defaultNetwork: 'devnet' }, { signedIn: false })
    expect(within(banner()!).queryByRole('button')).not.toBeInTheDocument()
  })
})

describe('landing entry points', () => {
  it('offers sign up and sign in from the header', async () => {
    const page = await openOnNode(<TermsPage />, { blockchainMode: 'simulated', defaultNetwork: 'devnet' }, { signedIn: false })
    // Phone-width viewports (the Chromium project) keep the header links behind the menu button.
    const menuButton = screen.queryByRole('button', { name: 'Menu' })
    if (menuButton) await page.user.click(menuButton)
    for (const link of screen.getAllByRole('link', { name: 'SIGN UP' })) expect(link).toHaveAttribute('href', '/register')
    for (const link of screen.getAllByRole('link', { name: 'SIGN IN' })) expect(link).toHaveAttribute('href', '/login')
    expect(screen.getAllByRole('link', { name: 'SIGN UP' }).length).toBeGreaterThan(0)
  })
})

describe('sign-up', () => {
  const node: NetworkAnswer = { blockchainMode: 'simulated', defaultNetwork: 'devnet' }

  async function fillAndSubmit(registration: ReturnType<typeof registrationApi>, values = { username: 'new-member', email: 'new-member@example.invalid', password: 'Passw0rdok' }) {
    const page = await openOnNode(<RegisterPage />, node, { signedIn: false, apis: [registration] })
    await page.user.type(screen.getByLabelText('Username'), values.username)
    await page.user.type(screen.getByLabelText('Email'), values.email)
    await page.user.type(screen.getByLabelText('Password'), values.password)
    await page.user.click(screen.getByRole('button', { name: /Create account/ }))
    return page
  }

  it('states the password rule before the person types, then lands on the overview signed in', async () => {
    const registration = registrationApi({ kind: 'created' })
    const page = await fillAndSubmit(registration)

    expect(screen.getByLabelText('Password')).toHaveAccessibleDescription(/8 characters.*uppercase.*lowercase.*digit/)
    await waitFor(() => expect(navigation.router.replace).toHaveBeenCalledWith('/overview'))
    expect(registration.registered).toEqual([{ username: 'new-member', email: 'new-member@example.invalid' }])
    // The new member's first reads (profile, then an empty wallet list) are part of landing signed in.
    await waitFor(() => expect(page.network.calls.some((call) => call.path.startsWith('/api/wallet'))).toBe(true))
  })

  it('fixes obvious mistakes in plain words without sending anything', async () => {
    const registration = registrationApi({ kind: 'created' })
    await fillAndSubmit(registration, { username: 'ab', email: 'new-member@example.invalid', password: 'Passw0rdok' })

    expect(await screen.findByRole('alert')).toHaveTextContent('Choose a username: 3 to 50 letters, numbers, underscores or hyphens.')
    expect(registration.registered).toEqual([])
  })

  it.each<{ name: string; answer: RegistrationAnswer; sentence: string }>([
    { name: 'sign-ups closed on this node', answer: { kind: 'closed' }, sentence: 'Sign-ups are closed on this node. Ask the node operator for an account.' },
    { name: 'email or username already taken', answer: { kind: 'duplicate' }, sentence: 'That email or username is already taken. Try signing in, or choose a different one.' },
    { name: 'server rejects the password', answer: { kind: 'validation', errors: { Password: ['Password must contain a digit.'] } }, sentence: 'Choose a stronger password. At least 8 characters, with an uppercase letter, a lowercase letter and a digit.' },
    { name: 'server rejects the email', answer: { kind: 'validation', errors: { Email: ["'Email' is not a valid email address."] } }, sentence: 'Enter a valid email address, like you@example.com.' },
    { name: 'server rejects the username', answer: { kind: 'validation', errors: { Username: ['Username must be 3-50 characters long and contain only letters, numbers, underscores, or hyphens.'] } }, sentence: 'Choose a different username: 3 to 50 letters, numbers, underscores or hyphens.' },
    { name: 'server error', answer: { kind: 'server-error' }, sentence: 'The node had a problem creating your account. Try again in a moment.' },
    { name: 'node unreachable', answer: { kind: 'unreachable' }, sentence: 'We could not reach the node. Check your connection and try again.' },
  ])('says "$sentence" when $name', async ({ answer, sentence }) => {
    await fillAndSubmit(registrationApi(answer))

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent(sentence)
    expect(alert.textContent).not.toMatch(/HTTP|\/api\/|\{|Error:/)
    expect(navigation.router.replace).not.toHaveBeenCalledWith('/overview')
  })
})

describe('navigation for a normal member', () => {
  it('lists nothing from the operator console or admin area', async () => {
    navigation.pathname = '/overview'
    await renderSlice(<DebugProvider><Sidebar /></DebugProvider>, { apis: [] })

    const hrefs = screen.getAllByRole('link').map((link) => link.getAttribute('href') ?? '')
    expect(hrefs).toContain('/overview')
    expect(hrefs.filter((href) => href.startsWith('/operator') || href.startsWith('/admin'))).toEqual([])
    for (const name of ['Key Rotation', 'Saga Console', 'Cash-outs', 'Node Economic Rules', 'Tests']) {
      expect(screen.queryByRole('link', { name })).not.toBeInTheDocument()
    }
  })

  it('sends a signed-out visitor to sign in and brings them back to the page they asked for', async () => {
    navigation.pathname = '/wallets'
    const fullNavigation = vi.spyOn(pageNavigation, 'replace').mockImplementation(() => {})
    await openOnNode(<DashboardLayout><p>wallets</p></DashboardLayout>, { blockchainMode: 'simulated', defaultNetwork: 'devnet' }, { signedIn: false })

    // A full navigation, so the sign-in page is served with its own runtime config; never a client-side hop that inherits this one's.
    await waitFor(() => expect(fullNavigation).toHaveBeenCalledWith(expect.stringMatching(/^\/login\?returnTo=%2Fwallets(%3F|$)/))) // browser mode serves the page with its own ?sessionId query, which returnTo rightly keeps
    expect(navigation.router.replace).not.toHaveBeenCalledWith(expect.stringContaining('/login'))
  })
})
