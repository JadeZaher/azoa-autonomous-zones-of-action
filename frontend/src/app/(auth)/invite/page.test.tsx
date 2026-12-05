import { render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { azoa } from '@/lib/azoa'
import InvitePage from './page'

const replace = vi.fn()
const registerMock = vi.hoisted(() => vi.fn())
vi.mock('next/navigation', () => ({ useRouter: () => ({ replace }) }))
vi.mock('@/lib/azoa', () => ({ azoa: { api: { previewInvitation: vi.fn() } }, isOk: (result: { ok: boolean }) => result.ok }))
vi.mock('@/lib/azoa-auth', () => ({ useAzoaAuth: () => ({ register: registerMock }) }))
vi.mock('@/lib/oauth-buttons', () => ({ OAuthProviderButtons: () => null }))
vi.mock('@/components/shared/node-posture', () => ({ TestNetworkNote: () => null }))

const preview = { kind: 'dapp-builder', emailBound: true, emailHint: 'a***@e******.com', displayName: null, nodeAdminRole: null, verified: true, expiresAt: '2026-12-08T00:00:00Z' }

describe('invite page', () => {
  beforeEach(() => { window.history.replaceState({}, '', '/invite#tok'); vi.mocked(azoa.api.previewInvitation).mockReset(); registerMock.mockReset(); replace.mockReset() })

  it('treats a missing fragment as an invalid link without calling preview', async () => {
    window.history.replaceState({}, '', '/invite')
    render(<InvitePage />)
    expect(await screen.findByText('This invite link is no longer valid')).toBeInTheDocument()
    expect(azoa.api.previewInvitation).not.toHaveBeenCalled()
  })

  it('previews the token read from the fragment', async () => {
    vi.mocked(azoa.api.previewInvitation).mockResolvedValue({ ok: true, value: { ...preview, emailBound: false, emailHint: null } } as never)
    render(<InvitePage />)
    expect(await screen.findByRole('button', { name: /create account/i })).toBeInTheDocument()
    expect(azoa.api.previewInvitation).toHaveBeenCalledWith('tok')
  })

  it('says the link is no longer valid when the preview refuses it', async () => {
    vi.mocked(azoa.api.previewInvitation).mockResolvedValue({ ok: false, error: { serverCode: 'INVITATION_INVALID' } } as never)
    render(<InvitePage />)
    expect(await screen.findByText('This invite link is no longer valid')).toBeInTheDocument()
  })

  it('says it cannot reach AZOA, not that the link is invalid, when the API is unreachable or unconfigured', async () => {
    vi.mocked(azoa.api.previewInvitation).mockResolvedValue({ ok: false, error: { status: 404 } } as never)
    const view = render(<InvitePage />)
    expect(await screen.findByText("Can't reach AZOA right now")).toBeInTheDocument()
    view.unmount()

    vi.stubEnv('NODE_ENV', 'production')
    vi.mocked(azoa.api.previewInvitation).mockClear()
    render(<InvitePage />)
    expect(await screen.findByText("Can't reach AZOA right now")).toBeInTheDocument()
    expect(azoa.api.previewInvitation).not.toHaveBeenCalled()
    vi.unstubAllEnvs()
  })

  async function fillAndSubmit() {
    const user = userEvent.setup()
    await user.type(screen.getByLabelText('Username'), 'ada_l')
    await user.type(screen.getByLabelText('Email'), 'ada@example.com')
    await user.type(screen.getByLabelText('Password'), 'Abcdefg1')
    await user.click(screen.getByRole('button', { name: /create account/i }))
  }

  it('sends an email-bound registrant to confirm the mailbox, an unbound one straight in', async () => {
    registerMock.mockResolvedValue({ success: true })
    vi.mocked(azoa.api.previewInvitation).mockResolvedValue({ ok: true, value: preview } as never)
    const bound = render(<InvitePage />)
    await screen.findByText('This invite is for a***@e******.com')
    await fillAndSubmit()
    await waitFor(() => expect(replace).toHaveBeenCalledWith('/confirm-email'))
    expect(registerMock).toHaveBeenCalledWith(expect.objectContaining({ inviteToken: 'tok' }))
    bound.unmount()

    replace.mockReset()
    vi.mocked(azoa.api.previewInvitation).mockResolvedValue({ ok: true, value: { ...preview, emailBound: false, emailHint: null } } as never)
    render(<InvitePage />)
    await screen.findByRole('button', { name: /create account/i })
    await fillAndSubmit()
    await waitFor(() => expect(replace).toHaveBeenCalledWith('/overview'))
  })

  it('hints the bound email without prefilling it, and a mismatch keeps the form', async () => {
    registerMock.mockResolvedValue({ success: false, code: 'INVITATION_INVALID', error: 'x' })
    vi.mocked(azoa.api.previewInvitation).mockResolvedValue({ ok: true, value: preview } as never)
    render(<InvitePage />)
    expect(await screen.findByText('This invite is for a***@e******.com')).toBeInTheDocument()
    const email = screen.getByLabelText('Email')
    expect(email).toHaveValue('')
    expect(email).not.toHaveAttribute('readonly')

    const user = userEvent.setup()
    await user.type(screen.getByLabelText('Username'), 'ada_l')
    await user.type(email, 'wrong@example.com')
    await user.type(screen.getByLabelText('Password'), 'Abcdefg1')
    await user.click(screen.getByRole('button', { name: /create account/i }))
    expect(await screen.findByRole('alert')).toHaveTextContent("That email doesn't match this invite.")
    expect(screen.queryByText('This invite link is no longer valid')).not.toBeInTheDocument()
  })
})
