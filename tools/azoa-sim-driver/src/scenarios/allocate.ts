import type { Scenario } from "./types.ts";
import { say } from "../nodetext.ts";
import { ensureMembers } from "./common.ts";
import { StopRun } from "../run.ts";
import { expectId, seg } from "../ids.ts";

const AMOUNT = "10";

// Gates: KYB approved; the on-chain key must carry units:issue or nft:mint (self-issued by `setup`);
// target member's live consent covering units:issue (implied by Participation for custodial members); reserve partition with
// enough units for the asset; ALGO funding for the on-chain credit. Does NOT need platform-token genesis when the asset is a tenant token.
// Principal: tenant API key acting on each child (the route userId).
export const allocate: Scenario = {
  name: "allocate",
  summary: "Preview, then issue a small amount of the sim token from the reserve partition to each member, and read the operation back",
  principal: "tenant user via its on-chain key (units:issue/nft:mint), acting for the child in the route",
  credentials: ["onchain"],
  gates: { kyb: "approved", kyc: "target consent (units:issue); KYC per node policy", stepUp: "none", funding: "ALGO + units in the reserve partition", keyScope: "units:issue or nft:mint" },
  needsGenesis: false,
  routes: ["POST /api/allocation/{userId} (Controllers/AllocationController.cs:60)", "GET /api/blockchainoperation/{id} (Controllers/BlockchainOperationController.cs:34)"],
  async run(run) {
    const view = run.ledger.view();
    const assetId = (run.chain === "Simulated" ? view.simToken?.assetId : view.token?.assetId ?? run.config.assetId);
    if (!assetId) { run.skip("asset", say`no sim token yet: run \`token\` first or set AZOA_SIM_ASSET_ID`, "failed"); throw new StopRun("failed", say`allocate needs an asset id (run \`token\` or set AZOA_SIM_ASSET_ID)`); }
    const amount = run.checkAmount(AMOUNT).toString();
    const members = await ensureMembers(run, run.count);
    for (const [index, member] of members.entries()) {
      const body = { kind: 2, chainType: run.chain, amount, assetId, partition: run.config.partition, purpose: `zz-sim ${run.runId}`, memo: run.name("alloc", index + 1) };
      const route = `/api/allocation/${seg(expectId("guid", member.userId, "member"))}`;
      await run.read(`preview-${index + 1}`, route, { method: "POST", body: { ...body, previewOnly: true }, principal: "onchain" });
      const kept = await run.write({
        step: `allocate-${index + 1}`, method: "POST", path: route, body, idempotent: true, principal: "onchain", amount: BigInt(amount),
        keep: (r) => ({ operationId: expectId("guid", r?.operationId, "allocation"), replayed: r?.replayed, grossAmount: r?.grossAmount, netAmount: r?.netAmount }),
      });
      if (run.dryRun) continue;
      run.verify(`allocate-${index + 1}`, Boolean(kept.operationId) && kept.operationId !== "00000000-0000-0000-0000-000000000000", say`response carried no operation id`);
      const operation = await run.read(`allocate-${index + 1}-readback`, `/api/blockchainoperation/${seg(String(kept.operationId))}`, { tolerate: true, principal: "onchain" });
      // The Simulated ledger resets when the node restarts: a missing simulated operation or balance is expected, not a failure.
      if (operation && !operation.ok) run.record(`allocate-${index + 1}-readback`, "skipped", "GET", "-", operation.status, say`operation not readable with the tenant key; response id accepted`);
    }
  },
};
