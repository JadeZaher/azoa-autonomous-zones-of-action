// Typed failures for the OIDC client and verifiers; `code` is stable, `message` is for logs.
export type AzoaAuthErrorCode =
  | "discovery_failed"
  | "invalid_state"
  | "invalid_callback"
  | "authorization_error"
  | "token_exchange_failed"
  | "invalid_token"
  | "not_signed_in"
  | "userinfo_failed";

export class AzoaAuthError extends Error {
  readonly code: AzoaAuthErrorCode;
  /** Provider `error` parameter (RFC 6749 §4.1.2.1) when the failure came from the authorization server. */
  readonly providerError?: string;

  constructor(code: AzoaAuthErrorCode, message: string, providerError?: string) {
    super(message);
    this.name = "AzoaAuthError";
    this.code = code;
    if (providerError !== undefined) this.providerError = providerError;
  }
}
