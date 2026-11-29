// `azoa-sdk/auth`: framework-free OIDC client, JWT verification and custom elements. React is `azoa-sdk/auth/react`, Node helpers `azoa-sdk/auth/node`.
export { createAzoaOidcClient } from "./oidc-client.js";
export type { AzoaOidcClient, AzoaOidcClientConfig, AzoaDiscoveryDocument, AzoaSession, AzoaPrompt } from "./oidc-client.js";
export { AzoaAuthError } from "./errors.js";
export type { AzoaAuthErrorCode } from "./errors.js";
export { createPkcePair, challengeForVerifier } from "./pkce.js";
export type { PkcePair } from "./pkce.js";
export { MemoryAuthStorage, defaultAuthStorage } from "./storage.js";
export type { AuthStorage } from "./storage.js";
export { JwksResolver } from "./jwks.js";
export type { FetchLike } from "./jwks.js";
export { verifyIdToken, verifyEs256Jwt, accessTokenHash } from "./verify-id-token.js";
export type { JwtClaims, VerifiedJwt, VerifyIdTokenOptions, VerifyJwtOptions } from "./verify-id-token.js";
export { defineAzoaElements } from "./elements/index.js";
export type { AzoaRedirectDetail, AzoaSignInElement, ApprovalStatus, AzoaApprovalDecidedDetail, AzoaApproveElement } from "./elements/index.js";
export { canonicalJson } from "./canonical-json.js";
