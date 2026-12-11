import { StrictMode } from 'react'
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { pageNavigation } from '@/lib/page-navigation'
import { MemberHandoff } from './member-handoff'

const requestId = '11111111-1111-4111-8111-111111111111'
const targetUserId = '22222222-2222-4222-8222-222222222222'

const mockState = vi.hoisted(() => ({
  restore: vi.fn(),
  acceptAuthenticationToken: vi.fn(),
  previewMemberHandoff: vi.fn(),
  claimWalletOwnership: vi.fn(),
  loginClaimedMember: vi.fn(),
}))

vi.mock('@/lib/azoa', () => ({
  azoa: {
    session: {
      restore: mockState.restore,
      acceptAuthenticationToken: mockState.acceptAuthenticationToken,
    },
    api: {
      previewMemberHandoff: mockState.previewMemberHandoff,
      claimWalletOwnership: mockState.claimWalletOwnership,
      loginClaimedMember: mockState.loginClaimedMember,
    },
  },
}))

const baseDescriptor = {
  requestId,
  targetUserId,
  tenantName: 'ArdaNova',
  ownership: 'custodial',
  scopes: ['kyc:read'],
  status: 'pending',
  grantExpiresAt: '2027-01-01T00:00:00.000Z',
  expiresAt: '2027-01-01T00:00:00.000Z',
  returnUrl: 'https://ardanova.com/portfolio',
}

beforeEach(() => {
  vi.resetAllMocks()
  mockState.restore.mockResolvedValue(undefined)
  mockState.previewMemberHandoff.mockResolvedValue({ ok: true, value: baseDescriptor })
  window.history.replaceState(
    null,
    '',
    `/claim#requestId=${requestId}&targetUserId=${targetUserId}&token=claim-secret-tok`,
  )
})

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
  window.history.replaceState(null, '', '/')
})

describe('MemberHandoff claim navigation', () => {
  it('strips the fragment on mount and navigates to /consent#requestId=... via pageNavigation.replace on claim', async () => {
    mockState.claimWalletOwnership.mockResolvedValue({ ok: true, value: { token: 'claimed-jwt' } })
    mockState.acceptAuthenticationToken.mockResolvedValue(undefined)
    const replaceSpy = vi.spyOn(pageNavigation, 'replace').mockImplementation(() => {})

    render(<MemberHandoff claim />)

    await waitFor(() => expect(mockState.previewMemberHandoff).toHaveBeenCalledWith(requestId, 'claim-secret-tok'))
    expect(window.location.hash).toBe('')

    fireEvent.change(screen.getByLabelText('Password'), { target: { value: 'correct-horse-battery-staple' } })
    fireEvent.click(screen.getByRole('button', { name: 'Claim account' }))

    await waitFor(() =>
      expect(replaceSpy).toHaveBeenCalledWith(`/consent#requestId=${encodeURIComponent(requestId)}`),
    )
    expect(mockState.acceptAuthenticationToken).toHaveBeenCalledWith('claimed-jwt', targetUserId)
  })

  it('shows an error alert and does not navigate when claim and fallback sign-in both fail', async () => {
    mockState.claimWalletOwnership.mockResolvedValue({ ok: false, error: { message: 'Rejected' } })
    mockState.loginClaimedMember.mockResolvedValue({ ok: false, error: { message: 'Invalid credentials' } })
    const replaceSpy = vi.spyOn(pageNavigation, 'replace').mockImplementation(() => {})

    render(<MemberHandoff claim />)

    await waitFor(() => expect(mockState.previewMemberHandoff).toHaveBeenCalledTimes(1))
    fireEvent.change(screen.getByLabelText('Password'), { target: { value: 'wrong-password-long-enough' } })
    fireEvent.click(screen.getByRole('button', { name: 'Claim account' }))

    const alert = await screen.findByRole('alert')
    expect(alert.textContent).toContain('The account could not be confirmed')
    expect(replaceSpy).not.toHaveBeenCalled()
  })

  it('preserves the consumed fragment across React StrictMode double-effect cleanup before microtask flush', async () => {
    render(
      <StrictMode>
        <MemberHandoff claim />
      </StrictMode>,
    )

    await waitFor(() => expect(mockState.previewMemberHandoff).toHaveBeenCalledWith(requestId, 'claim-secret-tok'))
    expect(window.location.hash).toBe('')
  })
})
