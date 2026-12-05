import type { Scenario } from "./types.ts";
import { say } from "../nodetext.ts";
import { ensureMembers } from "./common.ts";
import { StopRun } from "../run.ts";
import { expectId, seg } from "../ids.ts";

// Gates: [genesis/treasury] reserve exchange settles against the platform token and a treasury destination, neither set on
// this node yet; KYB approved; target consent; signing credential capture (API key); ALGO funding; reserve partition units.
// Principal: tenant API key acting for the child. Idempotency-Key is mandatory on this route.
export const exchange: Scenario = {
  name: "exchange",
  summary: "Preview then run a small reserve exchange (Buy) between a member and the reserve; read the receipt back",
  principal: "tenant user via its on-chain key, acting for the child in the route",
  credentials: ["onchain"],
  gates: { kyb: "approved", kyc: "target consent + readiness", stepUp: "none", funding: "ALGO; platform token genesis; treasury destination", keyScope: "units:issue / transfer scopes per node" },
  needsGenesis: true,
  routes: ["POST /api/exchange/{userId} (Controllers/ExchangeController.cs:107)", "GET /api/exchange/receipt/{idempotencyKey} (:163)"],
  async run(run) {
    if (run.chain === "Simulated") { run.skip("exchange", say`reserve exchange is refused on the Simulated rail (it needs the live platform unit)`, "unavailable"); return; }
    const assetId = run.ledger.view().token?.assetId ?? run.config.assetId;
    if (!assetId) throw new StopRun("failed", say`exchange needs an asset id (run \`token\` or set AZOA_SIM_ASSET_ID)`);
    const amount = run.checkAmount("1").toString();
    const [member] = await ensureMembers(run, 1);
    if (!member) throw new StopRun("failed", say`no member available`);
    const route = `/api/exchange/${seg(expectId("guid", member.userId, "member"))}`;
    const body = {
      chainType: "Algorand", direction: "Buy", projectReference: run.name("project", 1), projectAssetId: assetId,
      platformAmount: amount, projectUnitAmount: amount, reservePartition: run.config.partition, purpose: `zz-sim ${run.runId}`,
      declaredRate: { currencyCode: "USD", majorUnitsPerWholeUnit: "1", assetDecimals: 0, declaredAt: new Date(0).toISOString(), source: "zz-sim", version: "1" },
    };
    await run.read("preview", route, { method: "POST", body: { ...body, previewOnly: true }, principal: "onchain" });
    await run.write({ step: "exchange", method: "POST", path: route, body, idempotent: true, principal: "onchain", amount: BigInt(amount), keep: (r) => ({ state: r?.state ?? r?.status, operationId: r?.operationId }) });
    if (run.dryRun) return;
    const exchangeState = run.lastWriteText("state");
    const receipt = await run.read("receipt", `/api/exchange/receipt/${seg(run.idempotencyKey("exchange"))}`, { principal: "onchain" });
    run.verify("exchange", receipt?.ok === true && Boolean(receipt.result), say`no receipt for the exchange (state ${exchangeState})`);
  },
};
