/** Runtime public and internal API origins; see AGENTS.md §Runtime API origins. */

import { pageNavigation } from './page-navigation'

declare global {
  interface Window {
    __RUNTIME_CONFIG__?: { apiUrl?: string }
  }
}

const DEFAULT_API_URL = 'http://localhost:5000'

function isPrivateBrowserHost(hostname: string): boolean {
  const normalized = hostname.toLowerCase().replace(/^\[|\]$/g, '')
  if (
    normalized === 'localhost' ||
    normalized === '::1' ||
    normalized.endsWith('.localhost') ||
    normalized.endsWith('.internal') ||
    !normalized.includes('.')
  ) {
    return true
  }

  const octets = normalized.split('.').map(Number)
  if (
    octets.length !== 4 ||
    octets.some((part) => !Number.isInteger(part) || part < 0 || part > 255)
  ) {
    return false
  }

  return (
    octets[0] === 10 ||
    octets[0] === 127 ||
    (octets[0] === 169 && octets[1] === 254) ||
    (octets[0] === 172 && octets[1] >= 16 && octets[1] <= 31) ||
    (octets[0] === 192 && octets[1] === 168)
  )
}

function normalizeApiUrl(value: string, allowInsecureLocal: boolean, setting = 'API_URL'): string {
  let url: URL
  try {
    url = new URL(value)
  } catch {
    throw new Error(`${setting} must be an absolute HTTP(S) URL.`)
  }

  if (
    !['http:', 'https:'].includes(url.protocol) ||
    url.username ||
    url.password ||
    url.search ||
    url.hash ||
    url.pathname !== '/'
  ) {
    throw new Error(`${setting} must be a credential-free HTTP(S) origin.`)
  }

  if (process.env.NODE_ENV === 'production') {
    const isPrivateHost = isPrivateBrowserHost(url.hostname)
    const isExplicitLocalDevelopment =
      allowInsecureLocal && isPrivateHost && url.protocol === 'http:'
    if (!isExplicitLocalDevelopment && (url.protocol !== 'https:' || isPrivateHost)) {
      throw new Error(`Production ${setting} must be a public HTTPS origin.`)
    }
  }

  return url.origin
}

/** Resolve the public API origin injected into browser runtime configuration. */
export function resolveServerApiUrl(): string {
  const isProduction = process.env.NODE_ENV === 'production'
  const configured =
    process.env.API_URL || (!isProduction ? process.env.NEXT_PUBLIC_API_URL : undefined)
  if (!configured) {
    if (isProduction) throw new Error('API_URL is required in Production.')
    return DEFAULT_API_URL
  }

  return normalizeApiUrl(configured, process.env.AZOA_ALLOW_INSECURE_LOCAL_API === 'true')
}

/** Resolve the server-to-server API origin, falling back to the public origin. */
export function resolveInternalApiUrl(): string {
  const configured = process.env.INTERNAL_API_URL
  if (!configured) return resolveServerApiUrl()
  return normalizeApiUrl(configured, process.env.AZOA_ALLOW_INSECURE_LOCAL_API === 'true', 'INTERNAL_API_URL')
}

/**
 * Whether this document knows the real API origin. Public HTML omits it (see `injectsRuntimeApi`), and in
 * production the SDK then points at the app's own origin, where `/api/*` is a 404: callers skip their API
 * reads rather than make a call that cannot succeed.
 */
export function hasBrowserApiOrigin(): boolean {
  if (process.env.NODE_ENV !== 'production') return true
  return typeof window !== 'undefined' && Boolean(window.__RUNTIME_CONFIG__?.apiUrl)
}

/** Read the public API origin from browser runtime configuration or SSR environment. */
export function readInitialApiUrl(): string {
  if (typeof window === 'undefined') return resolveServerApiUrl()
  const configured = window.__RUNTIME_CONFIG__?.apiUrl
  if (configured) return configured
  // Public HTML does not receive a Railway API origin. App routes inject one.
  if (process.env.NODE_ENV === 'production') return 'https://azoa.ardanova.com'
  return DEFAULT_API_URL
}

const RELOAD_GUARD_KEY = 'azoa.runtimeConfigReload'
const RELOAD_GUARD_MS = 30_000

/**
 * This document has no API origin, so its requests are refused (see `azoa.ts`). Reload the same URL once so the server injects
 * the configuration; false when that was already tried for this URL a moment ago, so a node that truly lacks it cannot loop.
 */
export function reloadForRuntimeConfig(): boolean {
  if (typeof window === 'undefined') return false
  const here = `${window.location.pathname}${window.location.search}`
  try {
    const [url, at] = (window.sessionStorage.getItem(RELOAD_GUARD_KEY) ?? '').split('@')
    if (url === here && Date.now() - Number(at) < RELOAD_GUARD_MS) return false
    window.sessionStorage.setItem(RELOAD_GUARD_KEY, `${here}@${Date.now()}`)
  } catch {
    return false
  }
  pageNavigation.reload()
  return true
}

/** The stand-in API origin a browser client must never call (it is only the page's own host); undefined when the real origin is known, or on the server. */
export function originToRefuse(): string | undefined {
  return typeof window !== 'undefined' && !hasBrowserApiOrigin() ? readInitialApiUrl() : undefined
}
