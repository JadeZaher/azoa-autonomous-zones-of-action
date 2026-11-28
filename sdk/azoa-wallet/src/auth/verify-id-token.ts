// ES256-only JWT verification shared by the browser client, the Node verifier and the webhook verifier.
import { AzoaAuthError } from "./errors.js";
import type { JwksResolver } from "./jwks.js";
import { base64UrlDecode, base64UrlEncode } from "./pkce.js";

export interface JwtClaims {
  iss?: string;
  sub?: string;
  aud?: string | string[];
  exp?: number;
  iat?: number;
  nbf?: number;
  jti?: string;
  nonce?: string;
  azp?: string;
  at_hash?: string;
  auth_time?: number;
  [claim: string]: unknown;
}

export interface VerifiedJwt {
  header: { alg: "ES256"; kid: string; typ?: string };
  claims: JwtClaims;
}

export interface VerifyJwtOptions {
  issuer: string;
  /** The token's `aud` must equal or contain this. */
  audience: string;
  /** Accepted JOSE `typ` values (case-insensitive); omit to accept any. */
  types?: readonly string[];
  /** Unix seconds; defaults to the current time. */
  now?: number;
  /** Clock skew tolerance in seconds (default 60). */
  skewSeconds?: number;
}

function invalid(message: string): AzoaAuthError {
  return new AzoaAuthError("invalid_token", message);
}

function decodeJsonPart(part: string): Record<string, unknown> {
  try {
    const value: unknown = JSON.parse(new TextDecoder().decode(base64UrlDecode(part)));
    if (typeof value !== "object" || value === null || Array.isArray(value)) throw new Error("not an object");
    return value as Record<string, unknown>;
  } catch {
    throw invalid("Token is not a well-formed JWT.");
  }
}

/** Verifies signature (ES256 raw r||s), `iss`, `aud`, `exp`, `iat`, `nbf`. Everything else is the caller's policy. */
export async function verifyEs256Jwt(token: string, resolver: JwksResolver, options: VerifyJwtOptions): Promise<VerifiedJwt> {
  const parts = token.split(".");
  if (parts.length !== 3 || parts.some((part) => part.length === 0)) throw invalid("Token is not a compact JWS.");
  const [encodedHeader, encodedPayload, encodedSignature] = parts as [string, string, string];
  const header = decodeJsonPart(encodedHeader);
  // Algorithm is pinned: `none`, HS* and RS* never reach key lookup.
  if (header.alg !== "ES256") throw invalid("Token algorithm must be ES256.");
  if (typeof header.kid !== "string" || header.kid.length === 0) throw invalid("Token has no key id.");
  const typ = typeof header.typ === "string" ? header.typ : undefined;
  if (options.types && !(typ !== undefined && options.types.some((allowed) => allowed.toLowerCase() === typ.toLowerCase()))) {
    throw invalid("Token type is not accepted here.");
  }

  const signature = base64UrlDecode(encodedSignature);
  if (signature.length !== 64) throw invalid("Token signature has the wrong length.");
  const key = await resolver.resolve(header.kid);
  const verified = await globalThis.crypto.subtle.verify(
    { name: "ECDSA", hash: "SHA-256" },
    key,
    signature,
    new TextEncoder().encode(`${encodedHeader}.${encodedPayload}`),
  );
  if (!verified) throw invalid("Token signature is invalid.");

  const claims = decodeJsonPart(encodedPayload) as JwtClaims;
  const now = options.now ?? Math.floor(Date.now() / 1000);
  const skew = options.skewSeconds ?? 60;
  if (claims.iss !== options.issuer) throw invalid("Token issuer does not match.");
  const audiences = Array.isArray(claims.aud) ? claims.aud : claims.aud === undefined ? [] : [claims.aud];
  if (!audiences.includes(options.audience)) throw invalid("Token audience does not match.");
  if (typeof claims.exp !== "number" || claims.exp + skew <= now) throw invalid("Token has expired.");
  if (typeof claims.iat !== "number" || claims.iat - skew > now) throw invalid("Token was issued in the future.");
  if (typeof claims.nbf === "number" && claims.nbf - skew > now) throw invalid("Token is not valid yet.");

  return { header: { alg: "ES256", kid: header.kid, ...(typ !== undefined ? { typ } : {}) }, claims };
}

/** `at_hash`: left half of SHA-256 over the ASCII access token, base64url (OIDC Core §3.1.3.6). */
export async function accessTokenHash(accessToken: string): Promise<string> {
  const digest = new Uint8Array(await globalThis.crypto.subtle.digest("SHA-256", new TextEncoder().encode(accessToken)));
  return base64UrlEncode(digest.slice(0, 16));
}

export interface VerifyIdTokenOptions {
  issuer: string;
  clientId: string;
  nonce: string;
  accessToken?: string;
  now?: number;
  skewSeconds?: number;
}

/** ID token checks: signature, `iss`, `aud`, `azp`, `exp`/`iat`, `nonce`, and `at_hash` when an access token is supplied. */
export async function verifyIdToken(idToken: string, resolver: JwksResolver, options: VerifyIdTokenOptions): Promise<JwtClaims> {
  const { claims } = await verifyEs256Jwt(idToken, resolver, {
    issuer: options.issuer,
    audience: options.clientId,
    types: ["JWT"],
    ...(options.now !== undefined ? { now: options.now } : {}),
    ...(options.skewSeconds !== undefined ? { skewSeconds: options.skewSeconds } : {}),
  });
  if (typeof claims.sub !== "string" || claims.sub.length === 0) throw invalid("ID token has no subject.");
  if (claims.azp !== options.clientId) throw invalid("ID token authorized party does not match.");
  if (claims.nonce !== options.nonce) throw invalid("ID token nonce does not match.");
  if (options.accessToken !== undefined) {
    if (claims.at_hash !== (await accessTokenHash(options.accessToken))) throw invalid("ID token at_hash does not match the access token.");
  }
  return claims;
}
