import type { SimConfig } from "./config.ts";
import type { NodeClient } from "./http.ts";
import { scenarios } from "./scenarios/index.ts";
import { Ledger } from "./ledger.ts";
import { say, type Say } from "./nodetext.ts";

/** `detail` is driver-authored; `serverText` is node-originated and rendered as untrusted. */
export interface Check { name: string; status: "pass" | "warn" | "fail"; detail: string; serverText?: Say }
export interface DoctorReport { checks: Check[]; postureSafe: boolean; ready: boolean; kycReady: boolean | undefined; fiat: FiatEnvironment }
export type FiatEnvironment = "test" | "unknown" | "other";

const MIN_RESERVE_MICROALGOS = 5_000_000n;

/** Explicit test mode only: a node that states anything else is refused; one that states nothing is "unknown". */
export function fiatEnvironmentOf(capabilities: any): FiatEnvironment {
  const stated = capabilities?.environment ?? capabilities?.mode ?? capabilities?.fiatEnvironment ?? capabilities?.livemode;
  if (stated === undefined || stated === null || stated === "") return "unknown";
  if (stated === false || (typeof stated === "string" && stated.toLowerCase() === "test")) return "test";
  return "other";
}

/**
 * Posture gate. Every run (and every scenario/30s inside it) calls this and REFUSES unless the node is on a test network
 * (or simulated), real-value bridging is disabled, and `networks.mainnet` is present with every chain disabled.
 */
export async function inspectPosture(client: NodeClient, scenario = "doctor", runId = "doctor"): Promise<{ checks: Check[]; safe: boolean; fiat: FiatEnvironment }> {
  const call = (step: string, path: string, anonymous = false) =>
    client.call({ method: "GET", path, runId, scenario, step, write: false, anonymous });
  const checks: Check[] = [];

  const health = await call("health", "/health", true);
  const realValue = Array.isArray((health.body as any)?.checks) ? (health.body as any).checks.find((c: any) => c.name === "real-value-configuration") : undefined;
  const bridgingDisabled = /disabled/i.test(String(realValue?.description ?? "")) && realValue?.status === "Healthy";
  checks.push({
    name: "real-value bridging disabled",
    status: bridgingDisabled ? "pass" : "fail",
    detail: realValue ? "node health reports its real-value configuration" : `health check missing (HTTP ${health.status}); cannot confirm real-value bridging is off`,
    ...(realValue && { serverText: say`${health.text("checks", (health.body as any).checks.indexOf(realValue), "description")}` }),
  });

  const network = await call("network", "/api/network");
  const info = network.result ?? {};
  const mainnet = info.networks?.mainnet;
  const mainnetKnownOff = mainnet && typeof mainnet === "object" && Object.keys(mainnet).length > 0 && Object.values(mainnet).every((chain: any) => chain?.isEnabled === false);
  const testNetwork = ["testnet", "devnet"].includes(String(info.defaultNetwork)) && ["live", "simulated"].includes(String(info.blockchainMode));
  checks.push({
    name: "test network posture",
    status: testNetwork && mainnetKnownOff ? "pass" : "fail",
    detail: mainnetKnownOff ? "mainnet explicitly disabled" : "networks.mainnet missing or enabled: treated as unsafe",
    serverText: say`defaultNetwork=${network.text("defaultNetwork")} blockchainMode=${network.text("blockchainMode")}`,
  });

  const fiat = await call("fiat-capabilities", "/api/fiat/checkout/capabilities");
  const fiatEnvironment = fiatEnvironmentOf(fiat.result);
  checks.push({
    name: "fiat environment",
    status: fiatEnvironment === "test" ? "pass" : fiatEnvironment === "other" ? "fail" : "warn",
    detail: fiatEnvironment === "test" ? "node states test mode"
      : fiatEnvironment === "other" ? "node states a non-test fiat environment: refused"
      : `node does not state its fiat environment (available=${fiat.result?.available === true}); the checkout scenario will not start without an explicit test value`,
  });

  return { checks, safe: checks.every((check) => check.status !== "fail"), fiat: fiatEnvironment };
}

