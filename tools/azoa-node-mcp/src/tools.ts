import { randomUUID } from "node:crypto";
import { verifyChain, type AuditRow } from "../../azoa-node-cli/src/audit/chain.js";
import type { ActivityEntry, ActivityLog } from "./activityLog.js";
import { matchAllowedGet } from "./allowlist.js";
import type { Config } from "./config.js";
import { type Args, exactKeys, identifier, INVITABLE_ADMIN_ROLES, integer, oneOf, pickFields, queryString, reasonOf, requireConfirm, text, ToolRefusal, UUID_PATTERN, uuid } from "./input.js";
import manifestDocument from "../../node-admin-tools/manifest.json";
import { MONEY_READ_RESOURCES, MONEY_RECOVER_ACTIONS, type MoneyResource } from "./moneyRoutes.js";
import { scrub } from "./scrub.js";
import { NodeError, type NodeSession } from "./session.js";

export { ToolRefusal } from "./input.js";

const MAX_RESULT_CHARS = 20_000;
const LOCAL_VERIFY_ROW_CAP = 2_000;

export interface ToolContext {
  session: NodeSession;
  config: Config;
  log: ActivityLog;
  now(): number;
}

/** What a write handler reports so the activity log records status and target without ever seeing a body. */
interface Written {
  written: true;
  status: number;
  body: unknown;
  target: string;
}

const written = (status: number, body: unknown, target: string): Written => ({ written: true, status, body, target });
const isWritten = (value: unknown): value is Written => typeof value === "object" && value !== null && (value as Written).written === true;

/** One entry of tools/node-admin-tools/manifest.json: the only source of a tool's name, description, schema, permission and class. */
interface ManifestTool {
  name: string;
  description: string;
  inputSchema: Record<string, unknown>;
  class: "read" | "write" | "consequential" | "irreversible";
  pickList: string[] | null;
}

const manifestTools: ManifestTool[] = manifestDocument.tools as ManifestTool[];

function manifestEntry(name: string): ManifestTool {
  const entry = manifestTools.find((candidate) => candidate.name === name);
  if (!entry) throw new Error(`Tool "${name}" is missing from tools/node-admin-tools/manifest.json.`);
  return entry;
}

/** The response projection a manifest entry declares for a tool that returns picked fields. */
function pickListOf(name: string): string[] {
  const { pickList } = manifestEntry(name);
  if (!pickList) throw new Error(`Tool "${name}" declares no pick-list in the manifest.`);
  return pickList;
}

/** Handler side of a tool; everything declarative about it lives in the manifest. */
interface ToolDefinition {
  name: string;
  /** Action and target for the log line when the call fails before the handler names them. */
  describe?: (args: Args) => { action: string; target: string };
  handler: (args: Args, context: ToolContext) => Promise<unknown>;
}

// Mapped node errors: the node's {code, message} stay verbatim, a hint is added beside them.
const HINTS: Record<string, string> = {
  PERMISSION_DENIED: "The service account does not hold the permission this needs. Permissions are fixed server-side by its roles; a node-owner must change them. Do not retry.",
  ESCALATION_REFUSED: "Refused: an admin cannot grant what it does not hold itself. Choose a role within the service account's own permissions.",
  CUSTODY_DISABLED: "Custody is disabled on this node (CustodialAccounts__CustodyMode); nothing was created.",
  STEP_UP_REQUIRED: "The node still wants a fresher login after one automatic re-login; try again shortly.",
  ADMIN_LOCKED: "The service account is locked after failed logins; wait or have a node-owner reset it. Do not retry in a loop.",
};

function errorBody(error: unknown): { code: string; message: string; hint?: string; status?: number } {
  if (error instanceof NodeError) {
    const hint = HINTS[error.code];
    return { code: error.code, message: error.message, ...(hint ? { hint } : {}), ...(error.status ? { status: error.status } : {}) };
  }
  if (error instanceof ToolRefusal) return { code: "REFUSED_LOCALLY", message: error.message };
  return { code: "INTERNAL_ERROR", message: error instanceof Error ? error.message : "Unexpected failure." };
}

