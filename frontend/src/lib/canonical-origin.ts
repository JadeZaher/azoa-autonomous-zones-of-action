/** Redirects a request on a non-canonical host to `PUBLIC_ORIGIN`; see lib/AGENTS.md §Canonical origin. */

/** Paths the platform probes by host; they must answer where they are asked. */
const PROBE_PATHS = new Set(['/api/health', '/health'])

export interface CanonicalRequest {
  pathname: string
  search: string
  /** `x-forwarded-host` when a proxy set it, else `host`. */
  host: string | null
}

/** The canonical URL to send the request to, or null when it should be served where it is. */
export function canonicalRedirectUrl(request: CanonicalRequest, publicOrigin: string | undefined): string | null {
  if (!publicOrigin || !request.host || PROBE_PATHS.has(request.pathname)) return null
  let canonical: URL
  try {
    canonical = new URL(publicOrigin.trim())
  } catch {
    return null
  }
  if (!['http:', 'https:'].includes(canonical.protocol)) return null
  if (request.host.toLowerCase() === canonical.host.toLowerCase()) return null
  return `${canonical.origin}${request.pathname}${request.search}`
}
