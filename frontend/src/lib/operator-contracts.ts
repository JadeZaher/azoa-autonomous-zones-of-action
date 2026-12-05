export const OPERATOR_REQUEST_HEADER = "x-azoa-operator-request";
export const KYC_PROVIDER_DISPLAY_NAME_MAX_LENGTH = 80;

export interface OperatorSessionView {
    authenticated: boolean;
    username: string;
    expiresAt: string;
}

export interface OperatorSessionResponse {
    accessToken: string;
    expiresAt: string;
    username: string;
}

export interface AzoaEnvelope<T> {
    isError?: boolean;
    code?: string | null;
    message?: string | null;
    result?: T | null;
}

export interface NodeRuntimeSummary {
    environment: string;
    serviceVersion: string;
    generatedAt: string;
    persistenceReady: boolean;
}

export interface NodeOperatorIdentitySummary {
    username: string;
    credentialRevision: number;
    activatedAt: string;
    credentialUpdatedAt: string;
}

export interface KycControlSummary {
    profileCount: number;
    enabledProfileCount: number;
    readyProfileCount: number;
    pendingSubmissionCount: number;
    configuredTenantCount: number;
}

export interface NodeOperatorOverviewResponse {
    node: NodeRuntimeSummary;
    operator: NodeOperatorIdentitySummary;
    kyc: KycControlSummary;
}

export interface KycProviderProfileResponse {
    providerKey: string;
    displayName: string;
    adapterKey: string;
    enabled: boolean;
    available: boolean;
    apiKeyConfigured: boolean;
    webhookSecretConfigured: boolean;
    readinessCode: string;
    requiredConfigurationKeys: string[];
    missingConfigurationKeys: string[];
    policyVersion: string;
    assuranceLevel: string;
    version: number;
    trustRevision: number;
    updatedAt: string;
}

export interface KycProviderProfileUpdate {
    displayName: string;
    adapterKey: string;
    enabled: boolean;
    policyVersion: string;
    assuranceLevel: string;
    expectedVersion?: number;
}

export interface TenantKycSelectionResponse {
    tenantId: string;
    providerKey?: string | null;
    providerDisplayName?: string | null;
    selectionVersion: number;
    providerEnabled: boolean;
    providerAvailable: boolean;
    readinessCode: string;
    updatedAt?: string | null;
}

export interface TenantKycProviderChoiceResponse {
    providerKey: string;
    displayName: string;
    assuranceLevel: string;
    hostedVerification: boolean;
    acceptsDocumentReferences: boolean;
}

export interface OperatorTenantKycSummaryResponse extends TenantKycSelectionResponse {
    username: string;
}

/** Testing-only operator attestation of a user's KYC or a tenant's KYB. */
export interface OperatorAttestationView {
    kind: "kyc" | "kyb";
    subjectId: string;
    source: "operator-attested";
    state: "attested" | "withdrawn" | "expired";
    honoured: boolean;
    notHonouredReason: string | null;
    reason: string;
    attestedBy: string;
    attestedAt: string;
    expiresAt: string;
    withdrawnAt: string | null;
    version: number;
    posture: string;
    testingOnly: true;
    message: string;
}

export interface OperatorKycSubmissionQueueItem {
    id: string;
    userId: string;
    tenantId?: string | null;
    providerKey: string;
    status: string;
    submittedAt: string;
    expiresAt: string;
    humanReviewAllowed: boolean;
    reviewMode: "development_simulation" | "external_provider";
}

export type KycControlAuditAction =
    | "profile.trust-change"
    | "profile.metadata-change"
    | "tenant.provider-selection";

export interface KycControlAuditResponse {
    id: string;
    action: string;
    tenantId?: string | null;
    providerKey?: string | null;
    previousProviderKey?: string | null;
    version: number;
    previousDisplayName?: string | null;
    displayName?: string | null;
    previousAdapterKey?: string | null;
    adapterKey?: string | null;
    previousEnabled?: boolean | null;
    enabled?: boolean | null;
    previousPolicyVersion?: string | null;
    policyVersion?: string | null;
    previousAssuranceLevel?: string | null;
    assuranceLevel?: string | null;
    previousTrustRevision?: number | null;
    trustRevision?: number | null;
    actorUserId: string;
    occurredAt: string;
}