const GENESIS_VIEW_FIELDS = pickListOf("platform_genesis_status");
const GENESIS_PREVIEW_FIELDS = pickListOf("platform_genesis_preview");
const ONRAMP_PARTITION_FIELDS = pickListOf("onramp_partition_set");
const PRICE_FIELDS = pickListOf("price_schedule_register");
/** Exact positive decimal, at most 13 integer and 18 fraction digits: what the node parses as a rate. */
const RATE_PATTERN = /^\d{1,13}(\.\d{1,18})?$/;
const GENESIS_NETWORKS = ["Devnet", "Testnet", "Mainnet"];
const BASE_UNITS_PATTERN = /^\d{1,20}$/;

/** Digit-only base-unit amounts: the node parses them as exact integers, so anything else is refused here. */
function baseUnits(args: Args, name: string): string {
  const value = text(args, name, { required: true, max: 20 })!;
  if (!BASE_UNITS_PATTERN.test(value)) throw new ToolRefusal(`${name} must be a digit-only integer string (base units).`);
  return value;
}

function genesisVersion(args: Args): number {
  const version = integer(args, "version", 0, Number.MAX_SAFE_INTEGER);
  if (version === undefined) throw new ToolRefusal("version is required (read it from platform_genesis_status).");
  return version;
}

const WALLET_FIELDS = pickListOf("custody_wallets_list");
const INVITATION_FIELDS = pickListOf("invitations_list");
const STATUS_FIELDS = pickListOf("custody_wallet_archive");
const CREATED_INVITATION_FIELDS = pickListOf("invitation_create");

