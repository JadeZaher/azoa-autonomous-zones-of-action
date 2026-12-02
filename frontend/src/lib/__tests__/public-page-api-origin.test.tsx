import { render, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { NetworkProvider } from '@/lib/network-context'
import { azoa } from '@/lib/azoa'

afterEach(() => {
  vi.unstubAllEnvs()
  delete window.__RUNTIME_CONFIG__
})

describe('a page that does not know the API origin', () => {
  it('does not ask the app host for /api/network, but does once the origin is known', async () => {
    const request = vi.spyOn(azoa.api, 'request').mockResolvedValue({ ok: false, error: new Error('unused') } as never)

    vi.stubEnv('NODE_ENV', 'production')
    const publicPage = render(<NetworkProvider><p>public</p></NetworkProvider>)
    await new Promise((resolve) => setTimeout(resolve, 20))
    expect(request).not.toHaveBeenCalled()
    publicPage.unmount()

    window.__RUNTIME_CONFIG__ = { apiUrl: 'https://api.example' }
    render(<NetworkProvider><p>app</p></NetworkProvider>)
    await waitFor(() => expect(request).toHaveBeenCalledWith('GET', '/api/network'))
  })
})
