import type { Scenario } from "./types.ts";
import { NodeText, ident, ours, say, textAt } from "../nodetext.ts";
import { unwrapOperation } from "./common.ts";
import { expectId, seg } from "../ids.ts";
import { StopRun, type Run } from "../run.ts";

const POLLS = 5;
const TOTAL = "1000";

// Gates: signing scope token:create:sign on the key (the tenant key lacks it; `azoa-sim setup` self-issues an on-chain key for the
// same user via POST /api/apikey, allowed because the user holds the dapp developer role); ALGO funding.
// Principal: the tenant user's on-chain key. Created once, atomically: the ledger claim and the mint are one critical section
// per process (the tool-call mutex) and the claim is persisted before any request is sent.
export const token: Scenario = {
  name: "token",
  summary: "Create one zz-sim fungible token on the chosen rail (Algorand testnet or --chain Simulated): mint -> quote -> accept -> continue -> poll",
  principal: "tenant user via its own on-chain key (token:create:sign, self-issued by `setup`)",
  credentials: ["onchain"],
  gates: { kyb: "approved", kyc: "creator readiness per node policy", stepUp: "none seen", funding: "ALGO for network fee + min balance", keyScope: "token:create:sign" },
  needsGenesis: false,
  routes: ["POST /api/nft/fungible-mint (Controllers/NftController.cs:97)", "POST /api/fungible-creation/{id}/quote|accept-quote|continue (Controllers/FungibleCreationController.cs:68-95)", "GET /api/fungible-creation/{id} (:64)"],
  async run(run) {
    const total = run.checkAmount(TOTAL).toString();
    if (!run.dryRun) {
      const claim = run.ledger.claimToken(run.runId, run.chain);
      if (claim === "exists") { run.skip("token-exists", say`already created once (asset ${ours(ident(String(tokenOf(run)?.assetId)))})`, "failed"); return; }
      if (claim === "pending-other") {
        const view = run.ledger.view();
        const pending = run.chain === "Simulated" ? view.simTokenPending : view.tokenPending;
        run.skip("token-pending", say`another run (${ours(ident(String(pending?.runId)))}) ${ours(pending?.uncertain ? "may already have created the token (uncertain)" : "is creating the token")}; run \`azoa-sim run token --reconcile\` to resume it by its idempotency key before any new mint`, "failed");
        return;
      }
    }
    let mintSent = false;
    try {
      await mintAndComplete(run, total, () => { mintSent = true; });
    } catch (error) {
      if (!run.dryRun && error instanceof StopRun) {
        // Release ONLY when the node clearly refused the mint itself. Anything after the create request was sent without a
        // definite refusal (5xx, timeout, a failure while keeping the result) keeps the claim, marked uncertain.
        if (!mintSent && error.definiteRefusal) run.ledger.releaseToken(run.runId, run.chain);
        else run.ledger.markTokenUncertain(run.runId, error.kind, run.chain);
      }
      throw error;
    }
  },
};

const tokenOf = (run: Run) => (run.chain === "Simulated" ? run.ledger.view().simToken : run.ledger.view().token);

async function mintAndComplete(run: Run, total: string, onMintSent: () => void): Promise<void> {
  const minted = await run.write({
    step: "mint", method: "POST", path: "/api/nft/fungible-mint", idempotent: true, principal: "onchain", amount: BigInt(total),
    body: { name: `ZZ Sim ${run.runId}`.slice(0, 32), unitName: "ZZSIM", chainType: run.chain, total, decimals: 0 },
    keep: (r) => { const v = unwrapOperation(r); return { operationId: expectId("safe", v?.operationId, "mint"), version: v?.version, state: v?.state, assetId: v?.assetId }; },
  });
  if (run.dryRun) { run.record("quote/accept/continue/poll", "dry-run", "POST", "/api/fungible-creation/{id}/..."); return; }
  onMintSent();
  const id = expectId("safe", minted.operationId, "mint");
  run.ledger.noteTokenOperation(run.runId, id, run.chain);
  let version = Number(minted.version);
  let state = String(minted.state);
  if (state !== "Completed") {
    const quoted = await run.write({
      step: "quote", method: "POST", principal: "onchain", path: `/api/fungible-creation/${seg(id)}/quote`,
      keep: (r) => { const v = unwrapOperation(r); return { version: v?.version, quoteId: expectId("safe", v?.quote?.quoteId ?? v?.quote?.id, "quote"), state: v?.state }; },
    });
    version = Number(quoted.version);
    const accepted = await run.write({
      step: "accept-quote", method: "POST", principal: "onchain", path: `/api/fungible-creation/${seg(id)}/accept-quote`,
      body: { version, quoteId: quoted.quoteId },
      keep: (r) => { const v = unwrapOperation(r); return { version: v?.version, state: v?.state }; },
    });
    version = Number(accepted.version);
    await run.write({
      step: "continue", method: "POST", principal: "onchain", path: `/api/fungible-creation/${seg(id)}/continue`,
      body: { requestId: run.requestGuid("continue"), version },
      keep: (r) => { const v = unwrapOperation(r); return { version: v?.version, state: v?.state }; },
    });
  }
  let assetId = "";
  let lastState: NodeText = new NodeText("");
  for (let attempt = 0; attempt < (run.config.paceMs === 0 ? POLLS : 12); attempt++) {
    // refresh asks the node to re-observe the chain; a creation sits in Submitted until the transaction is seen on an indexer.
    const polled = await run.read(`poll-${attempt + 1}`, `/api/fungible-creation/${seg(id)}/refresh`, { method: "POST", principal: "onchain" });
    const view = unwrapOperation(polled?.result);
    lastState = textAt(unwrapOperation(polled?.texts), "state");
    state = String(view?.state);
    assetId = String(view?.assetId ?? "");
    if (state === "Completed" && assetId) break;
    await new Promise((done) => setTimeout(done, run.config.paceMs === 0 ? 0 : 5000));
  }
  run.verify("token", state === "Completed" && Boolean(assetId), say`creation not complete (state=${lastState}); inspect GET /api/fungible-creation/${ours(id)}`);
  run.ledger.setToken({ assetId: expectId("asset", assetId, "token"), operationId: id, runId: run.runId }, run.chain);
}
