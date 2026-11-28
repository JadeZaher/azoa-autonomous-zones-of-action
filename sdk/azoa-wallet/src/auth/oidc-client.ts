// Browser OIDC relying-party client: authorization code + PKCE (S256) against the AZOA provider. The host navigates; this never sets `location`.
import { AzoaAuthError } from "./errors.js";
import { JwksResolver } from "./jwks.js";
import type { FetchLike } from "./jwks.js";
import { createPkcePair, randomUrlSafe } from "./pkce.js";
import { defaultAuthStorage, savePending, takePending } from "./storage.js";
import type { AuthStorage } from "./storage.js";
import { verifyIdToken } from "./verify-id-token.js";
import type { JwtClaims } from "./verify-id-token.js";

export type AzoaPrompt = "login" | "create" | "consent";

export interface AzoaOidcClientConfig {
  /** The AZOA OIDC issuer URL (matches `iss` in tokens). */
  issuer: string;
  clientId: string;
  /** Exact-match registered redirect URI. */
  redirectUri: string;
  postLogoutRedirectUri?: string;
  /** Space-separated; `openid` is always included. Default `openid`. */
  scope?: string;
  /** Holds state/nonce/verifier across the redirect; default `sessionStorage`, else memory. */
  storage?: AuthStorage;
  fetch?: FetchLike;
  /** Unix-millisecond clock, for tests. */
  now?: () => number;
}

export interface AzoaDiscoveryDocument {
  issuer: string;
  authorization_endpoint: string;
  token_endpoint: string;
  jwks_uri: string;
  userinfo_endpoint?: string;
  end_session_endpoint?: string;
}

/** Identity key is `iss` + `sub`. Never link or merge accounts by `email`. */
export interface AzoaSession {
  claims: JwtClaims;
  accessToken: string;
  /** Unix milliseconds. */
  expiresAt: number;
}

export interface AzoaOidcClient {
  discover(): Promise<AzoaDiscoveryDocument>;
  /** Returns the authorization URL for the host to navigate to. */
  startSignIn(options?: { prompt?: AzoaPrompt | readonly AzoaPrompt[] }): Promise<string>;
  /** Handles the redirect back; each `state` is accepted once. */
  handleCallback(callbackUrl: string | URL): Promise<AzoaSession>;
  getSession(): AzoaSession | null;
  getUserInfo(): Promise<JwtClaims>;
  /** Clears the local session and returns the end-session URL for the host to navigate to. */
  startSignOut(): Promise<string>;
}

function fail(code: ConstructorParameters<typeof AzoaAuthError>[0], message: string, providerError?: string): AzoaAuthError {
  return new AzoaAuthError(code, message, providerError);
}

function readDiscovery(value: unknown, issuer: string): AzoaDiscoveryDocument {
  const doc = (typeof value === "object" && value !== null ? value : {}) as Record<string, unknown>;
  const text = (name: string): string | undefined => (typeof doc[name] === "string" ? (doc[name] as string) : undefined);
  const authorization = text("authorization_endpoint");
  const token = text("token_endpoint");
  const jwks = text("jwks_uri");
  if (text("issuer") !== issuer || !authorization || !token || !jwks) {
    throw fail("discovery_failed", "Discovery document is incomplete or names a different issuer.");
  }
  const userinfo = text("userinfo_endpoint");
  const endSession = text("end_session_endpoint");
  return {
    issuer,
    authorization_endpoint: authorization,
    token_endpoint: token,
    jwks_uri: jwks,
    ...(userinfo ? { userinfo_endpoint: userinfo } : {}),
    ...(endSession ? { end_session_endpoint: endSession } : {}),
  };
}

