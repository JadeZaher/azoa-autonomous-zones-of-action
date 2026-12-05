import type { Scenario } from "./types.ts";
import { unwrapOperation } from "./common.ts";

const POLLS = 5;

// Gates: KYB approved; signing scope token:create:sign (a tenant key is stamped tenant:provision,wallet:manage,kyc:read,kyc:submit
// only, so this is expected to be refused with 403 until the node grants it); ALGO funding of the creating wallet/reserve.
// Principal: tenant API key. Created once: later runs skip when the ledger already holds a token.
export const token: Scenario = {
  name: "token",
  summary: "Create one zz-sim fungible token on Algorand testnet (mint -> quote -> accept -> continue -> poll)",
  principal: "tenant API key (needs token:create:sign signing scope)",
  gates: { kyb: "approved", kyc: "creator readiness per node policy", stepUp: "none seen", funding: "ALGO for network fee + min balance", keyScope: "token:create:sign" },
  needsGenesis: false,
  routes: ["POST /api/nft/fungible-mint (Controllers/NftController.cs:97)", "POST /api/fungible-creation/{id}/quote|accept-quote|continue (Controllers/FungibleCreationController.cs:68-95)", "GET /api/fungible-creation/{id} (:64)"],
  async run(run) {
    if (run.ledger.state.token) { run.skip("token-exists", `already created once (asset ${run.ledger.state.token.assetId})`, "failed"); return; }
    const minted = await run.write({
      step: "mint", method: "POST", path: "/api/nft/fungible-mint", idempotent: true,
      body: { name: `ZZ Sim ${run.runId}`.slice(0, 32), unitName: "ZZSIM", chainType: "Algorand", total: "1000000", decimals: 0 },
      keep: (r) => { const v = unwrapOperation(r); return { operationId: v?.operationId, version: v?.version, state: v?.state, assetId: v?.assetId }; },
    });
    if (run.dryRun) { run.record("quote/accept/continue/poll", "dry-run", "POST", "/api/fungible-creation/{id}/..."); return; }
    const id = String(minted.operationId);
    let version = Number(minted.version);
    let state = String(minted.state);
    if (state !== "Completed") {
      const quoted = await run.write({
        step: "quote", method: "POST", path: `/api/fungible-creation/${id}/quote`,
        keep: (r) => { const v = unwrapOperation(r); return { version: v?.version, quoteId: v?.quote?.quoteId ?? v?.quote?.id, state: v?.state }; },
      });
      run.verify("quote", Boolean(quoted.quoteId), "no quote id returned");
      version = Number(quoted.version);
      const accepted = await run.write({
        step: "accept-quote", method: "POST", path: `/api/fungible-creation/${id}/accept-quote`,
        body: { version, quoteId: quoted.quoteId },
        keep: (r) => { const v = unwrapOperation(r); return { version: v?.version, state: v?.state }; },
      });
      version = Number(accepted.version);
      await run.write({
        step: "continue", method: "POST", path: `/api/fungible-creation/${id}/continue`,
        body: { requestId: run.requestGuid("continue"), version },
        keep: (r) => { const v = unwrapOperation(r); return { version: v?.version, state: v?.state }; },
      });
    }
    let assetId = "";
    for (let attempt = 0; attempt < POLLS; attempt++) {
      const view = unwrapOperation((await run.read(`poll-${attempt + 1}`, `/api/fungible-creation/${id}`))?.result);
      state = String(view?.state);
      assetId = String(view?.assetId ?? "");
      if (state === "Completed" && assetId) break;
      await new Promise((done) => setTimeout(done, run.config.paceMs * 4));
    }
    run.verify("token", state === "Completed" && Boolean(assetId), `creation not complete (state=${state}); inspect GET /api/fungible-creation/${id}`);
    run.ledger.state.token = { assetId, operationId: id, runId: run.runId };
    run.ledger.save();
  },
};
