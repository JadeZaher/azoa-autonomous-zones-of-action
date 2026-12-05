import { render, screen } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import OAuthCallbackPage from './page'

vi.mock('next/navigation', () => ({ useRouter: () => ({ replace: vi.fn() }) }))

describe('oauth landing', () => {
  it.each([
    ['invitation_required', /Registration is by invitation/],
    ['invitation_invalid', /invite link is no longer valid/],
  ])('maps %s to its message', async (code, message) => {
    window.history.replaceState({}, '', `/callback?error=${code}`)
    render(<OAuthCallbackPage />)
    expect(await screen.findByRole('alert')).toHaveTextContent(message)
  })
})
