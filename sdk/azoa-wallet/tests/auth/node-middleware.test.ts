import { describe, expect, it, vi } from "vitest";
import { azoaAuthMiddleware, verifyAzoaToken } from "../../src/auth/node.js";
import { CLIENT_ID, ISSUER, createFakeOp, createSigningKey, forgeJwt, nowSeconds, signJwt } from "./jwt-fixtures.js";
import type { SigningKey } from "./jwt-fixtures.js";

const AUDIENCE = `${ISSUER}/connect/userinfo`;

const accessClaims = (overrides: Record<string, unknown> = {}) => {
  const iat = nowSeconds();
  return { iss: ISSUER, sub: "pairwise-sub-1", aud: AUDIENCE, client_id: CLIENT_ID, scope: "openid", jti: "j1", token_use: "oidc_access", iat, exp: iat + 600, ...overrides };
};

const mintAccessToken = (key: SigningKey, overrides: Record<string, unknown> = {}, header: Record<string, unknown> = {}) =>
  signJwt(key, accessClaims(overrides), { header: { typ: "at+jwt", ...header } });

function fakeResponse() {
  const state = { status: 0, body: undefined as unknown };
  const res = {
    statusCode: 200,
    setHeader: vi.fn(),
    status(code: number) { state.status = code; res.statusCode = code; return res; },
    json(body: unknown) { state.body = body; return res; },
    end() { return res; },
  };
  return { res, state };
}

async function run(authorization: string | undefined, key: SigningKey) {
  const op = createFakeOp([key]);
  const middleware = azoaAuthMiddleware({ issuer: ISSUER, audience: AUDIENCE, clientId: CLIENT_ID, fetch: op.fetch });
  const { res, state } = fakeResponse();
  const next = vi.fn();
  const req: { headers: Record<string, string | undefined> } = { headers: { authorization } };
  await middleware(req, res, next);
  return { req, state, next, status: state.status || res.statusCode };
}

describe("azoaAuthMiddleware", () => {
  it("lets a valid AZOA access token through and exposes its claims", async () => {
    const key = await createSigningKey("k1");

    const { req, next } = await run(`Bearer ${await mintAccessToken(key)}`, key);

    expect(next).toHaveBeenCalledOnce();
    expect(next.mock.calls[0]).toEqual([]);
    expect(JSON.stringify(req)).toContain("pairwise-sub-1");
  });

  it.each<[string, (key: SigningKey) => Promise<string | undefined>]>([
    ["no header", async () => undefined],
    ["not a bearer scheme", async () => "Basic abc"],
    ["alg none", async () => `Bearer ${forgeJwt("none", accessClaims())}`],
    ["HS256", async () => `Bearer ${forgeJwt("HS256", accessClaims())}`],
    ["wrong audience", async (key) => `Bearer ${await mintAccessToken(key, { aud: "https://other.test" })}`],
    ["an ID token presented as an access token", async (key) => `Bearer ${await mintAccessToken(key, { token_use: "oidc_id" }, { typ: "JWT" })}`],
    ["expired", async (key) => `Bearer ${await mintAccessToken(key, { iat: nowSeconds() - 4000, exp: nowSeconds() - 3000 })}`],
  ])("answers 401 and never calls next for %s", async (_label, authorizationFor) => {
    const key = await createSigningKey("k1");

    const { next, status } = await run(await authorizationFor(key), key);

    expect(status).toBe(401);
    expect(next).not.toHaveBeenCalled();
  });
});

describe("verifyAzoaToken", () => {
  it("rejects a token signed by a key the issuer does not publish", async () => {
    const published = await createSigningKey("k1");
    const attacker = await createSigningKey("k1");   // same kid, different key
    const op = createFakeOp([published]);

    await expect(
      verifyAzoaToken(await mintAccessToken(attacker), { issuer: ISSUER, audience: AUDIENCE, clientId: CLIENT_ID, fetch: op.fetch }),
    ).rejects.toThrow();
  });
});
