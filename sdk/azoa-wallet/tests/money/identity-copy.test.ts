import { afterEach, describe, expect, it, vi } from "vitest";
import { AzoaApiClient } from "../../src/api/client.js";
import { createDirectMoneyTransport } from "../../src/money/index.js";

const USER_ID = "b2222222-2222-4222-8222-222222222222";

/** The node answers the account reads a first-party person's funds page makes. */
function nodeWith(kycStatus: string | null) {
  vi.stubGlobal("fetch", async (input: RequestInfo | URL) => {
    const path = new URL(String(input)).pathname;
    const json = (status: number, body: unknown) => new Response(JSON.stringify(body), { status, headers: { "content-type": "application/json" } });
    if (path === "/api/kyc/status")
      return kycStatus ? json(200, { isError: false, result: { status: kycStatus } }) : json(404, { isError: true, message: "KYC_NOT_FOUND: none", code: "NOT_FOUND" });
    if (path === "/api/wallet") return json(200, { isError: false, result: [] });
    return json(404, { isError: true, message: "unmodelled" });
  });
  return createDirectMoneyTransport(new AzoaApiClient({ baseUrl: "http://node.test", token: "t" }), USER_ID);
}

afterEach(() => vi.unstubAllGlobals());

describe("why a member's account cannot move money yet", () => {
  it.each([
    { name: "has not started", kyc: null, reason: "Verify your identity to continue." },
    { name: "is in progress", kyc: "PENDING", reason: "Finish your identity check to continue." },
    { name: "is in review", kyc: "IN_REVIEW", reason: "Your identity check is in review." },
    { name: "was not approved", kyc: "REJECTED", reason: "Your identity check needs attention. Start a new one to continue." },
    { name: "waits for the node's provider", kyc: "PENDING_VENDOR_CREDENTIALS", reason: "Identity verification is not available on this node yet." },
  ])("says so in plain words when verification $name", async ({ kyc, reason }) => {
    const result = await nodeWith(kyc).account.status();
    expect(result.ok && result.value.unavailableReason).toBe(reason);
    expect(result.ok && result.value.unavailableReason).not.toMatch(/KYC|vendor|Identomat|credentials/i);
  });

  it("gives no reason once approved", async () => {
    const result = await nodeWith("APPROVED").account.status();
    expect(result.ok && result.value.unavailableReason).toBeNull();
  });
});
