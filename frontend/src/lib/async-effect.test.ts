import { describe, expect, it, vi } from 'vitest'
import { scheduleEffect } from './async-effect'

describe('scheduleEffect', () => {
  it('runs the callback on the next microtask when left active', async () => {
    const fn = vi.fn()
    scheduleEffect(fn)
    expect(fn).not.toHaveBeenCalled()
    await Promise.resolve()
    expect(fn).toHaveBeenCalledTimes(1)
  })

  it('skips the callback when cleanup runs before the microtask flushes', async () => {
    const fn = vi.fn()
    const cancel = scheduleEffect(fn)
    cancel()
    await Promise.resolve()
    expect(fn).not.toHaveBeenCalled()
  })
})
