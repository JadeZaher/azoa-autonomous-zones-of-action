import { existsSync, readFileSync } from 'node:fs'
import { join } from 'node:path'
import { describe, expect, it } from 'vitest'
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
})
