import { afterEach, describe, expect, it, vi } from 'vitest'
import {
  getExistingPushSubscription,
  isWebPushSupported,
  registerPushServiceWorker,
  urlBase64ToUint8Array,
} from './web-push'

describe('web-push client helpers', () => {
  const originalServiceWorker = Object.getOwnPropertyDescriptor(navigator, 'serviceWorker')
  const originalPushManager = Object.getOwnPropertyDescriptor(window, 'PushManager')
  const originalNotification = Object.getOwnPropertyDescriptor(window, 'Notification')

  afterEach(() => {
    if (originalServiceWorker) {
      Object.defineProperty(navigator, 'serviceWorker', originalServiceWorker)
    } else {
      delete (navigator as unknown as Record<string, unknown>).serviceWorker
    }
    if (originalPushManager) {
      Object.defineProperty(window, 'PushManager', originalPushManager)
    } else {
      delete (window as unknown as Record<string, unknown>).PushManager
    }
    if (originalNotification) {
      Object.defineProperty(window, 'Notification', originalNotification)
    } else {
      delete (window as unknown as Record<string, unknown>).Notification
    }
  })

  it('decodes base64url VAPID public keys and rejects malformed values', () => {
    // 65-byte uncompressed P-256 point encoded as base64url
    const sampleBytes = new Uint8Array(65).fill(7)
    sampleBytes[0] = 4
    const base64url = Buffer.from(sampleBytes).toString('base64url')

    const decoded = urlBase64ToUint8Array(base64url)
    expect(decoded).toBeInstanceOf(Uint8Array)
    expect(decoded.length).toBe(65)
    expect(decoded[0]).toBe(4)

    expect(() => urlBase64ToUint8Array('')).toThrow()
    expect(() => urlBase64ToUint8Array('not valid+base64url!')).toThrow()
  })

  it('detects support and registers /sw.js with updateViaCache=none', async () => {
    const register = vi.fn().mockResolvedValue({ scope: '/' })
    const getSubscription = vi.fn().mockResolvedValue(null)
    const getRegistration = vi.fn().mockResolvedValue({ pushManager: { getSubscription } })

    Object.defineProperty(navigator, 'serviceWorker', {
      configurable: true,
      value: { register, getRegistration },
    })
    Object.defineProperty(window, 'PushManager', { configurable: true, value: function PushManager() {} })
    Object.defineProperty(window, 'Notification', { configurable: true, value: function Notification() {} })

    expect(isWebPushSupported()).toBe(true)
    const reg = await registerPushServiceWorker()
    expect(reg).toEqual({ scope: '/' })
    expect(register).toHaveBeenCalledWith('/sw.js', { scope: '/', updateViaCache: 'none' })
    expect(await getExistingPushSubscription()).toBeNull()
    expect(getRegistration).toHaveBeenCalledWith('/')
    expect(getSubscription).toHaveBeenCalledTimes(1)
  })
})
