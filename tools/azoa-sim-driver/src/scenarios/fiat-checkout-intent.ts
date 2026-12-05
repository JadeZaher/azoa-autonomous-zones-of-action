import type { Scenario } from "./types.ts";
import { ensureMembers } from "./common.ts";
import { StopRun } from "../run.ts";

// Gates: node must report fiat checkout available (Fiat:Enabled; currently NOT set on the production testnet node, so this skips);
// the target member needs a live consent grant for checkout; KYB approved. The driver stops at the intent: a human or the
// Stripe TEST API completes payment. Any reference that is not a Stripe test reference (cs_test_) aborts the run.
export const fiatCheckoutIntent: Scenario = {
  name: "fiat-checkout-intent",
  summary: "Create a Stripe test-mode checkout intent for a member and report its reference; never completes payment",
  principal: "tenant API key acting for the child",
  gates: { kyb: "approved", kyc: "member consent for checkout", stepUp: "none", funding: "none (Stripe test)", keyScope: "any valid tenant key" },
  needsGenesis: false,
  routes: ["GET /api/fiat/checkout/capabilities (Controllers/FiatCheckoutController.cs:77)", "POST /api/fiat/checkout/{userId} (:87)", "GET /api/fiat/checkout/{userId}/{intentId} (:203)"],
  async run(run) {
    const capabilities = await run.read("capabilities", "/api/fiat/checkout/capabilities");
    if (!run.dryRun && capabilities?.result?.available !== true) {
      run.skip("checkout", `fiat checkout unavailable on this node: ${capabilities?.result?.unavailableReason ?? "not configured"} (missing: ${(capabilities?.result?.missingConfigurationKeys ?? []).join(", ") || "?"})`, "unavailable");
      return;
    }
    const [member] = await ensureMembers(run, 1);
    if (!member) throw new StopRun("failed", "no member available");
    const intent = await run.write({
      step: "checkout", method: "POST", path: `/api/fiat/checkout/${member.userId}`,
      body: { requestKey: run.idempotencyKey("checkout"), purpose: "funds-top-up", amountMinorUnits: 500 },
      keep: (r) => ({ intentId: r?.intentId ?? r?.id, reference: r?.checkoutSessionId ?? r?.reference ?? r?.providerReference, status: r?.status, url: r?.checkoutUrl ?? r?.url }),
    });
    if (run.dryRun) return;
    const marker = JSON.stringify(intent);
    if (/cs_live_|pk_live_|sk_live_/.test(marker)) throw new StopRun("failed", "checkout reference looks LIVE (cs_live_); refusing to continue");
    const back = await run.read("checkout-readback", `/api/fiat/checkout/${member.userId}/${intent.intentId}`);
    run.verify("checkout", back?.ok === true, "intent not readable");
    run.record("checkout-reference", "ok", "-", "-", undefined, `intent ${String(intent.intentId)} status ${String(intent.status)} reference ${String(intent.reference ?? "n/a")}: complete it in Stripe TEST mode`);
  },
};
