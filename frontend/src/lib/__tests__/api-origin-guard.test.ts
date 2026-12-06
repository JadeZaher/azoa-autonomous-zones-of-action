import { afterEach, describe, expect, it, vi } from 'vitest'
import { SdkErrorCode, userFacingMessage } from 'azoa-sdk'
import { signInErrorMessage } from '../account-messages'

afterEach(() => {
  vi.unstubAllEnvs()
  vi.unstubAllGlobals()
  vi.resetModules()
  window.sessionStorage.clear()
  delete window.__RUNTIME_CONFIG__
})

/** A production page that was served without `window.__RUNTIME_CONFIG__` (the live /runs defect), with every network call watched. */
async function unconfiguredPage() {
  vi.stubEnv('NODE_ENV', 'production')
  const fetchSpy = vi.fn(async () => new Response('{}', { status: 404 }))
  vi.stubGlobal('fetch', fetchSpy)
  const { azoa } = await import('../azoa')
  const { pageNavigation } = await import('../page-navigation')
  const { reloadForRuntimeConfig } = await import('../runtime-config')
  const reload = vi.spyOn(pageNavigation, 'reload').mockImplementation(() => {})
  return { azoa, fetchSpy, reload, reloadForRuntimeConfig }
}

describe('the API client on a page that does not know the API origin', () => {
  it('refuses to call the page origin and says AZOA is unreachable, never "wrong password"', async () => {
    const { azoa, fetchSpy } = await unconfiguredPage()

    const result = await azoa.auth.login('member@example.test', 'correct horse')

    expect(fetchSpy).not.toHaveBeenCalled()
    expect(result.ok).toBe(false)
    if (result.ok) return
    expect(result.error.code).toBe(SdkErrorCode.CONFIGURATION_MISSING)
    expect(userFacingMessage(result.error)).toBe("Can't reach AZOA right now")
    expect(signInErrorMessage(result.error)).toBe("Can't reach AZOA right now")
  })

  it('asks for one full reload of the same URL, not a second', async () => {
    const { azoa, reload, reloadForRuntimeConfig } = await unconfiguredPage()
    window.history.replaceState({}, '', '/runs/abc')

    await azoa.api.requestBare('GET', '/api/connector/runs/abc')
    await azoa.api.requestBare('GET', '/api/connector/runs/abc')

    expect(reload).toHaveBeenCalledTimes(1)
    expect(reloadForRuntimeConfig()).toBe(false)
  })

  it('calls the API normally once the page carries its origin', async () => {
    vi.stubEnv('NODE_ENV', 'production')
    window.__RUNTIME_CONFIG__ = { apiUrl: 'https://api.example.test' }
    const fetchSpy = vi.fn(async () => new Response('{"isError":false,"result":[]}', { status: 200 }))
    vi.stubGlobal('fetch', fetchSpy)
    const { azoa } = await import('../azoa')

    await azoa.api.requestBare('GET', '/api/network')

    expect(fetchSpy).toHaveBeenCalledWith('https://api.example.test/api/network', expect.anything())
  })
})
