import { createHash, randomBytes } from 'node:crypto'
import { AzoaError, rawCall, serverMessageOf } from './api.mjs'
import { registerSecret } from './scrub.mjs'

const base64url = (bytes) => Buffer.from(bytes).toString('base64url')

/** PKCE verifier: 32 random bytes, 43 characters. */
export const newVerifier = () => base64url(randomBytes(32))

/** S256 challenge of a verifier. */
export const challengeOf = (verifier) => base64url(createHash('sha256').update(verifier).digest())

/** Device-style pairing, steps 1 and 2 of Services/DevKit/AGENTS.md. The verifier never leaves this process. */
export async function startPairing(context, apiUrl, clientName) {
  const verifier = newVerifier()
  registerSecret(verifier)
  const res = await rawCall(apiUrl, 'POST', '/api/devkit/pairings', {
    body: { clientName, preset: 'author', codeChallenge: challengeOf(verifier) },
    fetchImpl: context.fetchImpl,
  })
  if (!res.ok || res.json?.isError) throw new AzoaError(`Could not start sign-in (HTTP ${res.status}): ${serverMessageOf(res)}`)
  const started = res.json.result
  return { ...started, verifier }
}

/** Poll the token route until the member approves. Honours the interval, slow_down and expiry; stores the key and returns who signed in. */
export async function completePairing(context, apiUrl, pairing) {
  let intervalMs = Math.max(0, (pairing.intervalSeconds ?? 5) * 1000)
  const deadline = context.now() + (pairing.expiresInSeconds ?? 600) * 1000
  const tokenPath = `/api/devkit/pairings/${encodeURIComponent(pairing.pairingId)}/token`

  while (context.now() < deadline) {
    const res = await rawCall(apiUrl, 'POST', tokenPath, { body: { codeVerifier: pairing.verifier }, fetchImpl: context.fetchImpl })
    const code = res.json?.code ?? res.json?.Code
    if (res.ok && res.json?.result?.key) {
      const { key, expiresAt, scopes } = res.json.result
      context.store.saveSession({ apiUrl, key, expiresAt, scopes })
      return { apiUrl, expiresAt }
    }
    if (res.status === 429 || code === 'slow_down') intervalMs += 5000
    else if (code === 'expired_token' || res.status === 410) throw new AzoaError('The sign-in code expired. Run /azoa:login again.')
    else if (code === 'access_denied' || res.status === 403) throw new AzoaError('The sign-in was refused: the request was denied, the account lacks developer access, or this node is not a test network.')
    else if (code !== 'authorization_pending') throw new AzoaError(`Sign-in failed (HTTP ${res.status}): ${serverMessageOf(res)}`)
    await context.sleep(intervalMs)
  }
  throw new AzoaError('The sign-in code expired. Run /azoa:login again.')
}
