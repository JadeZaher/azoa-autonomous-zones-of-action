import { act, renderHook, waitFor } from '@testing-library/react'
import { beforeEach, describe, expect, it, vi } from 'vitest'

const { operatorRequestMock } = vi.hoisted(() => ({
  operatorRequestMock: vi.fn(),
}))

vi.mock('@/lib/operator-client', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@/lib/operator-client')>()
  return {
    ...actual,
    operatorRequest: operatorRequestMock,
  }
})

import { OperatorRequestError } from '@/lib/operator-client'
import { useOperatorResource } from './use-operator-resource'

describe('useOperatorResource', () => {
  beforeEach(() => {
    operatorRequestMock.mockReset()
  })

  it('skips fetching when path is null and populates data when path resolves', async () => {
    const nullHook = renderHook(() => useOperatorResource<{ ok: boolean }>(null, 'fallback'))
    await Promise.resolve()
    expect(operatorRequestMock).not.toHaveBeenCalled()
    expect(nullHook.result.current.loading).toBe(false)
    expect(nullHook.result.current.data).toBeNull()

    operatorRequestMock.mockResolvedValueOnce({ ok: true })
    const liveHook = renderHook(() => useOperatorResource<{ ok: boolean }>('/api/operator/health', 'fallback'))
    await waitFor(() => expect(liveHook.result.current.data).toEqual({ ok: true }))
    expect(liveHook.result.current.loading).toBe(false)
    expect(liveHook.result.current.error).toBeNull()
  })

  it('records message and error code from OperatorRequestError', async () => {
    operatorRequestMock.mockRejectedValueOnce(new OperatorRequestError('operator session expired', 401, 'session_expired'))
    const { result } = renderHook(() => useOperatorResource('/api/operator/tenants', 'fallback'))
    await waitFor(() => expect(result.current.loading).toBe(false))
    expect(result.current.data).toBeNull()
    expect(result.current.error).toBe('operator session expired')
    expect(result.current.errorCode).toBe('session_expired')
  })

  it('ignores stale responses after path changes or unmount', async () => {
    const resolvers: Array<(value: unknown) => void> = []
    operatorRequestMock.mockImplementation(() => new Promise((resolve) => { resolvers.push(resolve) }))

    const { result, rerender, unmount } = renderHook(
      ({ path }: { path: string }) => useOperatorResource<{ label: string }>(path, 'fallback'),
      { initialProps: { path: '/api/operator/first' } },
    )
    await waitFor(() => expect(resolvers).toHaveLength(1))

    rerender({ path: '/api/operator/second' })
    await waitFor(() => expect(resolvers).toHaveLength(2))

    await act(async () => {
      resolvers[1]({ label: 'second' })
      await Promise.resolve()
    })
    expect(result.current.data).toEqual({ label: 'second' })

    await act(async () => {
      resolvers[0]({ label: 'first' })
      await Promise.resolve()
    })
    expect(result.current.data).toEqual({ label: 'second' })

    const errors = vi.spyOn(console, 'error').mockImplementation(() => {})
    rerender({ path: '/api/operator/third' })
    await waitFor(() => expect(resolvers).toHaveLength(3))

    rerender({ path: null as unknown as string })
    expect(result.current.loading).toBe(false)
    expect(result.current.data).toBeNull()

    rerender({ path: '/api/operator/fourth' })
    await waitFor(() => expect(resolvers).toHaveLength(4))
    unmount()
    await act(async () => {
      resolvers[2]({ label: 'third' })
      resolvers[3]({ label: 'fourth' })
      await Promise.resolve()
    })
    expect(errors).not.toHaveBeenCalled()
    errors.mockRestore()
  })
})
