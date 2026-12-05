import type { Scenario } from "./types.ts";
import { say } from "../nodetext.ts";

// Gates: reads need only authentication. Start/accept/cancel (POST /api/hold-commands, /{id}/accept, /{id}/cancel) require a
// captured signing credential for the hold's sender wallet, step-up (hold.start/hold.accept/hold.cancel) and an exact intent,
// all member-session things a tenant key cannot satisfy; delegated child credentials only cover dapp deployment endpoints.
export const holds: Scenario = {
  name: "holds",
  summary: "Read the tenant's hold liabilities and reserve assets; start/accept/cancel need a member session (skipped)",
  principal: "tenant API key for reads; member session needed for start/accept/cancel",
  credentials: ["tenant"],
  gates: { kyb: "n/a for reads", kyc: "n/a", stepUp: "hold.start / hold.accept / hold.cancel (member)", funding: "sender wallet balance", keyScope: "signing scopes on the sender" },
  needsGenesis: false,
  routes: ["GET /api/hold-commands/liabilities (Controllers/HoldCommandsController.cs:21)", "GET /api/hold-commands/reserve-assets (:39)", "POST /api/hold-commands (:49), /{id}/accept (:94), /{id}/cancel (:158) skipped"],
  async run(run) {
    await run.read("liabilities", "/api/hold-commands/liabilities");
    await run.read("reserve-assets", "/api/hold-commands/reserve-assets");
    run.skip("hold-start", say`needs member session (signing credential + step-up hold.start)`);
    run.skip("hold-accept", say`needs member session (step-up hold.accept)`);
    run.skip("hold-cancel", say`needs member session (step-up hold.cancel)`);
  },
};
