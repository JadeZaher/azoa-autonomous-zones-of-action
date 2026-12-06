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
  /** Present when an AI tool asks to connect to AZOA over MCP; `clientDomain` is then the host its metadata came from. */
  connector?: { resource: string; resourceName: string }
}

/** One permission an AI tool asks for; `optional` ones start unticked. */
export interface ConnectorScopeOffer {
  scope: string
  description: string
  optional: boolean
  available: boolean
  unavailableReason?: string | null
}

/** A connected AI tool on the account page. */
export interface ConnectorView {
  grantId: string
  clientName: string
  clientHost: string
  scopes: string[]
  connectedAt: string
  lastUsedAt?: string | null
  expiresAt: string
  alwaysAllowed: { confirmationId: string; workflowName: string; versionHash: string; expiresAt: string }[]
  publishedWorkflows?: { workflowId: string; name: string; status: string; publishedAt?: string | null }[]
}

export interface AuthorizeContext {
  membershipExists: boolean
  consentRequired: boolean
  azoaScopeOffered: boolean
  emailOffered: boolean
  emailProven: boolean
  tenantName: string
  connectorScopes?: ConnectorScopeOffer[]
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
  /** Set while a newly added device is still inside the new-device delay: when it can first approve. */
  canApproveFrom?: string | null
}