export function createAzoaOidcClient(config: AzoaOidcClientConfig): AzoaOidcClient {
  const issuer = config.issuer.replace(/\/+$/, "");
  const storage = config.storage ?? defaultAuthStorage();
  const fetchImpl: FetchLike = config.fetch ?? ((input, init) => globalThis.fetch(input, init));
  const clock = config.now ?? (() => Date.now());
  const scopes = new Set(["openid", ...(config.scope ?? "openid").split(/\s+/).filter(Boolean)]);

  let discovery: Promise<AzoaDiscoveryDocument> | null = null;
  let resolver: JwksResolver | null = null;
  let session: AzoaSession | null = null;
  let idTokenForHint: string | null = null;

  const discover = (): Promise<AzoaDiscoveryDocument> => {
    discovery ??= (async () => {
      const response = await fetchImpl(`${issuer}/.well-known/openid-configuration`, { headers: { accept: "application/json" } });
      if (!response.ok) throw fail("discovery_failed", `Discovery request failed (${response.status}).`);
      return readDiscovery(await response.json(), issuer);
    })().catch((error: unknown) => {
      discovery = null;
      throw error;
    });
    return discovery;
  };

  const jwks = async (): Promise<JwksResolver> => {
    resolver ??= new JwksResolver((await discover()).jwks_uri, fetchImpl);
    return resolver;
  };

  return {
    discover,

    async startSignIn(options) {
      const document = await discover();
      const pkce = await createPkcePair();
      const state = randomUrlSafe(16);
      const nonce = randomUrlSafe(16);
      savePending(storage, state, { verifier: pkce.verifier, nonce, redirectUri: config.redirectUri, createdAt: clock() });
      const url = new URL(document.authorization_endpoint);
      url.searchParams.set("response_type", "code");
      url.searchParams.set("client_id", config.clientId);
      url.searchParams.set("redirect_uri", config.redirectUri);
      url.searchParams.set("scope", [...scopes].join(" "));
      url.searchParams.set("state", state);
      url.searchParams.set("nonce", nonce);
      url.searchParams.set("code_challenge", pkce.challenge);
      url.searchParams.set("code_challenge_method", pkce.method);
      const prompt = options?.prompt === undefined ? [] : Array.isArray(options.prompt) ? options.prompt : [options.prompt];
      if (prompt.length > 0) url.searchParams.set("prompt", prompt.join(" "));
      return url.toString();
    },

    async handleCallback(callbackUrl) {
      const params = new URL(callbackUrl.toString()).searchParams;
      const state = params.get("state");
      if (!state) throw fail("invalid_callback", "Callback has no state.");
      // Consumed before anything else: a replayed or forged callback finds nothing.
      const pending = takePending(storage, state, clock());
      if (!pending) throw fail("invalid_state", "Callback state is unknown, expired or already used.");
      const providerError = params.get("error");
      if (providerError) throw fail("authorization_error", params.get("error_description") ?? providerError, providerError);
      const returnedIssuer = params.get("iss");
      if (returnedIssuer !== null && returnedIssuer !== issuer) throw fail("invalid_callback", "Callback issuer does not match.");
      const code = params.get("code");
      if (!code) throw fail("invalid_callback", "Callback has no authorization code.");

      const document = await discover();
      const response = await fetchImpl(document.token_endpoint, {
        method: "POST",
        headers: { "content-type": "application/x-www-form-urlencoded", accept: "application/json" },
        body: new URLSearchParams({
          grant_type: "authorization_code",
          code,
          redirect_uri: pending.redirectUri,
          client_id: config.clientId,
          code_verifier: pending.verifier,
        }).toString(),
      });
      const body = (await response.json().catch(() => ({}))) as Record<string, unknown>;
      if (!response.ok) {
        const oauthError = typeof body.error === "string" ? body.error : undefined;
        throw fail("token_exchange_failed", `Token request failed (${response.status}).`, oauthError);
      }
      const accessToken = body.access_token;
      const idToken = body.id_token;
      const expiresIn = typeof body.expires_in === "number" ? body.expires_in : 0;
      if (typeof accessToken !== "string" || typeof idToken !== "string" || String(body.token_type).toLowerCase() !== "bearer") {
        throw fail("token_exchange_failed", "Token response is missing required fields.");
      }
      const claims = await verifyIdToken(idToken, await jwks(), {
        issuer,
        clientId: config.clientId,
        nonce: pending.nonce,
        accessToken,
        now: Math.floor(clock() / 1000),
      });
      idTokenForHint = idToken;
      session = { claims, accessToken, expiresAt: clock() + expiresIn * 1000 };
      return session;
    },

    getSession() {
      return session;
    },

    async getUserInfo() {
      if (!session) throw fail("not_signed_in", "No active session.");
      const endpoint = (await discover()).userinfo_endpoint;
      if (!endpoint) throw fail("userinfo_failed", "Provider has no userinfo endpoint.");
      const response = await fetchImpl(endpoint, { headers: { authorization: `Bearer ${session.accessToken}`, accept: "application/json" } });
      if (!response.ok) throw fail("userinfo_failed", `Userinfo request failed (${response.status}).`);
      const claims = (await response.json()) as JwtClaims;
      // OIDC Core §5.3.2: the userinfo subject must match the ID token's.
      if (claims.sub !== session.claims.sub) throw fail("userinfo_failed", "Userinfo subject does not match the ID token.");
      return claims;
    },

    async startSignOut() {
      const endpoint = (await discover()).end_session_endpoint;
      if (!endpoint) throw fail("discovery_failed", "Provider has no end-session endpoint.");
      const url = new URL(endpoint);
      if (idTokenForHint) url.searchParams.set("id_token_hint", idTokenForHint);
      url.searchParams.set("client_id", config.clientId);
      if (config.postLogoutRedirectUri) url.searchParams.set("post_logout_redirect_uri", config.postLogoutRedirectUri);
      session = null;
      idTokenForHint = null;
      return url.toString();
    },
  };
}
