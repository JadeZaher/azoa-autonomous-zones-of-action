import { describe, expect, it } from "vitest";
import { verifyAzoaWebhook } from "../../src/auth/node.js";
import { CLIENT_ID, ISSUER, createFakeOp, createSigningKey, forgeJwt, nowSeconds, signJwt } from "./jwt-fixtures.js";

const payload = (overrides: Record<string, unknown> = {}) => ({
  iss: ISSUER,
  aud: CLIENT_ID,
  iat: nowSeconds(),
  exp: nowSeconds() + 3600,
  jti: "evt-1",
  type: "stepup.approval.decided",
  request_id: "req-1",
  status: "approved",
  action_kind: "payout.release",
  resource_type: "payout",
  resource_id: "po-1",
  sub: "pairwise-sub-1",
  digest: "sha3-256:ab",
  ...overrides,
});

describe("verifyAzoaWebhook", () => {
  it("verifies an ES256 webhook against the public JWKS and returns the decision", async () => {
    const key = await createSigningKey("wh1");
    const op = createFakeOp([key]);

    const event = await verifyAzoaWebhook(await signJwt(key, payload(), { header: { typ: "azoa-webhook+jwt" } }), {
      issuer: ISSUER, audience: CLIENT_ID, fetch: op.fetch,
    });

    expect(event).toMatchObject({ request_id: "req-1", status: "approved", sub: "pairwise-sub-1" });
  });

  it.each<[string, (key: Awaited<ReturnType<typeof createSigningKey>>) => Promise<string>]>([
    ["a token typed as an ID token", (key) => signJwt(key, payload(), { header: { typ: "JWT" } })],
    ["another client's audience", (key) => signJwt(key, payload({ aud: "c_other" }), { header: { typ: "azoa-webhook+jwt" } })],
    ["a tampered signature", (key) => signJwt(key, payload(), { header: { typ: "azoa-webhook+jwt" }, corruptSignature: true })],
    ["alg none", async () => forgeJwt("none", payload())],
  ])("refuses %s", async (_label, mint) => {
    const key = await createSigningKey("wh1");
    const op = createFakeOp([key]);

    await expect(verifyAzoaWebhook(await mint(key), { issuer: ISSUER, audience: CLIENT_ID, fetch: op.fetch })).rejects.toThrow();
  });
});
