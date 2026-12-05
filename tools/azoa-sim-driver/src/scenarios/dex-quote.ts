import type { Scenario } from "./types.ts";
import { say } from "../nodetext.ts";

// Gates: capability read is open to any key. Quotes (POST /api/dex/quotes) need a captured signing credential for the wallet
// and a ready DEX module; no module is ready on this node (capabilities list is empty), so nothing is quoted. Never submits.
export const dexQuote: Scenario = {
  name: "dex-quote",
  summary: "Read DEX capabilities; quote only when a module is ready (none is: skipped with the reason)",
  principal: "tenant API key for capabilities; quotes need a member signing credential",
  credentials: ["tenant"],
  gates: { kyb: "n/a", kyc: "n/a", stepUp: "swap signing on submit (never reached)", funding: "none for quotes", keyScope: "swap:sign on the wallet owner" },
  needsGenesis: false,
  routes: ["GET /api/dex/capabilities (Controllers/DexController.cs:19)", "POST /api/dex/quotes (:24) not sent"],
  async run(run) {
    const capabilities = await run.read("capabilities", "/api/dex/capabilities");
    if (run.dryRun) return;
    const ready = Array.isArray(capabilities?.result) ? capabilities.result.filter((c: any) => c.ready) : [];
    if (ready.length === 0) { run.skip("quote", say`no DEX module is ready on this node (capabilities empty or not ready)`, "unavailable"); return; }
    run.skip("quote", say`${ready.length} module(s) ready, but a quote needs a member signing credential for the wallet; this driver never submits swaps`);
  },
};
