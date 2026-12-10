import { existsSync, readFileSync } from 'node:fs'
import { join } from 'node:path'
import vm from 'node:vm'
import { describe, expect, it, vi } from 'vitest'
import manifest from './manifest'
import nextConfig from '../../next.config.js'

const PUBLIC_DIR = join(process.cwd(), 'public')

describe('AZOA PWA manifest and push-only service worker', () => {
  it('exposes standalone manifest metadata with existing public icon files', () => {
    const doc = manifest()
    expect(doc.name).toBe('AZOA — Autonomous Zones of Action')
    expect(doc.short_name).toBe('AZOA')
    expect(doc.start_url).toBe('/overview')
    expect(doc.scope).toBe('/')
    expect(doc.display).toBe('standalone')
    expect(doc.theme_color).toBe('#171513')
    expect(Array.isArray(doc.icons)).toBe(true)
    for (const icon of doc.icons ?? []) {
      const rel = icon.src.replace(/^\//, '')
      expect(existsSync(join(PUBLIC_DIR, rel))).toBe(true)
    }
  })

  it('configures non-cached /sw.js headers in next.config.js', async () => {
    const headerRules = (await nextConfig.headers?.()) ?? []
    const swRule = headerRules.find((rule) => rule.source === '/sw.js')
    expect(swRule).toBeDefined()
    if (!swRule) return
    const headerMap = Object.fromEntries(
      swRule.headers.map((entry) => [entry.key.toLowerCase(), entry.value]),
    )
    expect(headerMap['cache-control']).toContain('no-store')
    expect(headerMap['service-worker-allowed']).toBe('/')
    expect(headerMap['content-type']).toContain('application/javascript')
  })

  it('serves a push-only service worker with no fetch listener and safeNotificationPath open-redirect guards', () => {
    const swSource = readFileSync(join(PUBLIC_DIR, 'sw.js'), 'utf8')
    expect(swSource).toContain("addEventListener('push'")
    expect(swSource).toContain("addEventListener('notificationclick'")
    expect(swSource).not.toMatch(/addEventListener\(\s*['"]fetch['"]/)

    const match = swSource.match(/function safeNotificationPath\(value\) \{[\s\S]*?\n\}/)
    expect(match).not.toBeNull()
    const evaluator = new Function(
      'self',
      `${match![0]}; return safeNotificationPath;`,
    )
    const safeNotificationPath = evaluator({
      location: { origin: 'https://azoa.ardanova.com' },
    }) as (value: unknown) => string

    expect(safeNotificationPath('/overview')).toBe('/overview')
    expect(safeNotificationPath('/runs/123?tab=events#top')).toBe('/runs/123?tab=events#top')

    const malicious = [
      '/.//evil.com',
      '/..//evil.com',
      '/a/../..//evil.com',
      '/./\\evil.com',
      '//evil.com',
      '/\\evil.com',
      'https://evil.com/phish',
      'http://evil.com',
      'javascript:alert(1)',
      'data:text/html,hi',
      '/\t/evil.com',
      '/foo\nbar',
      'relative/path',
      '',
      null,
    ]
    for (const payload of malicious) {
      expect(safeNotificationPath(payload)).toBe('/overview')
    }
  })

  it('handles push previews, focus happy path, and multi-client navigate/focus fallbacks', async () => {
    interface MockClient {
      url: string
      navigate?: (url: string) => Promise<{ focus?: () => Promise<void> } | null>
    }

    const swSource = readFileSync(join(PUBLIC_DIR, 'sw.js'), 'utf8')
    const createHarness = (clients: MockClient[] = []) => {
      const handlers: Record<string, (event: Record<string, unknown>) => void> = {}
      const shown: Array<{ title: string; options: Record<string, unknown> }> = []
      const opened: string[] = []
      const selfMock = {
        location: { origin: 'https://azoa.ardanova.com' },
        addEventListener: (name: string, handler: (event: Record<string, unknown>) => void) => {
          handlers[name] = handler
        },
        skipWaiting: async () => undefined,
        registration: {
          showNotification: async (title: string, options: Record<string, unknown>) => {
            shown.push({ title, options })
          },
        },
        clients: {
          claim: async () => undefined,
          matchAll: async () => clients,
          openWindow: async (url: string) => {
            opened.push(url)
          },
        },
      }
      vm.runInNewContext(swSource, { self: selfMock, URL })
      return { handlers, shown, opened }
    }

    // Generic push preview
    const pushHarness = createHarness()
    let pushDone: Promise<unknown> = Promise.resolve()
    pushHarness.handlers.push({
      data: { json: () => ({ title: 'SECRET_TITLE', body: 'SECRET_BODY', url: '/runs/abc' }) },
      waitUntil: (promise: Promise<unknown>) => {
        pushDone = promise
      },
    })
    await pushDone
    expect(pushHarness.shown).toHaveLength(1)
    expect(pushHarness.shown[0].title).toBe('AZOA update')
    expect(pushHarness.shown[0].options.body).toBe('You have a new update in AZOA.')

    // Happy path: first client focuses without calling openWindow
    let focusedCount = 0
    const happyHarness = createHarness([
      {
        url: 'https://azoa.ardanova.com/overview',
        navigate: async () => ({
          focus: async () => {
            focusedCount += 1
          },
        }),
      },
    ])
    let happyDone: Promise<unknown> = Promise.resolve()
    happyHarness.handlers.notificationclick({
      notification: { data: { url: '/runs/abc' }, close: () => undefined },
      waitUntil: (promise: Promise<unknown>) => {
        happyDone = promise
      },
    })
    await happyDone
    expect(focusedCount).toBe(1)
    expect(happyHarness.opened).toEqual([])

    // Single-client navigate() rejection and async focus() rejection fall back to openWindow
    for (const failingClient of [
      {
        url: 'https://azoa.ardanova.com/overview',
        navigate: async () => {
          throw new Error('tab unloading')
        },
      },
      {
        url: 'https://azoa.ardanova.com/overview',
        navigate: async () => ({
          focus: async () => {
            throw new Error('focus rejected')
          },
        }),
      },
    ] as MockClient[]) {
      const h = createHarness([failingClient])
      let clickDone: Promise<unknown> = Promise.resolve()
      h.handlers.notificationclick({
        notification: { data: { url: '/runs/abc' }, close: () => undefined },
        waitUntil: (promise: Promise<unknown>) => {
          clickDone = promise
        },
      })
      await clickDone
      expect(h.opened).toEqual(['https://azoa.ardanova.com/runs/abc'])
    }

    // 2-client fallback: first client focus() rejects -> second client focuses without openWindow
    let secondFocused = false
    const twoClientHarness = createHarness([
      {
        url: 'https://azoa.ardanova.com/overview',
        navigate: async () => ({
          focus: async () => {
            throw new Error('first tab focus failed')
          },
        }),
      },
      {
        url: 'https://azoa.ardanova.com/wallets',
        navigate: async () => ({
          focus: async () => {
            secondFocused = true
          },
        }),
      },
    ])
    let twoDone: Promise<unknown> = Promise.resolve()
    twoClientHarness.handlers.notificationclick({
      notification: { data: { url: '/runs/abc' }, close: () => undefined },
      waitUntil: (promise: Promise<unknown>) => {
        twoDone = promise
      },
    })
    await twoDone
    expect(secondFocused).toBe(true)
    expect(twoClientHarness.opened).toEqual([])
  })

  it('sets baseline security headers on all routes and emits HSTS only in production', async () => {
    try {
      vi.stubEnv('NODE_ENV', 'test')
      const nonProdRules = (await nextConfig.headers?.()) ?? []
      const nonProdCatchAll = nonProdRules.find((rule) => rule.source === '/(.*)')
      expect(nonProdCatchAll).toBeDefined()
      const nonProdMap = Object.fromEntries(
        (nonProdCatchAll?.headers ?? []).map((entry) => [entry.key.toLowerCase(), entry.value]),
      )
      expect(nonProdMap['x-content-type-options']).toBe('nosniff')
      expect(nonProdMap['x-frame-options']).toBe('DENY')
      expect(nonProdMap['content-security-policy']).toBe("frame-ancestors 'none'")
      expect(nonProdMap['referrer-policy']).toBe('strict-origin-when-cross-origin')
      expect(nonProdMap['permissions-policy']).toBe(
        'camera=(), microphone=(), geolocation=(), payment=(), usb=()',
      )
      expect(nonProdMap['strict-transport-security']).toBeUndefined()

      vi.stubEnv('NODE_ENV', 'production')
      const prodRules = (await nextConfig.headers?.()) ?? []
      const prodCatchAll = prodRules.find((rule) => rule.source === '/(.*)')
      const prodMap = Object.fromEntries(
        (prodCatchAll?.headers ?? []).map((entry) => [entry.key.toLowerCase(), entry.value]),
      )
      expect(prodMap['strict-transport-security']).toBe('max-age=31536000; includeSubDomains')
    } finally {
      vi.unstubAllEnvs()
    }
  })
})
