import type { Run } from "../run.ts";

export interface Gates {
  /** Tenant business verification (KYB) must be approved. */
  kyb: string;
  /** Person-level KYC / consent requirement. */
  kyc: string;
  stepUp: string;
  /** What funding or genesis state the step depends on. */
  funding: string;
  /** Scope the tenant API key itself must carry. */
  keyScope: string;
}

export interface Scenario {
  name: string;
  summary: string;
  /** Who each step runs as (human text). */
  principal: string;
  /** Credentials this scenario needs: the tenant key, the self-issued on-chain key, or both. */
  credentials: ("tenant" | "onchain")[];
  gates: Gates;
  /** Depends on platform token genesis or a treasury destination (not approved on this node yet). */
  needsGenesis: boolean;
  /** Real routes used. */
  routes: string[];
  run(run: Run): Promise<void>;
}