export interface CursorPage<T> {
    items: T[];
    nextCursor?: string | null;
}

export interface OperatorKycDecisionRequest {
    decision: "approve" | "reject";
    notes?: string;
    reason?: string;
}

/**
 * A payment the provider confirmed as cleared. OI-27: any status but Issued or Reversed is
 * somebody who paid and holds nothing for it. Mirrors `OnRampLotView` on the node
 * (`Services/Fiat/OnRamp/OnRampLotOperatorController.cs`); only the fields the board shows are
 * declared here, because a contract that restates every server field drifts on the ones nobody
 * reads.
 */
export type OperatorOnRampLot = import("azoa-sdk").OnRampLotView;

/**
 * A payment-rail delivery nothing finished. OI-65: `providerWasToldToStopRetrying` is the one
 * that needs a person — this node answered 202 and the provider will not deliver it again.
 * Mirrors `FiatEventView` (`Services/Fiat/FiatEventOperatorController.cs`).
 */
export type OperatorFiatEvent = import("azoa-sdk").FiatEventView;

export type InvitationKind = "dapp-builder" | "node-admin";
export type InvitationStatus = "pending" | "accepted" | "revoked" | "expired";

/** One platform invitation as listed by `GET /api/operator/invitations` (never carries the token). */
export interface OperatorInvitation {
    id: string;
    kind: InvitationKind;
    email?: string | null;
    displayName?: string | null;
    nodeAdminRole?: string | null;
    verified: boolean;
    status: InvitationStatus;
    createdAt: string;
    expiresAt: string;
    createdBy: string;
    acceptedAt?: string | null;
    acceptedByUserId?: string | null;
}

/** The create answer: the only response that ever carries the token and link. */
export interface OperatorInvitationCreated extends OperatorInvitation {
    token: string;
    inviteUrl: string;
    /** True when the link was mailed to the bound address. */
    emailSent?: boolean;
    emailStatus?: 'sent' | 'failed' | null;
    /** Node-admin invites only: false while no root key or active admin can activate an enrolment. */
    activationAvailable?: boolean | null;
}

export interface OperatorInvitationList {
    items: OperatorInvitation[];
    /** False while no root key or active admin holding admins.manage exists to activate a node-admin enrolment. */
    activationAvailable?: boolean;
}

/** One hash-chained node-admin audit row, as `GET /api/operator/node-audit` shows it (no detail, request id or hashes). */
export interface NodeAuditRow {
    seq: number;
    at: string;
    actor: string;
    action: string;
    target: string;
    outcome: string;
}

export interface NodeAuditPage {
    rows: NodeAuditRow[];
    headSeq: number;
    scannedRows: number;
}

export interface NodeAuditVerification {
    ok: boolean;
    fromSeq: number;
    verifiedThroughSeq: number;
    firstBrokenSeq?: number | null;
}

export interface OperatorResponse<T> {
    result: T;
}

export function operatorErrorMessage(status: number): string {
    if (status === 400) return "Check the information and try again.";
    if (status === 401)
        return "Your operator session has expired. Sign in again.";
    if (status === 403)
        return "This operator session is not allowed to perform that action.";
    if (status === 409)
        return "The node refused this in the current state (it changed, or its evidence does not support the action). Refresh and review before trying again.";
    if (status === 429)
        return "Too many attempts. Wait a moment before trying again.";
    if (status === 503) return "The node is not ready for this action yet.";
    return "The node could not complete the request. Try again.";
}

/** `GET /api/operator/custody/status`: the node's custody predicate. */
export interface CustodyStatusView {
    custodyMode: string;
    available: boolean;
    reason?: string | null;
}

/** One platform-held wallet; the API never returns key material. */
export interface SystemCustodialWallet {
    id: string;
    chain: string;
    address: string;
    label: string;
    purpose?: string | null;
    status: "active" | "archived";
    /** Admin id (UUID) or `legacy-operator`. */
    custodianAdminId: string;
    createdAt: string;
}

export interface SystemCustodialWalletList {
    items: SystemCustodialWallet[];
}