const handlers: ToolDefinition[] = [
  {
    name: "whoami",
    async handler(args, { session, config }) {
      exactKeys(args, []);
      const { data } = await session.request<Record<string, unknown>>("GET", "/api/node-admin/me");
      const admin = (data.admin ?? {}) as Record<string, unknown>;
      return {
        principal: data.principal,
        adminId: admin.id,
        username: admin.username ?? config.username,
        roles: admin.roles,
        permissions: data.permissions,
        nodeUrl: config.nodeOrigin,
        sessionAgeSeconds: session.sessionAgeSeconds(),
        sessionExpiresAt: pickFields(data.session, ["expiresAt"]).expiresAt,
      };
    },
  },
  {
    name: "node_status",
    async handler(args, { session }) {
      exactKeys(args, []);
      const section = async (read: () => Promise<unknown>): Promise<unknown> => {
        try {
          return await read();
        } catch (error) {
          return { error: errorBody(error) };
        }
      };
      const [health, custody, registration] = await Promise.all([
        section(async () => ({ status: (await session.publicGet("/health")).status })),
        section(async () => (await session.request("GET", "/api/operator/custody/status")).data),
        section(async () => (await session.publicGet("/api/registration/policy")).data),
      ]);
      return { health, custody, registration };
    },
  },
  {
    name: "custody_wallets_list",
    async handler(args, { session }) {
      exactKeys(args, ["status"]);
      const status = identifier(args, "status", false);
      const data = (await session.request<{ items?: unknown[] }>("GET", `/api/operator/custody/wallets${status ? `?status=${encodeURIComponent(status)}` : ""}`)).data;
      return { items: (data?.items ?? []).map((wallet) => pickFields(wallet, WALLET_FIELDS)) };
    },
  },
  {
    name: "custody_wallet_create",
    describe: (args) => ({ action: "custody.wallet.create", target: `chain:${String(args.chain)}` }),
    async handler(args, { session }) {
      exactKeys(args, ["chain", "label", "purpose", "reason"]);
      const chain = text(args, "chain", { required: true, max: 64 })!;
      const body = { chain, label: text(args, "label", { required: true, max: 200 }), purpose: text(args, "purpose", { max: 500 }) };
      const response = await session.request<{ id?: string }>("POST", "/api/operator/custody/wallets", { body, needsRecent: true });
      return written(response.status, pickFields(response.data, WALLET_FIELDS), String(response.data?.id ?? `chain:${chain}`));
    },
  },
  {
    name: "custody_wallet_update",
    describe: (args) => ({ action: "custody.wallet.update", target: String(args.id) }),
    async handler(args, { session }) {
      exactKeys(args, ["id", "label", "purpose", "reason"]);
      const id = uuid(args, "id");
      const body = { label: text(args, "label", { max: 200 }), purpose: text(args, "purpose", { max: 500 }) };
      if (body.label === undefined && body.purpose === undefined) throw new ToolRefusal("Give label and/or purpose.");
      const response = await session.request("PATCH", `/api/operator/custody/wallets/${id}`, { body, needsRecent: true });
      return written(response.status, pickFields(response.data, WALLET_FIELDS), id);
    },
  },
  {
    name: "custody_wallet_archive",
    describe: (args) => ({ action: "custody.wallet.archive", target: String(args.id) }),
    async handler(args, { session }) {
      exactKeys(args, ["id", "confirm", "reason"]);
      requireConfirm(args, "archiving a wallet");
      const id = uuid(args, "id");
      const response = await session.request("POST", `/api/operator/custody/wallets/${id}/archive`, { needsRecent: true });
      return written(response.status, pickFields(response.data, STATUS_FIELDS), id);
    },
  },
  {
    name: "custody_wallet_transfer_custodian",
    describe: (args) => ({ action: "custody.wallet.transfer-custodian", target: String(args.id) }),
    async handler(args, { session }) {
      exactKeys(args, ["id", "toAdminId", "confirm", "reason"]);
      requireConfirm(args, "transferring custody of a wallet");
      const id = uuid(args, "id");
      const toAdminId = uuid(args, "toAdminId");
      const response = await session.request("POST", `/api/operator/custody/wallets/${id}/transfer-custodian`, { body: { toAdminId }, needsRecent: true });
      return written(response.status, pickFields(response.data, WALLET_FIELDS), id);
    },
  },
  {
    name: "invitations_list",
    async handler(args, { session }) {
      exactKeys(args, ["status"]);
      const status = oneOf(args, "status", ["pending", "accepted", "revoked", "expired"], false);
      const data = (await session.request<{ items?: unknown[] }>("GET", `/api/operator/invitations${status ? `?status=${status}` : ""}`)).data;
      return { items: (data?.items ?? []).map((invitation) => pickFields(invitation, INVITATION_FIELDS)) };
    },
  },
  {
    name: "invitation_create",
    describe: (args) => ({ action: "invitation.create", target: `kind:${String(args.kind)}` }),
    async handler(args, { session, config }) {
      exactKeys(args, ["kind", "email", "displayName", "nodeAdminRole", "verified", "confirm", "expiresInHours", "note", "reason"]);
      const kind = oneOf(args, "kind", ["dapp-builder", "node-admin"])!;
      if (args.verified !== undefined && typeof args.verified !== "boolean") throw new ToolRefusal("verified must be a boolean.");
      if (kind === "node-admin" && !config.allowAdminInvites) {
        throw new ToolRefusal("node-admin invitations are disabled on this server (set AZOA_NODE_MCP_ALLOW_ADMIN_INVITES=1 to enable).");
      }
      if (kind === "node-admin" || args.verified === true) requireConfirm(args, kind === "node-admin" ? "a node-admin invitation" : "a verified invitation");
      // Role names are normalised, then checked against the fixed built-in list; node-owner is never invitable.
      const roleText = text(args, "nodeAdminRole", { max: 64 })?.trim().toLowerCase();
      const nodeAdminRole = roleText === undefined ? undefined : oneOf({ role: roleText }, "role", INVITABLE_ADMIN_ROLES);
      if (kind === "node-admin" && nodeAdminRole === undefined) throw new ToolRefusal("nodeAdminRole is required for node-admin invitations.");
      if (kind === "dapp-builder" && nodeAdminRole !== undefined) throw new ToolRefusal("nodeAdminRole applies to node-admin invitations only.");
      const body = {
        kind,
        email: text(args, "email", { max: 320 }),
        displayName: text(args, "displayName", { max: 200 }),
        nodeAdminRole,
        verified: args.verified,
        expiresInHours: integer(args, "expiresInHours", 1, 720),
        note: text(args, "note", { max: 500 }),
      };
      const response = await session.request<{ id?: string }>("POST", "/api/operator/invitations", { body, needsRecent: true });
      // Only these fields leave the tool; inviteUrl is the one-time credential the caller asked for.
      return written(response.status, pickFields(response.data, CREATED_INVITATION_FIELDS), String(response.data?.id ?? `kind:${kind}`));
    },
  },
  {
    name: "invitation_revoke",
    describe: (args) => ({ action: "invitation.revoke", target: String(args.id) }),
    async handler(args, { session }) {
      exactKeys(args, ["id", "confirm", "reason"]);
      requireConfirm(args, "revoking an invitation");
      const id = uuid(args, "id");
      const response = await session.request("POST", `/api/operator/invitations/${id}/revoke`, { needsRecent: true });
      return written(response.status, pickFields(response.data, STATUS_FIELDS), id);
    },
  },
  {
    name: "money_read",
    async handler(args, { session }) {
      exactKeys(args, ["resource", "id", "query"]);
      const resource = oneOf(args, "resource", Object.keys(MONEY_READ_RESOURCES) as MoneyResource[])!;
      const id = identifier(args, "id", false);
      const spec: { path: string | null; withId?: string } = MONEY_READ_RESOURCES[resource];
      const base = id === undefined ? spec.path : spec.withId?.replace("{id}", id);
      if (!base) throw new ToolRefusal(id === undefined ? `${resource} needs an id.` : `${resource} does not take an id.`);
      if (!matchAllowedGet(base)) throw new ToolRefusal(`${resource} is not an allowed read route.`);
      return (await session.request("GET", `${base}${queryString(args.query)}`)).data;
    },
  },
  {
    name: "money_recover",
    describe: (args) => ({ action: `money.${String(args.action)}`, target: String(args.id ?? "treasury") }),
    async handler(args, { session }) {
      exactKeys(args, ["action", "id", "treasury", "expectedVersion", "providerRefundId", "confirm", "reason"]);
      const action = oneOf(args, "action", Object.keys(MONEY_RECOVER_ACTIONS))!;
      const reason = reasonOf(args);
      // Confirmation gate: nothing leaves this process unless the caller said yes explicitly.
      requireConfirm(args, "a money recovery action");
      const spec = MONEY_RECOVER_ACTIONS[action]!;
      const id = spec.path.includes("{id}") ? identifier(args, "id")! : undefined;
      const path = id === undefined ? spec.path : spec.path.replace("{id}", id);
      let body: Record<string, unknown> | undefined = spec.noBody ? undefined : { reason };
      let target = id ?? "treasury";
      if (spec.needs === "treasury") {
        const treasury = args.treasury as Record<string, unknown> | undefined;
        if (!treasury || typeof treasury.chain !== "string" || typeof treasury.projectReference !== "string" || typeof treasury.tenantId !== "string" || !UUID_PATTERN.test(treasury.tenantId)) {
          throw new ToolRefusal("treasury needs {chain, tenantId (UUID), projectReference}.");
        }
        body = { ...body, chain: treasury.chain, tenantId: treasury.tenantId, projectReference: treasury.projectReference };
        target = `${treasury.tenantId}/${treasury.projectReference}`;
      }
      if (spec.needs === "expectedVersion") {
        const expectedVersion = integer(args, "expectedVersion", 0, Number.MAX_SAFE_INTEGER);
        if (expectedVersion === undefined) throw new ToolRefusal("dex-settle-review needs expectedVersion.");
        body = { expectedVersion, reason };
      }
      if (action === "on-ramp-refund" && args.providerRefundId !== undefined) body = { ...body, providerRefundId: text(args, "providerRefundId", { max: 200 }) };
      const response = await session.request(spec.method, path, { body, needsRecent: true });
      return written(response.status, response.data, target);
    },
  },
  {
    name: "platform_genesis_status",
    async handler(args, { session }) {
      exactKeys(args, ["id"]);
      const id = identifier(args, "id")!;
      const path = `/api/admin/platform-token/creation/${id}`;
      if (!matchAllowedGet(path)) throw new ToolRefusal("That is not an allowed genesis read route.");
      return pickFields((await session.request("GET", path)).data, GENESIS_VIEW_FIELDS);
    },
  },
  {
    name: "platform_genesis_authorize_accept",
    describe: (args) => ({ action: "platform-genesis.authorize-accept", target: String(args.id) }),
    async handler(args, { session }) {
      exactKeys(args, ["id", "version", "maxNetworkFeeBaseUnits", "maxMinimumBalanceBaseUnits", "expectedPayerAddress", "requestId", "reason"]);
      const id = identifier(args, "id")!;
      const body = {
        version: genesisVersion(args),
        requestId: args.requestId === undefined ? randomUUID() : uuid(args, "requestId"),
        maxNetworkFeeBaseUnits: baseUnits(args, "maxNetworkFeeBaseUnits"),
        maxMinimumBalanceBaseUnits: baseUnits(args, "maxMinimumBalanceBaseUnits"),
        expectedPayerAddress: text(args, "expectedPayerAddress", { required: true, max: 128 }),
      };
      const response = await session.request("POST", `/api/admin/platform-token/creation/${id}/authorize-and-accept`, { body, needsRecent: true });
      return written(response.status, pickFields(response.data, GENESIS_VIEW_FIELDS), id);
    },
  },
  {
    name: "platform_genesis_continue",
    describe: (args) => ({ action: "platform-genesis.continue", target: String(args.id) }),
    async handler(args, { session }) {
      exactKeys(args, ["id", "version", "confirmIrreversible", "requestId", "reason"]);
      if (args.confirmIrreversible !== true) throw new ToolRefusal("Not done: continuing genesis broadcasts an irreversible transaction on mainnet and needs confirmIrreversible: true. Ask the owner first.");
      const id = identifier(args, "id")!;
      const body = { version: genesisVersion(args), requestId: args.requestId === undefined ? randomUUID() : uuid(args, "requestId") };
      const response = await session.request("POST", `/api/admin/platform-token/creation/${id}/continue`, { body, needsRecent: true });
      return written(response.status, pickFields(response.data, GENESIS_VIEW_FIELDS), id);
    },
  },
  {
    name: "platform_genesis_preview",
    async handler(args, { session }) {
      exactKeys(args, ["id"]);
      const id = identifier(args, "id")!;
      const path = `/api/admin/platform-token/creation/${id}/preview`;
      if (!matchAllowedGet(path)) throw new ToolRefusal("That is not an allowed genesis read route.");
      return pickFields((await session.request("GET", path)).data, GENESIS_PREVIEW_FIELDS);
    },
  },
  {
    name: "platform_genesis_confirm",
    describe: (args) => ({ action: "platform-genesis.confirm", target: String(args.id) }),
    async handler(args, { session }) {
      exactKeys(args, ["id", "version", "expectedTotalBaseUnits", "expectedNetwork", "confirmIrreversible", "requestId", "reason"]);
      if (args.confirmIrreversible !== true) throw new ToolRefusal("Not done: confirming genesis broadcasts an irreversible transaction on mainnet and needs confirmIrreversible: true. Ask the owner first.");
      const id = identifier(args, "id")!;
      const expectedNetwork = text(args, "expectedNetwork", { required: true, max: 16 })!;
      if (!GENESIS_NETWORKS.includes(expectedNetwork)) throw new ToolRefusal("expectedNetwork must be Devnet, Testnet or Mainnet.");
      const body = {
        version: genesisVersion(args),
        requestId: args.requestId === undefined ? randomUUID() : uuid(args, "requestId"),
        confirmIrreversible: true,
        expectedTotalBaseUnits: baseUnits(args, "expectedTotalBaseUnits"),
        expectedNetwork,
      };
      const response = await session.request("POST", `/api/admin/platform-token/creation/${id}/confirm`, { body, needsRecent: true });
      return written(response.status, pickFields(response.data, GENESIS_VIEW_FIELDS), id);
    },
  },
  {
    name: "onramp_partition_set",
    describe: () => ({ action: "onramp.partition-set", target: "on-ramp" }),
    async handler(args, { session }) {
      exactKeys(args, ["budgetBaseUnits", "confirm", "reason"]);
      reasonOf(args);
      requireConfirm(args, "setting the on-ramp budget");
      const body = { partitions: { "on-ramp": baseUnits(args, "budgetBaseUnits") } };
      const response = await session.request("POST", "/api/admin/platform-token/partitions", { body, needsRecent: true });
      return written(response.status, pickFields(response.data, ONRAMP_PARTITION_FIELDS), "on-ramp");
    },
  },
  {
    name: "price_schedule_register",
    describe: (args) => ({ action: "price-schedule.register", target: `${String(args.chainType)}/${String(args.assetId)}` }),
    async handler(args, { session }) {
      exactKeys(args, ["chainType", "assetId", "unitsPerMinorUnit", "source", "note", "expectedCurrentVersion", "confirm", "reason"]);
      reasonOf(args);
      requireConfirm(args, "registering the node price");
      const chainType = identifier(args, "chainType")!;
      const assetId = identifier(args, "assetId")!;
      const unitsPerMinorUnit = text(args, "unitsPerMinorUnit", { required: true, max: 40 })!;
      if (!RATE_PATTERN.test(unitsPerMinorUnit) || !/[1-9]/.test(unitsPerMinorUnit)) throw new ToolRefusal("unitsPerMinorUnit must be a positive decimal string (no exponent), e.g. \"100\".");
      const source = text(args, "source", { required: true, max: 128 })!;
      const note = text(args, "note", { max: 400 });
      const expectedCurrentVersion = integer(args, "expectedCurrentVersion", 0, Number.MAX_SAFE_INTEGER);
      const body = { chainType, assetId, currencyCode: "USD", unitsPerMinorUnit, source, ...(note ? { note } : {}), ...(expectedCurrentVersion === undefined ? {} : { expectedCurrentVersion }) };
      const response = await session.request("POST", "/api/operator/fiat/price-schedule", { body, needsRecent: true });
      return written(response.status, pickFields(response.data, PRICE_FIELDS), `${chainType}/${assetId}`);
    },
  },
  {
    name: "audit_tail",
    async handler(args, { session }) {
      exactKeys(args, ["limit", "actionPrefix"]);
      const limit = integer(args, "limit", 1, 200) ?? 50;
      const actionPrefix = text(args, "actionPrefix", { max: 100 });
      const window = actionPrefix ? 500 : limit;
      const head = (await session.request<{ head: { seq: number } }>("GET", "/api/node-admin/audit?afterSeq=0&limit=1")).data.head.seq;
      const afterSeq = Math.max(0, head - window);
      const page = (await session.request<{ rows: AuditRow[] }>("GET", `/api/node-admin/audit?afterSeq=${afterSeq}&limit=${window}`)).data;
      const rows = (actionPrefix ? page.rows.filter((row) => row.action.startsWith(actionPrefix)) : page.rows).slice(-limit);
      return { headSeq: head, rows: rows.map(({ seq, at, actor, action, target, outcome }) => ({ seq, at, actor, action, target, outcome })) };
    },
  },
  {
    name: "audit_verify",
    async handler(args, { session }) {
      exactKeys(args, ["full"]);
      const server = (
        await session.request<{ ok: boolean; verifiedThroughSeq: number; headHash: string; firstBrokenSeq?: number }>("GET", `/api/node-admin/audit/verify${args.full === true ? "?full=true" : ""}`)
      ).data;
      let local: unknown = { skipped: `chain longer than ${LOCAL_VERIFY_ROW_CAP} rows or not ok` };
      if (server.ok && server.verifiedThroughSeq <= LOCAL_VERIFY_ROW_CAP) {
        const rows: AuditRow[] = [];
        let cursor = 0;
        while (cursor < server.verifiedThroughSeq) {
          const page = (await session.request<{ rows: AuditRow[] }>("GET", `/api/node-admin/audit?afterSeq=${cursor}&limit=500`)).data;
          if (page.rows.length === 0) break;
          rows.push(...page.rows.filter((row) => row.seq <= server.verifiedThroughSeq));
          cursor = page.rows[page.rows.length - 1]!.seq;
        }
        const recomputed = verifyChain(rows, null);
        local = {
          ok: recomputed.ok && recomputed.headHash === server.headHash && recomputed.verifiedThroughSeq === server.verifiedThroughSeq,
          verifiedThroughSeq: recomputed.verifiedThroughSeq,
        };
      }
      return { server, local };
    },
  },
  {
    name: "api_get",
    async handler(args, { session }) {
      exactKeys(args, ["path", "query"]);
      const path = text(args, "path", { required: true, max: 400 })!;
      // Deny by default: only a GET entry in the generated allow-list passes; no HTTP call happens otherwise.
      const route = matchAllowedGet(path);
      if (!route) throw new ToolRefusal("That path is not an allowed GET route (deny by default).");
      return (await session.request("GET", `${path}${queryString(args.query)}`, { needsRecent: route.recent })).data;
    },
  },
];

