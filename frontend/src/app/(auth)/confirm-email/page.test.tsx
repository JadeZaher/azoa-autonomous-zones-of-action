import { render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { oidcApi } from '@/components/oidc/oidcApi'
import ConfirmEmailPage from './page'

const replace = vi.fn()
vi.mock('next/navigation', () => ({ useRouter: () => ({ replace }) }))
vi.mock('@/components/oidc/oidcApi', () => ({ oidcApi: { startEmailProof: vi.fn().mockResolvedValue({ ok: true, value: {} }), confirmEmailProof: vi.fn() } }))

describe('confirm email', () => {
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
