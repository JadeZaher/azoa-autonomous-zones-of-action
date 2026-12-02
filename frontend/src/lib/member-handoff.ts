import { azoa } from './azoa'

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i

/** Captures the invitation once and removes it from browser history before any network call. */
export function takeHandoffFragment(): { requestId: string; targetUserId: string; token: string } | null {
  const fragment = new URLSearchParams(window.location.hash.slice(1))
  window.history.replaceState(null, '', window.location.pathname)
  const requestId = fragment.get('requestId') ?? ''
  const targetUserId = fragment.get('targetUserId') ?? ''
  const token = fragment.get('token') ?? ''
  return UUID.test(requestId) && (!targetUserId || UUID.test(targetUserId)) && token.length <= 512
    ? { requestId, targetUserId, token } : null
}

/** Restores the already-chosen account credential after an uncertain claim response. */
export async function recoverClaimLogin(targetUserId: string, password: string): Promise<boolean> {
  const login = await azoa.api.loginClaimedMember(targetUserId, password)
  if (!login.ok) return false
  await azoa.session.acceptAuthenticationToken(login.value, targetUserId)
  return true
}

/** The account id a login token was issued for, read without trusting it; the server re-proves the account on every call. */
export function subjectOfToken(token: string): string | null {
  try {
    const payload = JSON.parse(atob(token.split('.')[1].replace(/-/g, '+').replace(/_/g, '/'))) as { sub?: unknown }
    return typeof payload.sub === 'string' && UUID.test(payload.sub) ? payload.sub : null
  } catch { return null }
}
