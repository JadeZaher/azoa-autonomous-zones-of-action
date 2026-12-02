import { screen } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import DevKitPairPage from '@/app/(dashboard)/devkit-pair/page'
import { devKitPairingApi } from '../msw/handlers/devkit'
import { renderSlice } from './render-slice'

// A link that carries a code: the page must behave as if the query string were empty.
vi.mock('next/navigation', () => ({
  useRouter: () => ({ push: vi.fn(), replace: vi.fn() }),
  usePathname: () => '/devkit-pair',
  useSearchParams: () => new URLSearchParams('code=ABCDEFGH'),
}))

const waiting = { code: 'ABCDEFGH', clientName: 'Claude Code' }

describe('approving a coding tool sign-in', () => {
  it('ignores ?code= in the link: the field starts empty and nothing is looked up until the member types', async () => {
    window.history.replaceState(null, '', '/devkit-pair?code=ABCDEFGH')
    const api = devKitPairingApi(waiting)
    await renderSlice(<DevKitPairPage />, { apis: [api] })

    expect(screen.getByLabelText('Code from your tool')).toHaveValue('')
    expect(screen.getByRole('button', { name: 'Continue' })).toBeDisabled()
    expect(api.lookups).toEqual([])
    window.history.replaceState(null, '', '/')
  })

  it('types a loosely formatted code, reviews the request, approves, and is pointed at the keys page', async () => {
    const api = devKitPairingApi({ ...waiting, clientName: '<b>Evil</b> tool', requestedFrom: '203.0.113.x', keyLifetimeDays: 9 })
    const { user } = await renderSlice(<DevKitPairPage />, { apis: [api] })

    await user.type(screen.getByLabelText('Code from your tool'), 'abcd-efgh')
    await user.click(screen.getByRole('button', { name: 'Continue' }))

    // The tool's name is untrusted: it shows as literal text, never as markup.
    expect(await screen.findByRole('heading', { name: '<b>Evil</b> tool wants to sign in as you' })).toBeInTheDocument()
    expect(document.querySelector('b')).toBeNull()
    expect(api.lookups).toEqual(['ABCDEFGH'])
    expect(screen.getByText('Create, edit and publish workflows as you')).toBeInTheDocument()
    expect(screen.getByText('203.0.113.x')).toBeInTheDocument()
    expect(screen.getByText('9 days, test network only')).toBeInTheDocument()
    expect(screen.getByText('Approve only if you just started this sign-in yourself.')).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Approve' }))

    expect(await screen.findByText(/Return to your tool/)).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Manage or revoke its key' })).toHaveAttribute('href', '/api-keys')
    expect(api.decisions).toEqual([{ action: 'approve', code: 'ABCDEFGH' }])
  })

  it('denies a request and says nothing was signed in', async () => {
    const api = devKitPairingApi(waiting)
    const { user } = await renderSlice(<DevKitPairPage />, { apis: [api] })

    await user.type(screen.getByLabelText('Code from your tool'), 'ABCDEFGH')
    await user.click(screen.getByRole('button', { name: 'Continue' }))
    await user.click(await screen.findByRole('button', { name: 'Deny' }))

    expect(await screen.findByText(/Nothing was signed in/)).toBeInTheDocument()
    expect(api.decisions).toEqual([{ action: 'deny', code: 'ABCDEFGH' }])
  })

  it('a wrong code shows a plain message and keeps the member on the code field', async () => {
    const { user } = await renderSlice(<DevKitPairPage />, { apis: [devKitPairingApi(waiting)] })

    await user.type(screen.getByLabelText('Code from your tool'), 'ZZZZZZZZ')
    await user.click(screen.getByRole('button', { name: 'Continue' }))

    expect(await screen.findByRole('alert')).toHaveTextContent('No waiting sign-in matches that code')
    expect(screen.getByLabelText('Code from your tool')).toBeInTheDocument()
  })

  it('over the wrong-code limit, the member is told when to try again', async () => {
    const { user } = await renderSlice(<DevKitPairPage />, { apis: [devKitPairingApi({ ...waiting, lockedOut: true })] })

    await user.type(screen.getByLabelText('Code from your tool'), 'ABCDEFGH')
    await user.click(screen.getByRole('button', { name: 'Continue' }))

    expect(await screen.findByRole('alert')).toHaveTextContent('Too many wrong codes. Try again in a few minutes.')
  })

  it('without developer access, approving is refused and the member is sent to request it', async () => {
    const api = devKitPairingApi({ ...waiting, withoutDeveloperAccess: true })
    const { user } = await renderSlice(<DevKitPairPage />, { apis: [api] })

    await user.type(screen.getByLabelText('Code from your tool'), 'ABCDEFGH')
    await user.click(screen.getByRole('button', { name: 'Continue' }))
    await user.click(await screen.findByRole('button', { name: 'Approve' }))

    expect(await screen.findByRole('alert')).toHaveTextContent('needs developer access')
    expect(screen.getByRole('link', { name: 'Request developer access' })).toHaveAttribute('href', '/developer-access')
    expect(screen.getByRole('button', { name: 'Deny' })).toBeEnabled()
    expect(api.decisions).toEqual([])
  })
})