export async function doctor(config: SimConfig, client: NodeClient, fetchImpl: typeof fetch = fetch): Promise<DoctorReport> {
  const { checks, safe, fiat } = await inspectPosture(client);
  const call = (step: string, path: string, anonymous = false) => client.call({ method: "GET", path, runId: "doctor", scenario: "doctor", step, write: false, anonymous });

  const capabilities = await call("tenant-capabilities", "/api/tenant/custodial-accounts/capabilities");
  const keyValid = capabilities.status !== 401 && capabilities.status !== 0;
  checks.push({ name: "tenant API key", status: keyValid ? "pass" : "fail", detail: keyValid ? `accepted (HTTP ${capabilities.status}), key id ${config.apiKeyId}` : "rejected or node unreachable" });
  const capability = capabilities.result ?? {};
  checks.push({
    name: "custody and chain",
    status: capability.custodyAvailable && capability.walletProvisioningReady ? "pass" : "warn",
    detail: `custodyAvailable=${capability.custodyAvailable === true} walletProvisioningReady=${capability.walletProvisioningReady === true}`,
    serverText: say`chain=${capabilities.text("walletChain")} custody=${capabilities.text("custodyMode")}`,
  });
  checks.push({
    name: "tenant KYC provider selection",
    status: capability.kycReady ? "pass" : "warn",
    detail: capability.kycReady
      ? "a provider is selected"
      : "kycReady=false. Selecting a provider is PUT /api/tenant/kyc/provider and needs a recent first-party login of the tenant user (not an API key) plus Kyc:TenantProviderOverride enabled by the node operator. Operator-attested members need no selection.",
    ...(capability.unavailableReason && { serverText: say`${capabilities.text("unavailableReason")}` }),
  });

  const business = await call("kyb", "/api/tenant/business-verification");
  checks.push({
    name: "tenant KYB",
    status: business.ok && /^approved$/i.test(String(business.result?.status)) ? "pass" : "warn",
    detail: business.ok ? "business verification read" : `HTTP ${business.status}`,
    ...(business.ok && { serverText: say`status=${business.text("status")} source=${business.text("source")} attestedInTestPosture=${business.result?.attestedInTestPosture === true}` }),
  });

  const treasury = await call("treasury", "/api/node-transparency/current", true);
  const destinations: unknown[] = Array.isArray(treasury.result?.treasuryDestinations) ? treasury.result.treasuryDestinations : [];
  checks.push({
    name: "treasury destination",
    status: destinations.length > 0 ? "pass" : "warn",
    detail: destinations.length > 0 ? `${destinations.length} configured` : "none configured: scenarios marked [genesis/treasury] (exchange, fiat on-ramp issuance) cannot settle",
  });
  checks.push({ name: "platform token genesis", status: "warn", detail: "not readable with a tenant key (GET /api/admin/platform-token is admin only); scenarios marked [genesis] surface the node's refusal" });

  let onchainAccepted = false;
  if (config.onchainKey) {
    const probe = await client.call({ method: "GET", path: "/api/hold-commands/liabilities", runId: "doctor", scenario: "doctor", step: "onchain-key", write: false, principal: "onchain" });
    onchainAccepted = probe.status !== 401 && probe.status !== 0;
    checks.push({ name: "on-chain key", status: onchainAccepted ? "pass" : "fail", detail: onchainAccepted ? `accepted (HTTP ${probe.status}), key id ${config.onchainKeyId}` : "rejected: delete the key file and re-run `azoa-sim setup`" });
  } else {
    checks.push({ name: "on-chain key", status: "warn", detail: `missing (${config.onchainKeyFile}): run \`azoa-sim setup\` (needs AZOA_TENANT_LOGIN_FILE)` });
  }
  for (const scenario of scenarios) {
    const gap = scenario.credentials.includes("onchain") && !onchainAccepted ? "on-chain key missing or rejected: run `azoa-sim setup`" : keyValid ? "" : "tenant key rejected";
    const uses = scenario.credentials.map((c) => (c === "tenant" ? "tenant key" : "on-chain key")).join(" + ");
    checks.push({ name: `credential: ${scenario.name}`, status: gap ? "warn" : "pass", detail: `${uses}${gap ? ` - ${gap}` : " - ready"}${scenario.needsGenesis ? " [genesis/treasury]" : ""}` });
  }

  const pending = new Ledger(config.statePath, config.namespace).view().tokenPending;
  if (pending) {
    checks.push({ name: "token creation", status: "warn", detail: pending.uncertain ? `a token creation (run ${pending.runId}${pending.operationId ? `, operation ${pending.operationId}` : ""}) may have been sent without a definite answer: run \`azoa-sim run token --reconcile\` before any new mint` : `a token creation is claimed by run ${pending.runId}` });
  }
  if (config.reserveAddress) checks.push(await reserveBalance(config.reserveAddress, fetchImpl));
  else checks.push({ name: "reserve funding", status: "warn", detail: "not discoverable with a tenant key; set AZOA_SIM_RESERVE_ADDRESS to check its testnet ALGO balance" });

  return { checks, postureSafe: safe, ready: safe && keyValid, kycReady: typeof capability.kycReady === "boolean" ? capability.kycReady : undefined, fiat };
}

async function reserveBalance(address: string, fetchImpl: typeof fetch): Promise<Check> {
  try {
    const response = await fetchImpl(`https://testnet-api.algonode.cloud/v2/accounts/${encodeURIComponent(address)}`, { signal: AbortSignal.timeout(15_000), redirect: "manual" });
    const account = (await response.json()) as { amount?: number };
    const micro = BigInt(account.amount ?? 0);
    const enough = micro >= MIN_RESERVE_MICROALGOS;
    return { name: "reserve funding", status: enough ? "pass" : "warn", detail: `${Number(micro) / 1e6} ALGO on testnet (${enough ? "enough" : "below 5 ALGO: on-chain scenarios will fail"})` };
  } catch {
    return { name: "reserve funding", status: "warn", detail: "testnet balance lookup failed" };
  }
}
