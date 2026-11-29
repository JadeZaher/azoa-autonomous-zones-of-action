import { beforeEach, describe, expect, it } from "vitest";
import { createAzoaOidcClient } from "../../src/auth/oidc-client.js";
import { CLIENT_ID, ISSUER, REDIRECT_URI, atHash, createFakeOp, createSigningKey, idTokenClaims, signJwt } from "./jwt-fixtures.js";
import type { FakeOp, SigningKey } from "./jwt-fixtures.js";

function memoryStorage(): Storage {
  const data = new Map<string, string>();
  return {
    get length() { return data.size; },
    clear: () => data.clear(),
    getItem: (key) => data.get(key) ?? null,
    key: (index) => [...data.keys()][index] ?? null,
    removeItem: (key) => { data.delete(key); },
    setItem: (key, value) => { data.set(key, value); },
  };
}

let key: SigningKey;
let op: FakeOp;
let nonceToEcho: string;

beforeEach(async () => {
  key = await createSigningKey("k1");
  nonceToEcho = "";
  op = createFakeOp([key], async (form) => {
    const accessToken = "access-token-1";
    return {
      token_type: "Bearer",
      expires_in: 600,
      access_token: accessToken,
      id_token: await signJwt(key, idTokenClaims({ nonce: nonceToEcho, at_hash: await atHash(accessToken) })),
    };
  });
});

const newClient = () =>
  createAzoaOidcClient({ issuer: ISSUER, clientId: CLIENT_ID, redirectUri: REDIRECT_URI, storage: memoryStorage(), fetch: op.fetch });

describe("authorization-code + PKCE flow", () => {
  it("builds an S256 authorize URL with state, nonce and no secret", async () => {
    const client = newClient();

    const url = new URL(await client.startSignIn({ prompt: "create" }));

    expect(url.origin + url.pathname).toBe(`${ISSUER}/connect/authorize`);
    expect(Object.fromEntries(url.searchParams)).toMatchObject({
      response_type: "code",
      client_id: CLIENT_ID,
      redirect_uri: REDIRECT_URI,
      code_challenge_method: "S256",
      prompt: "create",
    });
    expect(url.searchParams.get("scope")).toContain("openid");
    for (const required of ["state", "nonce"]) expect(url.searchParams.get(required)).toMatch(/^[A-Za-z0-9_-]{16,}$/);
    expect(url.searchParams.get("code_challenge")).toMatch(/^[A-Za-z0-9_-]{43}$/);
    expect(url.search).not.toContain("code_verifier");
  });

  it("exchanges the code, verifies the ID token and returns the identity key (iss, sub)", async () => {
    const client = newClient();
    const authorize = new URL(await client.startSignIn());
    nonceToEcho = authorize.searchParams.get("nonce")!;

    const result = await client.handleCallback(`${REDIRECT_URI}?code=abc&state=${authorize.searchParams.get("state")}`);

    expect(result.claims.iss).toBe(ISSUER);
    expect(result.claims.sub).toBe("pairwise-sub-1");
    expect(result.accessToken).toBe("access-token-1");
    const exchange = op.requests.find((r) => r.url.endsWith("/connect/token"))!;
    const form = new URLSearchParams(exchange.body);
    expect(form.get("code_verifier")).toMatch(/^[A-Za-z0-9_-]{43,128}$/);
    expect(form.get("grant_type")).toBe("authorization_code");
  });

  it("rejects a state it never issued, and a callback replayed after success", async () => {
    const client = newClient();
    const authorize = new URL(await client.startSignIn());
    nonceToEcho = authorize.searchParams.get("nonce")!;
    const state = authorize.searchParams.get("state")!;

    await expect(client.handleCallback(`${REDIRECT_URI}?code=abc&state=forged`)).rejects.toThrow();
    await client.handleCallback(`${REDIRECT_URI}?code=abc&state=${state}`);
    await expect(client.handleCallback(`${REDIRECT_URI}?code=abc&state=${state}`)).rejects.toThrow();
  });

  it("rejects an ID token whose nonce is not the one this sign-in generated", async () => {
    const client = newClient();
    const authorize = new URL(await client.startSignIn());
    nonceToEcho = "someone-elses-nonce";

    await expect(client.handleCallback(`${REDIRECT_URI}?code=abc&state=${authorize.searchParams.get("state")}`)).rejects.toThrow(/nonce/i);
  });

  it("surfaces an OP error redirect instead of exchanging a code", async () => {
    const client = newClient();
    const authorize = new URL(await client.startSignIn());

    await expect(
      client.handleCallback(`${REDIRECT_URI}?error=access_denied&state=${authorize.searchParams.get("state")}`),
    ).rejects.toThrow(/access_denied/);
    expect(op.requests.some((r) => r.url.endsWith("/connect/token"))).toBe(false);
  });
});
