import type { SimConfig } from "./config.ts";
import type { NodeClient } from "./http.ts";

export interface Check { name: string; status: "pass" | "warn" | "fail"; detail: string }
export interface DoctorReport { checks: Check[]; postureSafe: boolean; ready: boolean; kycReady: boolean | undefined }

const MIN_RESERVE_MICROALGOS = 5_000_000n;

/**
 * Posture gate. Every run calls this first and REFUSES unless the node is on a test network (or simulated),
 * real-value bridging is disabled and no mainnet chain is enabled. Unknown fiat environment is a warning;
 * a node that reports a live fiat environment is a refusal.
 */
export async function inspectPosture(client: NodeClient, scenario = "doctor", runId = "doctor"): Promise<{ checks: Check[]; safe: boolean }> {
  const call = (step: string, path: string, anonymous = false) =>
    client.call({ method: "GET", path, runId, scenario, step, write: false, anonymous });
  const checks: Check[] = [];

  const health = await call("health", "/health", true);
  const realValue = Array.isArray((health.body as any)?.checks) ? (health.body as any).checks.find((c: any) => c.name === "real-value-configuration") : undefined;
  const bridgingDisabled = /disabled/i.test(String(realValue?.description ?? "")) && realValue?.status === "Healthy";
  checks.push({
    name: "real-value bridging disabled",
    status: bridgingDisabled ? "pass" : "fail",
    detail: realValue ? String(realValue.description) : `health check missing (HTTP ${health.status}); cannot confirm real-value bridging is off`,
  });

  const network = await call("network", "/api/network");
  const info = network.result ?? {};
  const mainnetEnabled = Object.values(info.networks?.mainnet ?? {}).some((chain: any) => chain?.isEnabled === true);
  const testNetwork = ["testnet", "devnet"].includes(String(info.defaultNetwork)) && ["live", "simulated"].includes(String(info.blockchainMode));
  checks.push({
    name: "test network posture",
    status: testNetwork && !mainnetEnabled ? "pass" : "fail",
    detail: `defaultNetwork=${info.defaultNetwork ?? "?"} blockchainMode=${info.blockchainMode ?? "?"} mainnetEnabled=${mainnetEnabled}`,
  });

  const fiat = await call("fiat-capabilities", "/api/fiat/checkout/capabilities");
  const reported = String(fiat.result?.environment ?? fiat.result?.mode ?? fiat.result?.livemode ?? "");
  const fiatLive = /live|true/i.test(reported) && !/test/i.test(reported);
  checks.push({
    name: "fiat environment",
    status: fiatLive ? "fail" : reported ? "pass" : "warn",
    detail: reported
      ? `reports ${reported}`
      : `not reported by the node (available=${fiat.result?.available}); checkout scenario refuses any non-cs_test_ reference`,
  });

  return { checks, safe: checks.every((check) => check.status !== "fail") };
}

export async function doctor(config: SimConfig, client: NodeClient, fetchImpl: typeof fetch = fetch): Promise<DoctorReport> {
  const { checks, safe } = await inspectPosture(client);
  const call = (step: string, path: string) => client.call({ method: "GET", path, runId: "doctor", scenario: "doctor", step, write: false });

  const capabilities = await call("tenant-capabilities", "/api/tenant/custodial-accounts/capabilities");
  const keyValid = capabilities.status !== 401 && capabilities.status !== 0;
  checks.push({ name: "tenant API key", status: keyValid ? "pass" : "fail", detail: keyValid ? `accepted (HTTP ${capabilities.status}), key id ${config.apiKeyId}` : "rejected or node unreachable" });
  const capability = capabilities.result ?? {};
  checks.push({
    name: "custody and chain",
    status: capability.custodyAvailable && capability.walletProvisioningReady ? "pass" : "warn",
    detail: `chain=${capability.walletChain} custody=${capability.custodyMode} available=${capability.custodyAvailable}`,
  });
  checks.push({
    name: "tenant KYC provider selection",
    status: capability.kycReady ? "pass" : "warn",
    detail: capability.kycReady
      ? `provider ${capability.kycProvider}`
      : `kycReady=false (${capability.unavailableReason ?? "unknown"}). Selecting a provider is PUT /api/tenant/kyc/provider and needs a recent first-party login of the tenant user (not an API key) plus Kyc:TenantProviderOverride enabled by the node operator. Operator-attested members need no selection.`,
  });

  const business = await call("kyb", "/api/tenant/business-verification");
  checks.push({
    name: "tenant KYB",
    status: business.ok && /approved/i.test(String(business.result?.status)) ? "pass" : "warn",
    detail: business.ok ? `status=${business.result?.status} source=${business.result?.source ?? "?"} attestedInTestPosture=${business.result?.attestedInTestPosture}` : `HTTP ${business.status}`,
  });

  const treasury = await client.call({ method: "GET", path: "/api/node-transparency/current", runId: "doctor", scenario: "doctor", step: "treasury", write: false, anonymous: true });
  const destinations: unknown[] = treasury.result?.treasuryDestinations ?? [];
  checks.push({
    name: "treasury destination",
    status: destinations.length > 0 ? "pass" : "warn",
    detail: destinations.length > 0 ? `${destinations.length} configured` : "none configured: scenarios marked [genesis/treasury] (exchange, fiat on-ramp issuance) cannot settle",
  });
  checks.push({ name: "platform token genesis", status: "warn", detail: "not readable with a tenant key (GET /api/admin/platform-token is admin only); scenarios marked [genesis] surface the node's refusal" });

  if (config.reserveAddress) {
    checks.push(await reserveBalance(config.reserveAddress, fetchImpl));
  } else {
    checks.push({ name: "reserve funding", status: "warn", detail: "not discoverable with a tenant key; set AZOA_SIM_RESERVE_ADDRESS to check its testnet ALGO balance" });
  }

  return {
    checks,
    postureSafe: safe,
    ready: safe && keyValid,
    kycReady: typeof capability.kycReady === "boolean" ? capability.kycReady : undefined,
  };
}

async function reserveBalance(address: string, fetchImpl: typeof fetch): Promise<Check> {
  try {
    const response = await fetchImpl(`https://testnet-api.algonode.cloud/v2/accounts/${encodeURIComponent(address)}`, { signal: AbortSignal.timeout(15_000) });
    const account = (await response.json()) as { amount?: number };
    const micro = BigInt(account.amount ?? 0);
    return {
      name: "reserve funding",
      status: micro >= MIN_RESERVE_MICROALGOS ? "pass" : "warn",
      detail: `${Number(micro) / 1e6} ALGO on testnet (${micro >= MIN_RESERVE_MICROALGOS ? "enough" : "below 5 ALGO: on-chain scenarios will fail"})`,
    };
  } catch {
    return { name: "reserve funding", status: "warn", detail: "testnet balance lookup failed" };
  }
}
