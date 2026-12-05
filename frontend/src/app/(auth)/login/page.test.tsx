import { render, screen } from '@testing-library/react'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { azoa } from '@/lib/azoa'
import LoginPage from './page'

vi.mock('next/navigation', () => ({ useRouter: () => ({ replace: vi.fn() }) }))
vi.mock('@/lib/azoa', () => ({ azoa: { api: { getRegistrationPolicy: vi.fn() } }, isOk: (result: { ok: boolean }) => result.ok }))
vi.mock('@/lib/azoa-auth', () => ({ useAzoaAuth: () => ({ login: vi.fn() }) }))
vi.mock('@/lib/oauth-buttons', () => ({ OAuthProviderButtons: () => null }))

const policy = (mode: string | null) =>
  vi.mocked(azoa.api.getRegistrationPolicy).mockResolvedValue((mode ? { ok: true, value: { mode } } : { ok: false, error: {} }) as never)

describe('login page registration prompt', () => {
  beforeEach(() => vi.mocked(azoa.api.getRegistrationPolicy).mockReset())

  it.each([
    ['Open', 'link'],
    [null, 'link'],
    ['InviteOnly', 'text'],
    ['Closed', 'nothing'],
  ])('policy %s shows %s', async (mode, shown) => {
    policy(mode)
    render(<LoginPage />)
    await screen.findByRole('button', { name: /Sign in/ })
    await vi.waitFor(() => expect(azoa.api.getRegistrationPolicy).toHaveBeenCalled())
    await new Promise((resolve) => setTimeout(resolve, 0))
    expect(screen.queryByRole('link', { name: 'Create one' }) !== null).toBe(shown === 'link')
    expect(screen.queryByText('Registration is by invitation') !== null).toBe(shown === 'text')
  })
})
