import type { KycStatusSummary } from 'azoa-sdk'

export interface VerificationVerdict {
  verified: boolean
  /** True when the verdict is a testing-only operator attestation, never vendor evidence. */
  test: boolean
}

/** Reads the node's summary: `operator-attested` (or the test flag) marks a test verification. */
export function verdictFromSummary(summary: KycStatusSummary | null | undefined): VerificationVerdict {
  const verified = Boolean(summary?.isVerified)
  return { verified, test: verified && (summary?.source === 'operator-attested' || Boolean(summary?.attestedInTestPosture)) }
}
