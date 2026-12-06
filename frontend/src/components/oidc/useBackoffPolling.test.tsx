import { renderHook } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { MAX_RETRY_AFTER_SECONDS, pollTiming, useBackoffPolling } from './useBackoffPolling'

beforeEach(() => { vi.useFakeTimers(); pollTiming.startMs = 3000; pollTiming.capMs = 10000 })
afterEach(() => { vi.useRealTimers() })

describe('useBackoffPolling', () => {
  it('clamps an enormous Retry-After to a minute instead of overflowing setTimeout', async () => {
    const poll = vi.fn(async () => ({ rateLimited: true, retryAfterSeconds: 3_000_000_000 }))
    renderHook(() => useBackoffPolling(true, poll))

    await vi.advanceTimersByTimeAsync(3000)
    expect(poll).toHaveBeenCalledTimes(1)
    await vi.advanceTimersByTimeAsync((MAX_RETRY_AFTER_SECONDS - 1) * 1000)
    expect(poll).toHaveBeenCalledTimes(1)
    await vi.advanceTimersByTimeAsync(2000)
    expect(poll).toHaveBeenCalledTimes(2)
  })

  it('ends the loop when a poll says stop', async () => {
    const poll = vi.fn(async () => ({ stop: true }))
    renderHook(() => useBackoffPolling(true, poll))

    await vi.advanceTimersByTimeAsync(60_000)

    expect(poll).toHaveBeenCalledTimes(1)
  })
})
