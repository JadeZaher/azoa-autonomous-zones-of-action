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

/** The URL the member asked for explicitly (flag or AZOA_API_URL), or null. */
export function requestedApiUrl(env = process.env, flagValue) {
  const raw = flagValue || env.AZOA_API_URL
  return raw ? normalizeApiUrl(raw) : null
}
