import { readdirSync } from 'node:fs'
import { join } from 'node:path'
import { renderToStaticMarkup } from 'react-dom/server'
import { describe, expect, it, vi } from 'vitest'

const request = vi.hoisted(() => ({ path: '/' }))
vi.mock('next/headers', () => ({ headers: async () => new Headers({ 'x-azoa-path': request.path }) }))
vi.mock('next/font/local', () => ({ default: () => ({ variable: 'font' }) }))
vi.mock('@/lib/node-posture', () => ({ readNodePosture: async () => 'unknown' }))

import RootLayout from './layout'

/** The static public documents: the only HTML that deliberately carries no API origin (they make no API call). */
const DENIED_PREFIXES = ['/architecture', '/federation', '/privacy', '/terms', '/contact', '/notes', '/blog', '/news', '/workflows', '/developers', '/downloads']
const isDenied = (route: string) => route === '/' || DENIED_PREFIXES.some((prefix) => route === prefix || route.startsWith(`${prefix}/`))

/** Every page in the app tree as a concrete URL path: route groups dropped, dynamic segments filled with `x`. */
function appRoutes(): string[] {
  const routes: string[] = []
  const walk = (directory: string, segments: string[]) => {
    for (const entry of readdirSync(directory, { withFileTypes: true })) {
      if (entry.isDirectory()) {
        const segment = /^\(.*\)$/.test(entry.name) ? null : entry.name.replace(/^\[\.\.\..*\]$|^\[.*\]$/, 'x')
        walk(join(directory, entry.name), segment === null ? segments : [...segments, segment])
      } else if (entry.name === 'page.tsx') routes.push(`/${segments.join('/')}`)
    }
  }
  walk(__dirname, [])
  return [...routes, '/no-such-page-anywhere']
}

async function renderedHtml(path: string): Promise<string> {
  request.path = path
  return renderToStaticMarkup(await RootLayout({ children: <p>page</p> }))
}

describe('runtime configuration (the API origin) in the HTML the server sends', () => {
  it('is in every route of the app, except the explicit deny list of static public documents', async () => {
    const routes = appRoutes()
    // The routes this defect class hit: the invite, email-confirmation and approval pages, and any dynamic route.
    for (const route of ['/invite', '/confirm-email', '/app/oidc', '/runs/x', '/runs/confirm/x', '/operator/login', '/login']) expect(routes).toContain(route)

    const without: string[] = []
    for (const route of routes) {
      const html = await renderedHtml(route)
      if (!html.includes('window.__RUNTIME_CONFIG__={"apiUrl":')) without.push(route)
    }
    expect(without.filter((route) => !isDenied(route))).toEqual([])
    // The deny list is a deny list: it never swallows an app route.
    expect(without.every(isDenied)).toBe(true)
  })

  it('is in a request the proxy could not label with a path', async () => {
    const html = renderToStaticMarkup(await (async () => {
      request.path = ''
      return RootLayout({ children: <p>page</p> })
    })())
    expect(html).toContain('window.__RUNTIME_CONFIG__=')
  })
})
