import { render, screen } from '@testing-library/react'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { azoa } from '@/lib/azoa'
import RegisterPage from './page'

vi.mock('next/navigation', () => ({ useRouter: () => ({ replace: vi.fn() }) }))
vi.mock('@/lib/azoa', () => ({ azoa: { api: { getRegistrationPolicy: vi.fn() } }, isOk: (result: { ok: boolean }) => result.ok }))
vi.mock('@/lib/azoa-auth', () => ({ useAzoaAuth: () => ({ register: vi.fn() }) }))
vi.mock('@/lib/oauth-buttons', () => ({ OAuthProviderButtons: () => null }))
vi.mock('@/components/shared/node-posture', () => ({ TestNetworkNote: () => null }))

const policy = (mode: string | null) =>
  vi.mocked(azoa.api.getRegistrationPolicy).mockResolvedValue((mode ? { ok: true, value: { mode } } : { ok: false, error: {} }) as never)

describe('register page', () => {
  beforeEach(() => { window.history.replaceState({}, '', '/register'); vi.mocked(azoa.api.getRegistrationPolicy).mockReset() })

  it.each([
    ['InviteOnly', '', 'Registration is by invitation', false],
    ['Closed', '#invite=tok', 'Registration is closed', false],
    ['InviteOnly', '#invite=tok', 'Create account', true],
    ['Open', '', 'Create account', true],
    [null, '', 'Create account', true],
  ])('policy %s with hash "%s" shows "%s"', async (mode, hash, heading, hasForm) => {
    window.history.replaceState({}, '', `/register${hash}`)
    policy(mode)
    render(<RegisterPage />)
    expect(await screen.findByRole('heading', { name: heading })).toBeInTheDocument()
    expect(screen.queryByLabelText('Password') !== null).toBe(hasForm)
  })
})
