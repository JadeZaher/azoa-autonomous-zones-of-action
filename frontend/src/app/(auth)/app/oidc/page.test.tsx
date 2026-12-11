import { StrictMode } from 'react'
import { cleanup, render, screen } from '@testing-library/react'
import { afterEach, describe, expect, it } from 'vitest'
import AppOidcFallbackPage from './page'

afterEach(() => cleanup())

describe('app oidc fallback', () => {
  it('links the code to the app and strips it from the address bar', async () => {
    window.history.replaceState({}, '', '/app/oidc?code=abc&state=xyz')
    render(<AppOidcFallbackPage />)
    const link = await screen.findByRole('link', { name: 'Open AZOA Authenticator' })
    expect(link).toHaveAttribute('href', 'azoa-auth://oidc?code=abc&state=xyz')
    expect(window.location.search).toBe('')
  })

  it('preserves the code across React StrictMode double-effect cleanup before microtask flush', async () => {
    window.history.replaceState({}, '', '/app/oidc?code=strict1&state=xyz2')
    render(
      <StrictMode>
        <AppOidcFallbackPage />
      </StrictMode>,
    )
    const link = await screen.findByRole('link', { name: 'Open AZOA Authenticator' })
    expect(link).toHaveAttribute('href', 'azoa-auth://oidc?code=strict1&state=xyz2')
    expect(window.location.search).toBe('')
  })
})
