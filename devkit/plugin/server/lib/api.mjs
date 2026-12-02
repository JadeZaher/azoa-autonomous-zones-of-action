import { isTrustedOrigin, normalizeApiUrl, requestedApiUrl } from './config.mjs'

export const NOT_SIGNED_IN = 'Not signed in. Run /azoa:login.'
export const UNEXPECTED_ADDRESS = 'Stored sign-in points at an unexpected address. Run /azoa:login again.'

const MAX_BODY_BYTES = 1024 * 1024

/** A refusal or failure that is safe to show the member; `serverMessage` is the API's own (untrusted) text, kept apart from ours. */
export class AzoaError extends Error {
  constructor(message, { status, code, serverMessage } = {}) {
    super(message)
    this.status = status
    this.code = code
    this.serverMessage = serverMessage
  }
}

/** Read a body, aborting the transfer once it passes the cap. */
async function readCapped(response, controller) {
  const declared = Number(response.headers.get('content-length'))
  if (declared > MAX_BODY_BYTES) { controller.abort(); throw new AzoaError('The server response was too large and was dropped.') }
  if (!response.body) return ''
  const chunks = []
  let size = 0
  for await (const chunk of response.body) {
    size += chunk.length
    if (size > MAX_BODY_BYTES) { controller.abort(); throw new AzoaError('The server response was too large and was dropped.') }
    chunks.push(chunk)
  }
  return Buffer.concat(chunks).toString('utf8')
}

/** One HTTP exchange. Redirects are never followed: a redirect must not carry the key to another origin. */
export async function rawCall(apiUrl, method, path, { body, headers, key, fetchImpl = fetch, timeoutMs = 30_000 } = {}) {
  const requestHeaders = { accept: 'application/json', ...headers }
  if (body !== undefined) requestHeaders['content-type'] = 'application/json'
  if (key) requestHeaders['x-api-key'] = key
  const controller = new AbortController()
  const signal = AbortSignal.any([controller.signal, AbortSignal.timeout(timeoutMs)])
  let response
  try {
    response = await fetchImpl(new URL(path, apiUrl), {
      method,
      headers: requestHeaders,
      body: body === undefined ? undefined : JSON.stringify(body),
      redirect: 'manual',
      signal,
    })
  } catch {
    throw new AzoaError(`Could not reach AZOA at ${apiUrl}.`)
  }
  let text
  try {
    text = await readCapped(response, controller)
  } catch (error) {
    throw error instanceof AzoaError ? error : new AzoaError(`Could not read the response from ${apiUrl}.`)
  }
  let json = null
  try { json = JSON.parse(text) } catch { /* non-JSON body */ }
  return { status: response.status, ok: response.status >= 200 && response.status < 300, json, text }
}

/** The envelope message when there is one, else a clipped body. */
export function serverMessageOf(res) {
  return res.json?.message ?? res.json?.Message ?? (res.text ? res.text.slice(0, 300) : `HTTP ${res.status}`)
}

/**
 * Call the API as the signed-in member. The stored apiUrl is never trusted as-is: it must be the default origin, loopback,
 * or the origin the launching environment named (AZOA_API_URL). Anything else is refused before a byte is sent.
 */
export async function signedCall(context, method, path, { body, headers } = {}) {
  const session = context.store.loadSession()
  if (!session) throw new AzoaError(NOT_SIGNED_IN)

  if (!isTrustedOrigin(session.apiUrl, context.env)) throw new AzoaError(UNEXPECTED_ADDRESS)
  const origin = normalizeApiUrl(session.apiUrl)
  const requested = requestedApiUrl(context.env)
  if (requested && requested !== origin) {
    throw new AzoaError(`This key was issued by ${origin} and will not be sent to ${requested}. Run /azoa:logout, then /azoa:login against the new URL.`)
  }
  if (session.expiresAt && Date.parse(session.expiresAt) <= context.now()) {
    throw new AzoaError('The AZOA key has expired. Run /azoa:login.')
  }

  const res = await rawCall(origin, method, path, { body, headers, key: session.key, fetchImpl: context.fetchImpl })
  if (res.status === 401) throw new AzoaError('AZOA rejected the key (expired or revoked). Run /azoa:login.', { status: 401 })
  if (!res.ok || res.json?.isError) {
    throw new AzoaError(`AZOA refused the request (HTTP ${res.status}).`, { status: res.status, code: res.json?.code, serverMessage: serverMessageOf(res) })
  }
  return res.json?.result ?? res.json
}
