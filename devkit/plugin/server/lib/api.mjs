import { requestedApiUrl } from './config.mjs'

export const NOT_SIGNED_IN = 'Not signed in. Run /azoa:login.'

/** A refusal or failure that is safe to show the member; `serverMessage` is the API's own text. */
export class AzoaError extends Error {
  constructor(message, { status, code, serverMessage } = {}) {
    super(message)
    this.status = status
    this.code = code
    this.serverMessage = serverMessage
  }
}

/** One HTTP exchange. Redirects are never followed: a redirect must not carry the key to another origin. */
export async function rawCall(apiUrl, method, path, { body, headers, key, fetchImpl = fetch, timeoutMs = 30_000 } = {}) {
  const requestHeaders = { accept: 'application/json', ...headers }
  if (body !== undefined) requestHeaders['content-type'] = 'application/json'
  if (key) requestHeaders['x-api-key'] = key
  let response
  try {
    response = await fetchImpl(new URL(path, apiUrl), {
      method,
      headers: requestHeaders,
      body: body === undefined ? undefined : JSON.stringify(body),
      redirect: 'manual',
      signal: AbortSignal.timeout(timeoutMs),
    })
  } catch {
    throw new AzoaError(`Could not reach AZOA at ${apiUrl}.`)
  }
  const text = await response.text()
  let json = null
  try { json = JSON.parse(text) } catch { /* non-JSON body */ }
  return { status: response.status, ok: response.status >= 200 && response.status < 300, json, text }
}

/** The envelope message when there is one, else a clipped body. */
export function serverMessageOf(res) {
  return res.json?.message ?? res.json?.Message ?? (res.text ? res.text.slice(0, 300) : `HTTP ${res.status}`)
}

/** Call the API as the signed-in member. Refuses when signed out, expired, or pointed at another origin than the key's. */
export async function signedCall(context, method, path, { body, headers } = {}) {
  const session = context.store.loadSession()
  if (!session) throw new AzoaError(NOT_SIGNED_IN)

  const requested = requestedApiUrl(context.env)
  if (requested && requested !== session.apiUrl) {
    throw new AzoaError(`This key was issued by ${session.apiUrl} and will not be sent to ${requested}. Run /azoa:logout, then /azoa:login against the new URL.`)
  }
  if (session.expiresAt && Date.parse(session.expiresAt) <= context.now()) {
    throw new AzoaError('The AZOA key has expired. Run /azoa:login.')
  }

  const res = await rawCall(session.apiUrl, method, path, { body, headers, key: session.key, fetchImpl: context.fetchImpl })
  if (res.status === 401) throw new AzoaError('AZOA rejected the key (expired or revoked). Run /azoa:login.', { status: 401 })
  if (!res.ok || res.json?.isError) {
    const serverMessage = serverMessageOf(res)
    throw new AzoaError(`AZOA refused (HTTP ${res.status}): ${serverMessage}`, { status: res.status, code: res.json?.code, serverMessage })
  }
  return res.json?.result ?? res.json
}
