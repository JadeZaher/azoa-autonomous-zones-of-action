import os from 'node:os'
import path from 'node:path'

/** Canonical API origin; override with AZOA_API_URL or --api-url. */
export const DEFAULT_API_URL = 'https://azoa-api-production.up.railway.app'

const LOOPBACK = new Set(['localhost', '127.0.0.1', '[::1]'])

/** Where the key and run state live. AZOA_DEVKIT_HOME relocates it (tests, containers). */
export function configDir(env = process.env, platform = process.platform, home = os.homedir()) {
  if (env.AZOA_DEVKIT_HOME) return env.AZOA_DEVKIT_HOME
  if (platform === 'win32') return path.join(env.APPDATA || path.join(home, 'AppData', 'Roaming'), 'azoa-devkit')
  return path.join(env.XDG_CONFIG_HOME || path.join(home, '.config'), 'azoa-devkit')
}

/** Validate an API URL and reduce it to its origin. https only, except loopback. */
export function normalizeApiUrl(raw) {
  let url
  try { url = new URL(raw) } catch { throw new Error('Not a valid AZOA API URL.') }
  const loopback = LOOPBACK.has(url.hostname)
  if (url.protocol !== 'https:' && !(url.protocol === 'http:' && loopback)) {
    throw new Error('The AZOA API URL must use https (http is allowed only for localhost).')
  }
  return url.origin
}

/** Page origin of the approval UI for each API origin we know. */
export const PAGE_ORIGINS = { [DEFAULT_API_URL]: 'https://azoa.ardanova.com' }

export const isLoopback = (origin) => LOOPBACK.has(new URL(origin).hostname)

/** The API URL the harness set at launch (AZOA_API_URL), or null. Normalised; throws on a bad value. */
export function requestedApiUrl(env = process.env) {
  return env.AZOA_API_URL ? normalizeApiUrl(env.AZOA_API_URL) : null
}

/** A stored apiUrl is trusted only if it is the default, loopback, or the origin the launching environment named. Never trust the file alone. */
export function isTrustedOrigin(stored, env = process.env) {
  let origin
  try { origin = normalizeApiUrl(stored) } catch { return false }
  if (origin === DEFAULT_API_URL || isLoopback(origin)) return true
  try { return origin === requestedApiUrl(env) } catch { return false }
}

/** 'ok' | 'check' | 'mismatch' for the approval-page URL a server handed back. */
export function judgeVerificationUrl(apiUrl, verificationUrl) {
  let page
  try { page = new URL(verificationUrl) } catch { return 'mismatch' }
  if (PAGE_ORIGINS[apiUrl]) return page.origin === PAGE_ORIGINS[apiUrl] ? 'ok' : 'mismatch'
  if (isLoopback(apiUrl)) return LOOPBACK.has(page.hostname) ? 'ok' : 'mismatch'
  return page.protocol === 'https:' ? 'check' : 'mismatch'
}
