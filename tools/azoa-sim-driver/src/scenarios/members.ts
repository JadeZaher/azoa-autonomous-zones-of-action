import type { Scenario } from "./types.ts";
import { createMember } from "./common.ts";

// Gates: KYB approved (tenant routes); no KYC/step-up/funding (identity + wallet creation is off-chain under Platform custody).
// Principal: tenant API key (tenant:provision + wallet:manage + kyc:read) for every step.
export const members: Scenario = {
  name: "members",
  summary: "Create N tenant-owned custodial members (user + wallet) and read each back",
  principal: "tenant API key",
  credentials: ["tenant"],
  gates: { kyb: "approved", kyc: "none to create; value routes later need consent/KYC", stepUp: "none", funding: "none (no chain tx)", keyScope: "tenant:provision, wallet:manage, kyc:read" },
  needsGenesis: false,
  routes: ["PUT /api/tenant/custodial-accounts/{externalSubject} (Controllers/TenantController.cs:52)", "GET /api/tenant/custodial-accounts/{externalSubject} (:78)"],
  async run(run) {
    const ordinals = Array.from({ length: run.count }, (_, i) => i + 1);
    await run.parallel(ordinals, 3, async (ordinal) => { await createMember(run, ordinal); });
  },
};
