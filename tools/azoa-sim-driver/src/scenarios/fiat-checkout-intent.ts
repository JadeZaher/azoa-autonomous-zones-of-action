import type { Scenario } from "./types.ts";
import { ours, say } from "../nodetext.ts";
import { ensureMembers } from "./common.ts";
import { StopRun } from "../run.ts";
import { expectId, seg } from "../ids.ts";

// Gates: node must report fiat checkout available (Fiat:Enabled; currently NOT set on the production testnet node, so this skips);
// the target member needs a live consent grant for checkout; KYB approved. The driver stops at the intent: a human or the
// Stripe TEST API completes payment. Any reference that is not a Stripe test reference (cs_test_) aborts the run.
export const fiatCheckoutIntent: Scenario = {
  name: "fiat-checkout-intent",
  summary: "Create a Stripe test-mode checkout intent for a member and report its reference; never completes payment",
  principal: "tenant API key acting for the child",
  credentials: ["tenant"],
  gates: { kyb: "approved", kyc: "member consent for checkout", stepUp: "none", funding: "none (Stripe test)", keyScope: "any valid tenant key" },
  needsGenesis: false,
  routes: ["GET /api/fiat/checkout/capabilities (Controllers/FiatCheckoutController.cs:77)", "POST /api/fiat/checkout/{userId} (:87)", "GET /api/fiat/checkout/{userId}/{intentId} (:203)"],
  async run(run) {
    const capabilities = await run.read("capabilities", "/api/fiat/checkout/capabilities");
    if (!run.dryRun && capabilities?.result?.available !== true) {
      run.skip("checkout", say`fiat checkout unavailable on this node: ${capabilities!.text("unavailableReason")} (missing: ${capabilities!.text("missingConfigurationKeys")})`, "unavailable");
      return;
    }
    // Explicit test mode or nothing: an unstated fiat environment is refused here, before anything is created.
    if (!run.dryRun && run.fiat !== "test") throw new StopRun("gated", say`the node does not state a test fiat environment; refusing to start a checkout`);
    const amountMinorUnits = Number(run.checkAmount("500"));
    const [member] = await ensureMembers(run, 1);
    if (!member) throw new StopRun("failed", say`no member available`);
    let intent: Record<string, unknown>;
    try {
      intent = await run.write({
      step: "checkout", method: "POST", path: `/api/fiat/checkout/${seg(expectId("guid", member.userId, "member"))}`, amount: BigInt(amountMinorUnits),
      body: { requestKey: run.idempotencyKey("checkout"), purpose: "funds-top-up", amountMinorUnits },
      keep: (r) => ({ intentId: expectId("guid", r?.intentId ?? r?.id, "checkout"), referenceKey: r?.checkoutSessionId !== undefined ? "checkoutSessionId" : r?.reference !== undefined ? "reference" : "providerReference", reference: r?.checkoutSessionId ?? r?.reference ?? r?.providerReference, status: r?.status, url: r?.checkoutUrl ?? r?.url }),
    });
    } catch (error) {
      // The node refusing a checkout (e.g. RAIL_UNAVAILABLE once the on-ramp partition is fully issued) is a clean skip, not a failure.
      if (error instanceof StopRun && (error.kind === "unavailable" || error.definiteRefusal && error.httpStatus === 503)) { run.steps.splice(run.steps.findLastIndex((step) => step.step === "checkout" && step.outcome === "failed"), 1); run.skip("checkout", say`the node refused a new checkout ${error.serverText ?? ours("(no detail)")}`, "unavailable"); return; }
      throw error;
    }
    if (run.dryRun) return;
    const marker = JSON.stringify(intent);
    if (/cs_live_|pk_live_|sk_live_/.test(marker)) throw new StopRun("posture", say`checkout reference looks LIVE (cs_live_); stopping`);
    if (intent.reference && !/^cs_test_/.test(String(intent.reference))) throw new StopRun("posture", say`checkout reference is not a Stripe test reference (cs_test_); stopping`);
    const back = await run.read("checkout-readback", `/api/fiat/checkout/${seg(member.userId)}/${seg(String(intent.intentId))}`);
    run.verify("checkout", back?.ok === true, say`intent not readable`);
    const intentText = { id: ours(expectId("guid", intent.intentId, "checkout")), status: run.lastWriteText("status"), reference: run.lastWriteText(String(intent.referenceKey ?? "checkoutSessionId")) };
    run.record("checkout-reference", "ok", "-", "-", undefined, say`intent ${intentText.id} status ${intentText.status} reference ${intentText.reference}: complete it in Stripe TEST mode`);
  },
};
