import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { act, cleanup, render, waitFor } from '@testing-library/react'
import { writeWebMcpEnabled } from '@/lib/webmcp-preference'
import DashboardLayout from './layout'

const auth = { isAuthenticated: true, loading: false, userId: 'user-a' }
let awaitingEmailProof = false

vi.mock('next/navigation', () => ({ usePathname: () => '/workflows', useRouter: () => ({ replace: vi.fn() }) }))
vi.mock('@/lib/azoa-auth', () => ({ useAzoaAuth: () => ({ ...auth }) }))
vi.mock('@/lib/azoa', () => ({
  azoa: { api: { getKycStatusSummary: async () => ({ ok: true, value: { awaitingEmailProof } }) } },
  isOk: (result: { ok: boolean }) => result.ok,
}))
vi.mock('@/lib/email-proof-gate', () => ({ emailProofDeferred: () => false }))
vi.mock('@/lib/page-navigation', () => ({ pageNavigation: { replace: vi.fn() } }))
vi.mock('@/lib/runtime-config', () => ({ hasBrowserApiOrigin: () => true, reloadForRuntimeConfig: () => true }))
vi.mock('@/components/layout/sidebar', () => ({ Sidebar: () => null }))
vi.mock('@/components/layout/header', () => ({ Header: () => null }))

describe('DashboardLayout WebMCP registration', () => {
  const registerTool = vi.fn()
  const unregisterTool = vi.fn()

  beforeEach(() => {
    auth.userId = 'user-a'
    awaitingEmailProof = false
    registerTool.mockClear()
    unregisterTool.mockClear()
    Object.defineProperty(navigator, 'modelContext', { value: { registerTool, unregisterTool }, configurable: true })
  })
  afterEach(() => {
    cleanup()
    window.localStorage.clear()
    Reflect.deleteProperty(navigator, 'modelContext')
  })

  const settle = () => act(async () => { await new Promise((resolve) => setTimeout(resolve, 20)) })

  it('registers nothing by default, 4 tools on opt-in, and unregisters all on toggle-off and user change', async () => {
    const view = render(<DashboardLayout>x</DashboardLayout>)
    await settle()
    expect(registerTool).not.toHaveBeenCalled()

    await act(async () => writeWebMcpEnabled('user-a', true))
    await waitFor(() => expect(registerTool).toHaveBeenCalledTimes(4))

    await act(async () => writeWebMcpEnabled('user-a', false))
    expect(unregisterTool).toHaveBeenCalledTimes(4)

    await act(async () => writeWebMcpEnabled('user-a', true))
    await waitFor(() => expect(registerTool).toHaveBeenCalledTimes(8))
    unregisterTool.mockClear()
    auth.userId = 'user-b'
    view.rerender(<DashboardLayout>x</DashboardLayout>)
    await settle()
    expect(unregisterTool).toHaveBeenCalledTimes(4)
    expect(registerTool).toHaveBeenCalledTimes(8)
  })

  it('does not register while the account still awaits email proof', async () => {
    awaitingEmailProof = true
    writeWebMcpEnabled('user-a', true)
    render(<DashboardLayout>x</DashboardLayout>)
    await settle()
    expect(registerTool).not.toHaveBeenCalled()
  })
})
