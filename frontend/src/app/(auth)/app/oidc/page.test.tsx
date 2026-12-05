import { render, screen } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import AppOidcFallbackPage from './page'

describe('app oidc fallback', () => {
  it('links the code to the app and strips it from the address bar', async () => {
    window.history.replaceState({}, '', '/app/oidc?code=abc&state=xyz')
    render(<AppOidcFallbackPage />)
    const link = await screen.findByRole('link', { name: 'Open AZOA Authenticator' })
    expect(link).toHaveAttribute('href', 'azoa-auth://oidc?code=abc&state=xyz')
    expect(window.location.search).toBe('')
  })
})
