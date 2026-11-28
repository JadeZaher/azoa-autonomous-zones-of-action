// Server-side verifiers (Node >= 18, pure WebCrypto): AZOA access tokens, Express/Connect-shaped middleware, step-up webhooks.
import { AzoaAuthError } from "./errors.js";
import { JwksResolver } from "./jwks.js";
import type { FetchLike } from "./jwks.js";
import { verifyEs256Jwt } from "./verify-id-token.js";
import type { JwtClaims } from "./verify-id-token.js";

export interface VerifyAzoaTokenOptions {
  /** AZOA issuer URL (`iss`). */
  issuer: string;
  /** Expected `aud`. For access tokens this is `{issuer}/connect/userinfo`; for webhooks your `client_id`. */
  audience: string;
  /** Defaults to `{issuer}/.well-known/jwks.json`. */
  jwksUri?: string;
  fetch?: FetchLike;
  /** Unix seconds, for tests. */
  now?: number;
  skewSeconds?: number;
}

/** Access tokens share one audience (userinfo), so the token must also be bound to YOUR client via `client_id`. */
export interface VerifyAzoaAccessTokenOptions extends VerifyAzoaTokenOptions {
  /** Your registered `client_id`; a token minted for another relying party is refused. */
  clientId: string;
}

const resolvers = new Map<string, JwksResolver>();

function resolverFor(options: VerifyAzoaTokenOptions): JwksResolver {
  const issuer = options.issuer.replace(/\/+$/, "");
  const jwksUri = options.jwksUri ?? `${issuer}/.well-known/jwks.json`;
  if (options.fetch) return new JwksResolver(jwksUri, options.fetch);
  let resolver = resolvers.get(jwksUri);
  if (!resolver) {
    resolver = new JwksResolver(jwksUri, (input, init) => globalThis.fetch(input, init));
    resolvers.set(jwksUri, resolver);
  }
  return resolver;
}

function timing(options: VerifyAzoaTokenOptions): { now?: number; skewSeconds?: number } {
  return {
    ...(options.now !== undefined ? { now: options.now } : {}),
    ...(options.skewSeconds !== undefined ? { skewSeconds: options.skewSeconds } : {}),
  };
}

/** Verifies an AZOA OIDC access token (`at+jwt`, `token_use=oidc_access`). Throws `AzoaAuthError("invalid_token")`. */
export async function verifyAzoaToken(token: string, options: VerifyAzoaAccessTokenOptions, resolver: JwksResolver = resolverFor(options)): Promise<JwtClaims> {
  const { claims } = await verifyEs256Jwt(token, resolver, {
    issuer: options.issuer.replace(/\/+$/, ""),
    audience: options.audience,
    types: ["at+jwt"],
    ...timing(options),
  });
  if (claims.token_use !== "oidc_access") throw new AzoaAuthError("invalid_token", "Token is not an AZOA access token.");
  if (typeof claims.sub !== "string" || claims.sub.length === 0) throw new AzoaAuthError("invalid_token", "Token has no subject.");
  if (!options.clientId || claims.client_id !== options.clientId) throw new AzoaAuthError("invalid_token", "Token was issued to another client.");
  return claims;
}

/** Verifies a step-up webhook JWS (`azoa-webhook+jwt`) addressed to `options.audience` (your `client_id`). */
export async function verifyAzoaWebhook(jwt: string, options: VerifyAzoaTokenOptions, resolver: JwksResolver = resolverFor(options)): Promise<JwtClaims> {
  const { claims } = await verifyEs256Jwt(jwt, resolver, {
    issuer: options.issuer.replace(/\/+$/, ""),
    audience: options.audience,
    types: ["azoa-webhook+jwt"],
    ...timing(options),
  });
  if (typeof claims.type !== "string" || typeof claims.jti !== "string") {
    throw new AzoaAuthError("invalid_token", "Webhook payload is missing type or jti.");
  }
  return claims;
}

/** Structural request/response shapes so the package imports no framework. */
export interface AzoaAuthRequest {
  headers: Record<string, string | string[] | undefined>;
  azoa?: { claims: JwtClaims; sub: string };
}

export interface AzoaAuthResponse {
  status(code: number): AzoaAuthResponse;
  setHeader(name: string, value: string): unknown;
  json(body: unknown): unknown;
}

export type AzoaAuthNext = (error?: unknown) => void;

/** `(req, res, next)` middleware: 401 unless a valid bearer access token is present; sets `req.azoa`. */
export function azoaAuthMiddleware(options: VerifyAzoaAccessTokenOptions) {
  const resolver = resolverFor(options);
  return async (request: AzoaAuthRequest, response: AzoaAuthResponse, next: AzoaAuthNext): Promise<void> => {
    const header = request.headers.authorization;
    const value = Array.isArray(header) ? header[0] : header;
    const match = value ? /^Bearer\s+(\S+)$/i.exec(value) : null;
    try {
      if (!match?.[1]) throw new AzoaAuthError("invalid_token", "Missing bearer token.");
      const claims = await verifyAzoaToken(match[1], options, resolver);
      request.azoa = { claims, sub: claims.sub as string };
    } catch {
      // One identical answer for every failure: callers learn nothing about why.
      response.setHeader("WWW-Authenticate", 'Bearer error="invalid_token"');
      response.status(401).json({ error: "invalid_token" });
      return;
    }
    next();
  };
}