/** One entry of `GET /api/stepup/devices/events`; `notification` is the outcome of the email the member was sent, when one was attempted. */
export interface DeviceEventView {
  deviceId: string
  deviceLabel: string
  event: 'added' | 'removal_requested' | 'removed'
  notification?: 'sent' | 'failed' | 'skipped' | null
  occurredAt: string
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

export type ApiOutcome<T> = { ok: true; value: T } | { ok: false; message: string; status?: number; code?: string; retryAfterSeconds?: number }

/** The connect/* routes answer bare JSON (or 204), never an `AZOAResult`, so they are read with `requestBare`. */
async function call<T>(method: string, path: string, body?: unknown): Promise<ApiOutcome<T>> {
  try {
    const result = await azoa.api.requestBare<T>(method, path, body)
    if (isOk(result)) return { ok: true, value: result.value }
    const error: SdkError = result.error
    return { ok: false, message: userFacingMessage(error), status: error.status, code: error.serverCode, retryAfterSeconds: error.retryAfterSeconds }
  } catch {
    return { ok: false, message: 'The answer did not arrive. Try again.' }
  }
}

/** The step-up routes answer an `AZOAResult` envelope. */
async function callEnvelope<T>(method: string, path: string, body?: unknown): Promise<ApiOutcome<T>> {
  try {
    const result = await azoa.api.request<T>(method, path, body)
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
  readRequest: (requestId: string) => call<AuthorizeRequestPublic>('GET', `/connect/authorize/${id(requestId)}`),
  readContext: (requestId: string) => call<AuthorizeContext>('GET', `/connect/authorize/${id(requestId)}/context`),
  complete: (requestId: string, body: { shareAzoaId: boolean | null; consent: boolean; grantExecute?: boolean }) =>
    call<{ redirectUri: string }>('POST', `/connect/authorize/${id(requestId)}/complete`, body),
  deny: (requestId: string) => call<{ redirectUri: string }>('POST', `/connect/authorize/${id(requestId)}/deny`),
  completeEndSession: (requestId: string) =>
    call<{ redirectUri?: string }>('POST', `/connect/endsession/${id(requestId)}/complete`),

  /** Client-scoped signup bound to this pending request; never the open `/api/auth/register`. */
  signUp: (requestId: string, body: { username: string; email: string; password: string }) =>
    call<unknown>('POST', `/connect/authorize/${id(requestId)}/signup`, body),

  startEmailProof: () => call<unknown>('POST', '/connect/account/email-proof'),
  confirmEmailProof: (code: string) => call<unknown>('POST', '/connect/account/email-proof/confirm', { code }),

  listMemberships: () => listBare<MembershipView>('/connect/account/memberships'),
  setSharing: (tenantId: string, shareAzoaId: boolean) =>
    call<unknown>('PUT', `/connect/account/memberships/${id(tenantId)}/sharing`, { shareAzoaId }),
  leaveSite: (tenantId: string) => call<unknown>('DELETE', `/connect/account/memberships/${id(tenantId)}`),

  listConnectors: () => listBare<ConnectorView>('/connect/account/connectors'),
  disconnect: (grantId: string) => call<unknown>('DELETE', `/connect/account/connectors/${id(grantId)}`),

  listPendingApprovals: () => listBare<PendingApprovalView>('/api/approvals'),
  readMemberRun: (runId: string) => call<MemberRunView>('GET', `/api/approvals/runs/${id(runId)}`),
  completeMemberStep: (runId: string, executionId: string, digest: string, alsoAllowThisKind = false) =>
    call<unknown>('POST', `/api/approvals/runs/${id(runId)}/steps/${id(executionId)}/approve`, { digest, alsoAllowThisKind }),
  requestDeviceApproval: (runId: string, executionId: string, digest: string) =>
    call<DeviceApprovalRequestView>('POST', `/api/approvals/runs/${id(runId)}/steps/${id(executionId)}/device-request`, { digest }),
  /** 204 = stopped and the waiting step never ran; 200 carries a message when a step had already run; 409 already ended. */
  cancelMemberRun: (runId: string) => call<MemberStopView | undefined>('POST', `/api/approvals/runs/${id(runId)}/stop`, {}),
  readRunConfirmation: (confirmationId: string) => call<RunConfirmationView>('GET', `/api/approvals/start/${id(confirmationId)}`),
  decideRunConfirmation: (confirmationId: string, confirm: boolean, always = false) =>
    call<unknown>('POST', `/api/approvals/start/${id(confirmationId)}/${confirm ? 'confirm' : 'decline'}`, { always }),
  listPreauthorisations: () => listBare<PreauthorisationView>('/api/approvals/preauthorisations'),
  revokePreauthorisation: (preauthorisationId: string) => call<unknown>('DELETE', `/api/approvals/preauthorisations/${id(preauthorisationId)}`),
  revokeAlwaysAllowed: (grantId: string, confirmationId: string) =>
    call<unknown>('DELETE', `/connect/account/connectors/${id(grantId)}/always-allowed/${id(confirmationId)}`),

  listDevices: () => listBare<DeviceView>('/api/stepup/devices'),
  listDeviceEvents: () => listBare<DeviceEventView>('/api/stepup/devices/events'),
  createEnrolmentToken: () => callEnvelope<EnrolmentTokenView>('POST', '/api/stepup/enrolment-tokens', {}),
  readEnrolment: (approvalId: string) => callEnvelope<EnrolmentStatusView>('GET', `/api/stepup/enrolment-tokens/${id(approvalId)}`),
  requestDeviceRemoval: (deviceId: string) => callEnvelope<unknown>('POST', `/api/stepup/devices/${id(deviceId)}/removal`),
  cancelDeviceRemoval: (deviceId: string) => callEnvelope<unknown>('DELETE', `/api/stepup/devices/${id(deviceId)}/removal`),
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

/** `GET /api/approvals`: every step waiting for the member, across runs. */
export interface PendingApprovalView {
  approvalId: string
  runId: string
  executionId: string
  workflowName: string
  stepKind: string
  title: string
  tier: 'session' | 'device'
  expiresAt: string
  askedBy?: { clientName: string; clientHost: string } | null
}

/** `POST …/device-request`: `DEVICE_REQUIRED` when no authenticator is enrolled. */
export interface DeviceApprovalRequestView {
  state: 'requested' | 'DEVICE_REQUIRED'
  deviceApprovalId: string | null
  expiresAt: string | null
  message: string
}

/** `GET /api/approvals/preauthorisations`: a standing yes for one step kind of one workflow version on one connection. */
export interface PreauthorisationView {
  id: string
  grantId: string
  clientHost: string
  workflowName: string
  versionHash: string
  stepKind: string
  /** The step as the member approved it (its title), so the standing yes is for that step, not the kind. */
  title: string
  expiresAt: string
}

/** `POST …/stop` answers 200 with this body when steps had already run (`code` is `RUN_STOPPED_AFTER_STEPS_RAN`); 204 means none did. */
export interface MemberStopView {
  code?: string
  message?: string
  stepsAlreadyRan?: boolean
  steps?: { nodeId: string; kind: string; name: string }[]
}

/** `GET /api/approvals/runs/{id}`: node-authored title and facts first; the author's names are secondary. */
export interface MemberRunView {
  runId: string
  status: string
  startedAt: string
  startedBy?: { clientName: string; clientHost: string } | null
  authorWorkflowName: string
  waitingForYou: {
    executionId: string
    stepKind: string
    title: string
    facts: { label: string; value: string; freeText?: boolean }[]
    approvable: boolean
    digest: string
    authorStepName: string
    tier: 'session' | 'device'
    expiresAt: string
    deviceApprovalId?: string | null
    deviceApprovalStatus?: string | null
    canPreAuthorise: boolean
    /** A first-party page where the member can do a step this page cannot approve (path inside the app). */
    link?: string | null
  }[]
}

/** `GET /api/approvals/start/{id}`: describes the confirmed version. */
export interface RunConfirmationView {
  confirmationId: string
  status: 'pending' | 'confirmed' | 'declined' | 'used' | 'revoked'
  kind: 'once' | 'standing'
  expiresAt: string
  stillPublished: boolean
  publisherName: string
  versionHash: string
  askedBy?: { clientName: string; clientHost: string } | null
  stepKinds: string[]
  pausesForYou: string[]
  authorWorkflowName: string
}
