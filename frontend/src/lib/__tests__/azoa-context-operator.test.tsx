import { render, waitFor } from '@testing-library/react'
import { beforeEach, describe, expect, it, vi } from 'vitest'

const sdk = vi.hoisted(() => ({
  restore: vi.fn(async () => {}),
  getProfile: vi.fn(async () => ({ ok: false })),
  logout: vi.fn(async () => {}),
}))
vi.mock('@/lib/azoa', () => ({
  azoa: { session: { restore: sdk.restore }, auth: { isAuthenticated: true, userId: null, getProfile: sdk.getProfile, logout: sdk.logout }, api: {} },
  isOk: (result: { ok: boolean }) => result.ok,
}))

import { AzoaProvider } from '@/lib/azoa-context'

describe('member session restore', () => {
  beforeEach(() => { sdk.restore.mockClear(); sdk.getProfile.mockClear(); sdk.logout.mockClear() })

  it('never reads a member profile on an operator console page, but does on a member page', async () => {
    window.history.replaceState({}, '', '/operator/audit')
    const operator = render(<AzoaProvider><p>console</p></AzoaProvider>)
    await new Promise((resolve) => setTimeout(resolve, 20))
    expect(sdk.getProfile).not.toHaveBeenCalled()
    operator.unmount()

    window.history.replaceState({}, '', '/overview')
    render(<AzoaProvider><p>app</p></AzoaProvider>)
    await waitFor(() => expect(sdk.getProfile).toHaveBeenCalledTimes(1))
  })
})
