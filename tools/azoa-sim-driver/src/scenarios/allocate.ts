import type { Scenario } from "./types.ts";
import { ensureMembers } from "./common.ts";
import { StopRun } from "../run.ts";

const AMOUNT = "10";

// Gates: KYB approved; the key must carry units:issue or nft:mint (the tenant key is stamped without either, so a 403 is expected);
// target member's live consent covering units:issue (implied by Participation for custodial members); reserve partition with
// enough units for the asset; ALGO funding for the on-chain credit. Does NOT need platform-token genesis when the asset is a tenant token.
// Principal: tenant API key acting on each child (the route userId).
export const allocate: Scenario = {
  name: "allocate",
  summary: "Preview, then issue a small amount of the sim token from the reserve partition to each member, and read the operation back",
  principal: "tenant API key (acts for the child named in the route)",
  gates: { kyb: "approved", kyc: "target consent (units:issue); KYC per node policy", stepUp: "none", funding: "ALGO + units in the reserve partition", keyScope: "units:issue or nft:mint" },
  needsGenesis: false,
  routes: ["POST /api/allocation/{userId} (Controllers/AllocationController.cs:60)", "GET /api/blockchainoperation/{id} (Controllers/BlockchainOperationController.cs:34)"],
  async run(run) {
    const assetId = run.ledger.state.token?.assetId ?? run.config.assetId;
    if (!assetId) { run.skip("asset", "no sim token yet: run `token` first or set AZOA_SIM_ASSET_ID", "failed"); throw new StopRun("failed", "allocate needs an asset id (run `token` or set AZOA_SIM_ASSET_ID)"); }
    const amount = run.checkAmount(AMOUNT).toString();
    const members = await ensureMembers(run, run.count);
    for (const [index, member] of members.entries()) {
      const body = { kind: 2, chainType: "Algorand", amount, assetId, partition: run.config.partition, purpose: `zz-sim ${run.runId}`, memo: run.name("alloc", index + 1) };
      const route = `/api/allocation/${member.userId}`;
      await run.read(`preview-${index + 1}`, route, { method: "POST", body: { ...body, previewOnly: true } });
      const kept = await run.write({
        step: `allocate-${index + 1}`, method: "POST", path: route, body, idempotent: true,
        keep: (r) => ({ operationId: r?.operationId, replayed: r?.replayed, grossAmount: r?.grossAmount, netAmount: r?.netAmount }),
      });
      if (run.dryRun) continue;
      run.verify(`allocate-${index + 1}`, Boolean(kept.operationId) && kept.operationId !== "00000000-0000-0000-0000-000000000000", "response carried no operation id");
      const operation = await run.read(`allocate-${index + 1}-readback`, `/api/blockchainoperation/${kept.operationId}`, { tolerate: true });
      if (operation && !operation.ok) run.record(`allocate-${index + 1}-readback`, "skipped", "GET", "-", operation.status, "operation not readable with the tenant key; response id accepted");
    }
  },
};