interface Tool extends ToolDefinition {
  description: string;
  inputSchema: Record<string, unknown>;
  /** Write tools require `reason` and are logged to the local activity log on every path. */
  write: boolean;
}

// Handlers and manifest must list the same tools: a tool without a handler or without a manifest entry cannot load.
const handlerNames = handlers.map((handler) => handler.name);
const manifestNames = manifestTools.map((entry) => entry.name);
if (handlerNames.length !== manifestNames.length || handlerNames.some((name) => !manifestNames.includes(name))) {
  throw new Error(`tools.ts handlers (${handlerNames.join(", ")}) differ from the manifest tools (${manifestNames.join(", ")}).`);
}
const tools: Tool[] = manifestTools.map((entry) => ({ ...handlers.find((handler) => handler.name === entry.name)!, description: entry.description, inputSchema: entry.inputSchema, write: entry.class !== "read" }));

export const toolList = tools.map(({ name, description, inputSchema }) => ({ name, description, inputSchema }));

function clip(value: unknown): string {
  const rendered = JSON.stringify(value ?? null);
  return rendered.length > MAX_RESULT_CHARS ? `${rendered.slice(0, MAX_RESULT_CHARS)}...[truncated ${rendered.length - MAX_RESULT_CHARS} chars]` : rendered;
}

