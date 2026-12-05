import { render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { oidcApi } from '@/components/oidc/oidcApi'
import ConfirmEmailPage from './page'

const replace = vi.fn()
const auth = vi.hoisted(() => ({ value: { isAuthenticated: true, loading: false } }))
vi.mock('@/lib/azoa-auth', () => ({ useAzoaAuth: () => auth.value }))
vi.mock('next/navigation', () => ({ useRouter: () => ({ replace }) }))
vi.mock('@/components/oidc/oidcApi', () => ({ oidcApi: { startEmailProof: vi.fn().mockResolvedValue({ ok: true, value: {} }), confirmEmailProof: vi.fn() } }))

describe('confirm email', () => {
  beforeEach(() => {
    auth.value = { isAuthenticated: true, loading: false }
    vi.mocked(oidcApi.startEmailProof).mockClear()
  })

  it('signed out, offers sign-in and makes no request', async () => {
    auth.value = { isAuthenticated: false, loading: false }
    render(<ConfirmEmailPage />)
    expect(screen.getByRole('heading', { name: 'Sign in to confirm your email' })).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Sign in' })).toHaveAttribute('href', '/login?next=/confirm-email')
    await Promise.resolve()
    expect(oidcApi.startEmailProof).not.toHaveBeenCalled()
  })

  it('sends a code on arrival and enters the app once the code is accepted', async () => {
    vi.mocked(oidcApi.confirmEmailProof).mockResolvedValue({ ok: true, value: {} })
    render(<ConfirmEmailPage />)
    await waitFor(() => expect(oidcApi.startEmailProof).toHaveBeenCalledTimes(1))
    const user = userEvent.setup()
    await user.type(screen.getByLabelText('Code from your email'), '123456')
    await user.click(screen.getByRole('button', { name: 'Confirm' }))
    await waitFor(() => expect(replace).toHaveBeenCalledWith('/overview'))
    expect(oidcApi.confirmEmailProof).toHaveBeenCalledWith('123456')
  })
})
