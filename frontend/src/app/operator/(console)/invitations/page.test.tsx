import { render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { operatorRequest } from '@/lib/operator-client'
import { resolveConsoleRoute } from '@/lib/operator-routes'
import OperatorInvitationsPage from './page'

vi.mock('@/lib/operator-client', () => ({
  operatorRequest: vi.fn(),
  OperatorRequestError: class extends Error {},
}))

const row = {
  id: '11111111-1111-1111-1111-111111111111', kind: 'dapp-builder', email: 'ada@example.com', displayName: null, nodeAdminRole: null,
  verified: true, status: 'pending', createdAt: '2026-12-01T00:00:00Z', expiresAt: '2026-12-08T00:00:00Z', createdBy: 'root',
}

describe('operator invitations', () => {
  beforeEach(() => {
    vi.mocked(operatorRequest).mockReset()
  })

  it('says so on the form and the row when no admin can activate a platform-admin enrolment', async () => {
    const adminRow = { ...row, kind: 'node-admin', email: null, nodeAdminRole: 'auditor', verified: false }
    vi.mocked(operatorRequest).mockResolvedValue({ items: [adminRow], activationAvailable: false })
    render(<OperatorInvitationsPage />)
    const user = userEvent.setup()
    const notice = 'No admin can activate this yet: the node has no root key.'

    expect(await screen.findByText(notice)).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Create invite' }))
    expect(screen.getAllByText(notice)).toHaveLength(1)
    await user.selectOptions(screen.getByLabelText('Kind'), 'node-admin')
    expect(screen.getAllByText(notice)).toHaveLength(2)
  })

  it('shows the invite link once after creating, and not after the list reloads', async () => {
    vi.mocked(operatorRequest).mockImplementation(async (path, init) => {
      if (init?.method === 'POST') return { ...row, token: 'tok', inviteUrl: 'https://node.test/invite/tok' }
      return { items: [row] }
    })
    render(<OperatorInvitationsPage />)
    const user = userEvent.setup()

    await user.click(await screen.findByRole('button', { name: 'Create invite' }))
    expect(screen.getByText('Skips identity verification, including for real-value actions')).toBeInTheDocument()
    await user.click(screen.getAllByRole('button', { name: 'Create invite' }).at(-1)!)

    expect(await screen.findByDisplayValue('https://node.test/invite/tok')).toBeInTheDocument()
    expect(screen.getByText('This link will not be shown again.')).toBeInTheDocument()
    expect(vi.mocked(operatorRequest)).toHaveBeenCalledWith('invitations', expect.objectContaining({ method: 'POST', body: expect.objectContaining({ kind: 'dapp-builder', verified: true, expiresInHours: 168 }) }))

    await user.click(screen.getByRole('button', { name: 'Done' }))
    await waitFor(() => expect(screen.queryByDisplayValue('https://node.test/invite/tok')).not.toBeInTheDocument())
  })
})

describe('operator invitations form defaults', () => {
  it('names the admin grant before submit, then reopens on Dapp builder after an admin invite', async () => {
    vi.mocked(operatorRequest).mockImplementation(async (_path, init) =>
      init?.method === 'POST' ? { ...row, kind: 'node-admin', token: 'tok', inviteUrl: 'https://node.test/invite/tok' } : { items: [] })
    render(<OperatorInvitationsPage />)
    const user = userEvent.setup()

    await user.click(await screen.findByRole('button', { name: 'Create invite' }))
    await user.selectOptions(screen.getByLabelText('Kind'), 'node-admin')
    await user.type(screen.getByLabelText('Email (optional)'), 'ada@example.com')
    expect(screen.getByText('Grants platform admin access with the governance role.')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Create admin invite' }))
    await user.click(await screen.findByRole('button', { name: 'Done' }))

    await user.click(screen.getByRole('button', { name: 'Create invite' }))
    expect(screen.getByLabelText('Kind')).toHaveValue('dapp-builder')
    expect(screen.getByLabelText('Email (optional)')).toHaveValue('')
  })

  it('also resets when the form is cancelled and reopened', async () => {
    vi.mocked(operatorRequest).mockResolvedValue({ items: [] })
    render(<OperatorInvitationsPage />)
    const user = userEvent.setup()
    await user.click(await screen.findByRole('button', { name: 'Create invite' }))
    await user.selectOptions(screen.getByLabelText('Kind'), 'node-admin')
    await user.click(screen.getByRole('button', { name: 'Cancel' }))
    await user.click(screen.getByRole('button', { name: 'Create invite' }))
    expect(screen.getByLabelText('Kind')).toHaveValue('dapp-builder')
  })
})

describe('operator invitations refusal', () => {
  it('shows the API refusal on the form and keeps it open', async () => {
    vi.mocked(operatorRequest).mockImplementation(async (_path, init) => {
      if (init?.method === 'POST') throw new Error('You cannot invite an admin into permissions you do not hold.')
      return { items: [] }
    })
    render(<OperatorInvitationsPage />)
    const user = userEvent.setup()
    await user.click(await screen.findByRole('button', { name: 'Create invite' }))
    await user.click(screen.getAllByRole('button', { name: 'Create invite' }).at(-1)!)
    expect(await screen.findByRole('alert')).toHaveTextContent('You cannot invite an admin into permissions you do not hold.')
    expect(screen.getByLabelText('Kind')).toBeInTheDocument()
  })
})

describe('invitation console allowlist', () => {
  it('admits a role-bound admin invite and refuses node-owner', () => {
    const ok = resolveConsoleRoute('invitations', 'POST', new URLSearchParams(), { kind: 'node-admin', nodeAdminRole: 'auditor', expiresInHours: 24 })
    expect(ok).toMatchObject({ upstreamPath: '/api/operator/invitations', bare: true })
    expect(resolveConsoleRoute('invitations', 'POST', new URLSearchParams(), { kind: 'node-admin', nodeAdminRole: 'node-owner' })).toBe('invalid-body')
    expect(resolveConsoleRoute('invitations', 'POST', new URLSearchParams(), { kind: 'dapp-builder', verified: false })).toMatchObject({ body: { kind: 'dapp-builder', verified: false } })
    expect(resolveConsoleRoute('invitations', 'POST', new URLSearchParams(), { kind: 'node-admin', nodeAdminRole: 'auditor', verified: false })).toMatchObject({ body: { kind: 'node-admin', nodeAdminRole: 'auditor' } })
    expect(resolveConsoleRoute('invitations', 'POST', new URLSearchParams(), { kind: 'node-admin', nodeAdminRole: 'auditor', verified: true })).toBe('invalid-body')
    expect(resolveConsoleRoute('invitations', 'GET', new URLSearchParams('status=bogus'), null)).toBeNull()
  })
})