/** Runs one tool and never throws. Write tools are logged on every path, success or not. */
export async function callTool(name: string | undefined, rawArgs: unknown, context: ToolContext): Promise<{ text: string; isError: boolean }> {
  const tool = tools.find((candidate) => candidate.name === name);
  if (!tool) return { text: scrub(clip({ error: { code: "UNKNOWN_TOOL", message: `No tool "${String(name)}".` } })), isError: true };
  const args: Args = rawArgs && typeof rawArgs === "object" && !Array.isArray(rawArgs) ? (rawArgs as Args) : {};
  const described = tool.describe?.(args) ?? { action: tool.name, target: "" };
  const entry = (outcome: ActivityEntry["outcome"], status: number | null, extra: Partial<ActivityEntry> = {}): ActivityEntry => ({
    at: new Date(context.now()).toISOString(),
    tool: tool.name,
    action: described.action,
    target: described.target.slice(0, 200),
    reason: typeof args.reason === "string" ? args.reason.slice(0, 512) : "",
    status,
    outcome,
    ...extra,
  });
  try {
    if (tool.write) reasonOf(args);
    const outcome = await tool.handler(args, context);
    if (isWritten(outcome)) {
      context.log.append({ ...entry("ok", outcome.status), target: outcome.target.slice(0, 200) });
      return { text: scrub(clip(outcome.body)), isError: false };
    }
    return { text: scrub(clip(outcome)), isError: false };
  } catch (error) {
    const body = errorBody(error);
    if (tool.write) {
      const outcome = error instanceof ToolRefusal ? "refused-locally" : error instanceof NodeError && error.status ? "node-error" : "failed";
      context.log.append(entry(outcome, error instanceof NodeError ? error.status : null, { code: body.code }));
    }
    return { text: scrub(clip({ error: body })), isError: true };
  }
}
