/** Mirrors `KycStatus` (Models/Kyc/KycEnums.cs); string-serialized as written. */
export type KycStatus =
  | "PENDING"
  | "PENDING_VENDOR_CREDENTIALS"
  | "IN_REVIEW"
  | "APPROVED"
  | "REJECTED"
  | "EXPIRED";

/** Mirrors `KycProvider`. */
export type KycProviderKind = "MANUAL" | "VERIFF" | "GENERIC_HOSTED" | "IDENTOMAT" | "DIDIT" | "UNAVAILABLE";

/** `POST /api/kyc/session`: the hosted verification to send the person to. */
export interface KycSessionStart {
  provider: KycProviderKind;
  providerKey: string;
  hostedVerification: boolean;
  acceptsDocumentReferences: boolean;
  developmentSimulation: boolean;
  providerSessionId?: string | null;
  verificationUrl?: string | null;
  expiresAt?: string | null;
  instructions?: string | null;
}

/** `GET /api/kyc/status/summary`: the caller's verdict, vendor-approved or (testing only) operator-attested. */
export interface KycStatusSummary {
  hasSubmission: boolean;
  isVerified: boolean;
  status?: string | null;
  expiresAt?: string | null;
  /** `vendor` or `operator-attested` when verified; null otherwise. */
  source?: string | null;
  /** True when `isVerified` rests on a testing-only operator attestation, never vendor evidence. */
  attestedInTestPosture: boolean;
  /** True while an email-bound invitation waits on the mailbox proof; route to /confirm-email. */
  awaitingEmailProof?: boolean;
}

/** `GET /api/kyc/status` and `POST /api/kyc/refresh`: the caller's own verification. */
export interface KycSubmission {
  id: string;
  userId: string;
  tenantId?: string | null;
  provider: KycProviderKind;
  providerKey: string;
  status: KycStatus;
  rejectionReason?: string | null;
  providerSessionId?: string | null;
  hostedVerification: boolean;
  verificationUrl?: string | null;
  sessionInstructions?: string | null;
  submittedAt: string;
  reviewedAt?: string | null;
  expiresAt?: string | null;
  createdDate: string;
  modifiedDate?: string | null;
}

/** `POST /api/operator/hosted-sessions/{id}/refresh` (Identomat KYC/KYB included). */
export interface HostedSessionRefreshReceipt { sessionId: string; status: string; providerKey: string }

/**
 * `POST /api/wallet/{id}/ownership-challenge`: the purpose-bound `AZOA-WALLET-OWNERSHIP-v1` text the
 * external wallet signs (RV-L4-03). `message` names this exact user+wallet, so it is never satisfied
 * by a login signature; echo it verbatim back to `proveWalletOwnership`.
 */
export interface WalletOwnershipChallenge { address: string; chainType: string; nonce: string; message: string; expiresAt: string }

/** `POST /api/wallet/{id}/ownership-proof` result: the signature verified against the named challenge. */
export interface WalletOwnershipProof { userId: string; walletId: string; chainType: string; address: string; provenAt: string }
