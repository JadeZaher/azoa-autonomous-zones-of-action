import { createHash, randomBytes } from 'node:crypto'
import { AzoaError, rawCall, serverMessageOf } from './api.mjs'
import { judgeVerificationUrl } from './config.mjs'
import { registerSecret } from './scrub.mjs'

const base64url = (bytes) => Buffer.from(bytes).toString('base64url')
const USER_CODE = /^[A-Z0-9-]{4,12}$/
const KEY_FORMAT = /^azoa_[0-9a-f]{64}$/
const MIN_INTERVAL_SECONDS = 1
const MAX_INTERVAL_SECONDS = 30
const MAX_WAIT_SECONDS = 15 * 60
const clamp = (value, low, high) => Math.min(high, Math.max(low, Number.isFinite(value) ? value : low))

/** PKCE verifier: 32 random bytes, 43 characters. */
export const newVerifier = () => base64url(randomBytes(32))

/** S256 challenge of a verifier. */
export const challengeOf = (verifier) => base64url(createHash('sha256').update(verifier).digest())

/**
 * Device-style pairing, steps 1 and 2 of Services/DevKit/AGENTS.md. The verifier never leaves this process.
 * Returns the pairing plus `pageCheck` ('ok' | 'check'); a code or page address that does not look right aborts.
 */
export async function startPairing(context, apiUrl, clientName) {
  const verifier = newVerifier()
  registerSecret(verifier)
  const res = await rawCall(apiUrl, 'POST', '/api/devkit/pairings', {
    body: { clientName, preset: 'author', codeChallenge: challengeOf(verifier) },
    fetchImpl: context.fetchImpl,
  })
  if (!res.ok || res.json?.isError) throw new AzoaError(`Could not start sign-in (HTTP ${res.status}): ${serverMessageOf(res)}`)
  const started = res.json.result
  if (typeof started?.userCode !== 'string' || !USER_CODE.test(started.userCode)) throw new AzoaError('The server returned a sign-in code in an unexpected format. Nothing was stored.')
  const pageCheck = judgeVerificationUrl(apiUrl, started.verificationUrl)
  if (pageCheck === 'mismatch') throw new AzoaError('The server pointed to a sign-in page that is not the expected AZOA address. Nothing was stored.')
  return { ...started, verifier, pageCheck }
}

/** Poll the token route until the member approves. Interval is clamped to 1-30 s and the wait to 15 minutes whatever the server says. */
export async function completePairing(context, apiUrl, pairing) {
  let intervalMs = clamp(pairing.intervalSeconds ?? 5, MIN_INTERVAL_SECONDS, MAX_INTERVAL_SECONDS) * 1000
  const deadline = context.now() + clamp(pairing.expiresInSeconds ?? 600, 1, MAX_WAIT_SECONDS) * 1000
  const tokenPath = `/api/devkit/pairings/${encodeURIComponent(pairing.pairingId)}/token`

  while (context.now() < deadline) {
    const res = await rawCall(apiUrl, 'POST', tokenPath, { body: { codeVerifier: pairing.verifier }, fetchImpl: context.fetchImpl })
    const code = res.json?.code ?? res.json?.Code
    if (res.ok && res.json?.result?.key) {
      const { key, expiresAt, scopes } = res.json.result
      if (typeof key !== 'string' || !KEY_FORMAT.test(key)) throw new AzoaError('The server returned a key in an unexpected format. Nothing was stored.')
      context.store.saveSession({ apiUrl, key, expiresAt, scopes })
      return { apiUrl, expiresAt }
    }
    if (res.status === 429 || code === 'slow_down') intervalMs = Math.min(intervalMs + 5000, MAX_INTERVAL_SECONDS * 1000)
    else if (code === 'expired_token' || res.status === 410) throw new AzoaError('The sign-in code expired. Run /azoa:login again.')
    else if (code === 'DEVKIT_UNAVAILABLE') throw new AzoaError('This node does not allow coding tool sign-in: it is not a test network, or the feature is switched off.')
    else if (code === 'access_denied' && /developer access/i.test(serverMessageOf(res))) throw new AzoaError('Your account no longer has developer access. Request it on the Developer access page, then run /azoa:login again.')
    else if (code === 'access_denied' || res.status === 403) throw new AzoaError('The sign-in was denied on the approval page. Run /azoa:login again if that was a mistake.')
    else if (code !== 'authorization_pending') throw new AzoaError(`Sign-in failed (HTTP ${res.status}): ${serverMessageOf(res)}`)
    await context.sleep(intervalMs)
  }
  throw new AzoaError('The sign-in code expired. Run /azoa:login again.')
}
