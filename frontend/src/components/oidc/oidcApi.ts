import { azoa, isOk } from '@/lib/azoa'
import { userFacingMessage, type SdkError } from 'azoa-sdk'

/** Typed calls to the OIDC provider and step-up routes; see docs/design/oidc-provider.md §2.1, §3.4. */

export interface AuthorizeRequestPublic {
  clientName: string
  clientDomain: string
  firstParty: boolean
  prompt: string[]
  /** True only for a `prompt=create` request whose site is allowed to create accounts. */
  canCreateAccount: boolean
}

export interface AuthorizeContext {
  membershipExists: boolean
  consentRequired: boolean
  azoaScopeOffered: boolean
  emailOffered: boolean
  emailProven: boolean
  tenantName: string
}

export interface MembershipView {
  tenantId: string
  name: string
  domain?: string
  status: 'active' | 'left' | 'ended_by_site'
  canSee: string[]
  shareAzoaId: boolean
  firstParty: boolean
}

export interface DeviceView {
  deviceId: string
  label: string
  state: 'active' | 'removal_pending' | 'removed'
  enrolledAt: string
  removalEffectiveAt?: string
}

export interface EnrolmentTokenView {
  token?: string
  expiresAt: string
  approvalId?: string
  fingerprint?: string
}

export interface EnrolmentStatusView {
  status: 'pending' | 'approved' | 'rejected' | 'expired'
  token?: string
}

export type ApiOutcome<T> = { ok: true; value: T } | { ok: false; message: string; status?: number; code?: string }

async function call<T>(method: string, path: string, body?: unknown, anonymous = false): Promise<ApiOutcome<T>> {
  try {
    const result = await azoa.api.request<T>(method, path, body, false, undefined, anonymous)
    if (isOk(result)) return { ok: true, value: result.value }
    const error: SdkError = result.error
    return { ok: false, message: userFacingMessage(error), status: error.status, code: error.serverCode }
  } catch {
    return { ok: false, message: 'The answer did not arrive. Try again.' }
  }
}

/** The list reads answer a bare JSON array, not an `AZOAResult`; `call` would read it as no value and leave the page loading. */
async function listBare<T>(path: string): Promise<ApiOutcome<T[]>> {
  try {
    const result = await azoa.api.requestBare<unknown>('GET', path)
    if (!isOk(result)) {
      const error: SdkError = result.error
      return { ok: false, message: userFacingMessage(error), status: error.status, code: error.serverCode }
    }
    return Array.isArray(result.value) ? { ok: true, value: result.value as T[] } : { ok: false, message: 'The answer did not arrive. Try again.' }
  } catch {
    return { ok: false, message: 'The answer did not arrive. Try again.' }
  }
}

const id = encodeURIComponent

export const oidcApi = {
  readRequest: (requestId: string) => call<AuthorizeRequestPublic>('GET', `/connect/authorize/${id(requestId)}`, undefined, true),
  readContext: (requestId: string) => call<AuthorizeContext>('GET', `/connect/authorize/${id(requestId)}/context`),
  complete: (requestId: string, body: { shareAzoaId: boolean | null; consent: boolean }) =>
    call<{ redirectUri: string }>('POST', `/connect/authorize/${id(requestId)}/complete`, body),
  deny: (requestId: string) => call<{ redirectUri: string }>('POST', `/connect/authorize/${id(requestId)}/deny`),
  completeEndSession: (requestId: string) =>
    call<{ redirectUri?: string }>('POST', `/connect/endsession/${id(requestId)}/complete`, undefined, true),

  /** Client-scoped signup bound to this pending request; never the open `/api/auth/register`. */
  signUp: (requestId: string, body: { username: string; email: string; password: string }) =>
    call<unknown>('POST', `/connect/authorize/${id(requestId)}/signup`, body, true),

  startEmailProof: () => call<unknown>('POST', '/connect/account/email-proof'),
  confirmEmailProof: (code: string) => call<unknown>('POST', '/connect/account/email-proof/confirm', { code }),

  listMemberships: () => listBare<MembershipView>('/connect/account/memberships'),
  setSharing: (tenantId: string, shareAzoaId: boolean) =>
    call<unknown>('PUT', `/connect/account/memberships/${id(tenantId)}/sharing`, { shareAzoaId }),
  leaveSite: (tenantId: string) => call<unknown>('DELETE', `/connect/account/memberships/${id(tenantId)}`),

  listDevices: () => listBare<DeviceView>('/api/stepup/devices'),
  createEnrolmentToken: () => call<EnrolmentTokenView>('POST', '/api/stepup/enrolment-tokens', {}),
  readEnrolment: (approvalId: string) => call<EnrolmentStatusView>('GET', `/api/stepup/enrolment-tokens/${id(approvalId)}`),
  requestDeviceRemoval: (deviceId: string) => call<unknown>('POST', `/api/stepup/devices/${id(deviceId)}/removal`),
  cancelDeviceRemoval: (deviceId: string) => call<unknown>('DELETE', `/api/stepup/devices/${id(deviceId)}/removal`),
}

/** Follows only http(s) redirects; the server already exact-matched the registered URI. */
export function navigateToClient(redirectUri: string): boolean {
  try {
    const url = new URL(redirectUri)
    if (url.protocol !== 'https:' && url.protocol !== 'http:') return false
    window.location.assign(url.toString())
    return true
  } catch { return false }
}
