import { describe, expect, it } from "vitest";
import { JwksResolver } from "../../src/auth/jwks.js";
import { verifyIdToken as verifyWith } from "../../src/auth/verify-id-token.js";
import {
  CLIENT_ID, ISSUER, atHash, createFakeOp, createSigningKey, forgeJwt, idTokenClaims, nowSeconds, signJwt,
} from "./jwt-fixtures.js";

const resolverFor = (op: ReturnType<typeof createFakeOp>) => new JwksResolver(`${ISSUER}/.well-known/jwks.json`, op.fetch);
const options = (extra: Record<string, unknown> = {}) => ({ issuer: ISSUER, clientId: CLIENT_ID, nonce: "n", ...extra });
const verifyIdToken = (token: string, verifier: { resolver: JwksResolver; options: ReturnType<typeof options> }) =>
  verifyWith(token, verifier.resolver, verifier.options);
const verifier = (op: ReturnType<typeof createFakeOp>, extra: Record<string, unknown> = {}) => ({ resolver: resolverFor(op), options: options(extra) });

describe("verifyIdToken", () => {
  it("accepts a well-formed ES256 token and checks at_hash when an access token is given", async () => {
    const key = await createSigningKey("k1");
    const op = createFakeOp([key]);
    const token = await signJwt(key, idTokenClaims({ at_hash: await atHash("at-1") }));

    const claims = await verifyIdToken(token, verifier(op, { accessToken: "at-1" }));

    expect(claims.sub).toBe("pairwise-sub-1");
    await expect(verifyIdToken(token, verifier(op, { accessToken: "a-different-token" }))).rejects.toThrow();
  });

  it.each<[string, (key: Awaited<ReturnType<typeof createSigningKey>>) => Promise<string>]>([
    ["alg none", async () => forgeJwt("none", idTokenClaims())],
    ["HS256 confusion", async () => forgeJwt("HS256", idTokenClaims())],
    ["RS256", async () => forgeJwt("RS256", idTokenClaims())],
    ["wrong audience", (key) => signJwt(key, idTokenClaims({ aud: "someone-else", azp: "someone-else" }))],
    ["wrong issuer", (key) => signJwt(key, idTokenClaims({ iss: "https://evil.test" }))],
    ["expired", (key) => signJwt(key, idTokenClaims({ iat: nowSeconds() - 7200, exp: nowSeconds() - 3600 }))],
    ["wrong nonce", (key) => signJwt(key, idTokenClaims({ nonce: "other" }))],
    ["bad signature", (key) => signJwt(key, idTokenClaims(), { corruptSignature: true })],
  ])("rejects %s", async (_label, mint) => {
    const key = await createSigningKey("k1");
    const op = createFakeOp([key]);

    await expect(verifyIdToken(await mint(key), verifier(op))).rejects.toThrow();
  });

  it("refetches the key set once for an unknown kid, then verifies; a kid that never appears fails after that single refetch", async () => {
    const oldKey = await createSigningKey("old");
    const rotated = await createSigningKey("new");
    const op = createFakeOp([oldKey]);
    const cache = verifier(op);
    await verifyIdToken(await signJwt(oldKey, idTokenClaims()), cache);
    const fetchesBefore = op.jwksFetches();
    op.setKeys(oldKey, rotated);

    await verifyIdToken(await signJwt(rotated, idTokenClaims()), cache);
    expect(op.jwksFetches() - fetchesBefore).toBe(1);

    const stranger = await createSigningKey("never-published");
    const beforeStranger = op.jwksFetches();
    await expect(verifyIdToken(await signJwt(stranger, idTokenClaims()), cache)).rejects.toThrow();
    expect(op.jwksFetches() - beforeStranger).toBeLessThanOrEqual(1);
  });
});
