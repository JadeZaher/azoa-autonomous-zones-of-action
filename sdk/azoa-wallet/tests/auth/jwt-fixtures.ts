// A fake AZOA OP: real ES256 keys, real signatures, served through an injected fetch (the only faked edge).
export const ISSUER = "https://issuer.azoa.test";
export const CLIENT_ID = "c_demo";
export const REDIRECT_URI = "https://rp.example.test/cb";

const encoder = new TextEncoder();

export function base64Url(input: ArrayBuffer | Uint8Array | string): string {
  const bytes = typeof input === "string" ? encoder.encode(input) : new Uint8Array(input);
  let binary = "";
  for (const byte of bytes) binary += String.fromCharCode(byte);
  return btoa(binary).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
}

export interface SigningKey {
  kid: string;
  privateKey: CryptoKey;
  publicJwk: JsonWebKey & { kid: string; alg: string; use: string };
}

export async function createSigningKey(kid: string): Promise<SigningKey> {
  const pair = await crypto.subtle.generateKey({ name: "ECDSA", namedCurve: "P-256" }, true, ["sign", "verify"]);
  const jwk = await crypto.subtle.exportKey("jwk", pair.publicKey);
  return { kid, privateKey: pair.privateKey, publicJwk: { ...jwk, kid, alg: "ES256", use: "sig" } };
}

export interface SignOptions {
  header?: Record<string, unknown>;
  /** Replace the signature with garbage of the right length. */
  corruptSignature?: boolean;
}

/** Compact JWS, ES256 raw r||s, the way the OP signs. */
export async function signJwt(key: SigningKey, payload: Record<string, unknown>, options: SignOptions = {}): Promise<string> {
  const header = { alg: "ES256", typ: "JWT", kid: key.kid, ...options.header };
  const signingInput = `${base64Url(JSON.stringify(header))}.${base64Url(JSON.stringify(payload))}`;
  const signature = options.corruptSignature
    ? new Uint8Array(64).fill(7)
    : new Uint8Array(await crypto.subtle.sign({ name: "ECDSA", hash: "SHA-256" }, key.privateKey, encoder.encode(signingInput)));
  return `${signingInput}.${base64Url(signature)}`;
}

/** Unsigned/HS256 look-alikes for the algorithm-confusion cases. */
export function forgeJwt(alg: string, payload: Record<string, unknown>, kid = "k1"): string {
  return `${base64Url(JSON.stringify({ alg, typ: "JWT", kid }))}.${base64Url(JSON.stringify(payload))}.${alg === "none" ? "" : base64Url("forged")}`;
}

export async function atHash(accessToken: string): Promise<string> {
  const digest = await crypto.subtle.digest("SHA-256", encoder.encode(accessToken));
  return base64Url(new Uint8Array(digest).slice(0, 16));
}

export const nowSeconds = (): number => Math.floor(Date.now() / 1000);

export function idTokenClaims(overrides: Record<string, unknown> = {}): Record<string, unknown> {
  const iat = nowSeconds();
  return { iss: ISSUER, sub: "pairwise-sub-1", aud: CLIENT_ID, azp: CLIENT_ID, iat, exp: iat + 300, nonce: "n", auth_time: iat, ...overrides };
}

export interface FakeOp {
  fetch: typeof fetch;
  requests: { url: string; method: string; body?: string }[];
  jwksFetches: () => number;
  /** Publish a new key set (key rotation). */
  setKeys: (...keys: SigningKey[]) => void;
}

const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { "content-type": "application/json" } });

export function createFakeOp(initialKeys: SigningKey[], tokenResponder?: (form: URLSearchParams) => Promise<unknown> | unknown): FakeOp {
  let keys = initialKeys;
  let jwksCount = 0;
  const requests: FakeOp["requests"] = [];
  const handler = async (input: RequestInfo | URL, init?: RequestInit): Promise<Response> => {
    const url = typeof input === "string" ? input : input instanceof URL ? input.toString() : input.url;
    const body = typeof init?.body === "string" ? init.body : init?.body instanceof URLSearchParams ? init.body.toString() : undefined;
    requests.push({ url, method: init?.method ?? "GET", body });
    if (url.endsWith("/.well-known/openid-configuration"))
      return json({
        issuer: ISSUER,
        authorization_endpoint: `${ISSUER}/connect/authorize`,
        token_endpoint: `${ISSUER}/connect/token`,
        userinfo_endpoint: `${ISSUER}/connect/userinfo`,
        end_session_endpoint: `${ISSUER}/connect/endsession`,
        jwks_uri: `${ISSUER}/.well-known/jwks.json`,
      });
    if (url.endsWith("/.well-known/jwks.json")) {
      jwksCount += 1;
      return json({ keys: keys.map((k) => k.publicJwk) });
    }
    if (url.endsWith("/connect/token") && tokenResponder) return json(await tokenResponder(new URLSearchParams(body)));
    return json({ error: "not_found" }, 404);
  };
  return { fetch: handler as typeof fetch, requests, jwksFetches: () => jwksCount, setKeys: (...next) => { keys = next; } };
}
