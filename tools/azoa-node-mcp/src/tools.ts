import { randomUUID } from "node:crypto";
import { verifyChain, type AuditRow } from "../../azoa-node-cli/src/audit/chain.js";
import type { ActivityEntry, ActivityLog } from "./activityLog.js";
import { matchAllowedGet } from "./allowlist.js";
import type { Config } from "./config.js";
import { type Args, exactKeys, identifier, INVITABLE_ADMIN_ROLES, integer, oneOf, pickFields, queryString, reasonOf, requireConfirm, text, ToolRefusal, UUID_PATTERN, uuid } from "./input.js";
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

interface ToolDefinition {
  name: string;
  description: string;
  inputSchema: Record<string, unknown>;
  /** Write tools require `reason` and are logged to the local activity log on every path. */
  write: boolean;
  /** Action and target for the log line when the call fails before the handler names them. */
  describe?: (args: Args) => { action: string; target: string };
  handler: (args: Args, context: ToolContext) => Promise<unknown>;
}

const reasonProperty = { type: "string", description: "Why you are doing this (required; recorded in the local activity log)." };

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

const GENESIS_VIEW_FIELDS = ["operationId", "version", "state", "chainType", "network", "assetId", "transactionId", "detail", "quote", "walletAddress", "purpose"];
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

const confirmProperty = { type: "boolean", description: "Must be true. Ask the owner first." };
const WALLET_FIELDS = ["id", "chain", "address", "label", "purpose", "status", "custodianAdminId", "createdAt"];
const INVITATION_FIELDS = ["id", "kind", "email", "displayName", "nodeAdminRole", "verified", "status", "createdAt", "expiresAt", "acceptedAt"];
const noArguments = { type: "object", properties: {}, additionalProperties: false };
const idSchema = (extra: Record<string, unknown> = {}, required: string[] = [], confirm = false) => ({
  type: "object",
  properties: { id: { type: "string" }, ...extra, ...(confirm ? { confirm: confirmProperty } : {}), reason: reasonProperty },
  required: ["id", ...required, ...(confirm ? ["confirm"] : []), "reason"],
  additionalProperties: false,
});

const tools: ToolDefinition[] = [
  {
    name: "whoami",
    description: "Show which node admin this server acts as: admin id, username, roles, permissions, node URL and session age.",
    inputSchema: noArguments,
    write: false,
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
    description: "Node health, custody status and registration mode. Each section reports its own error if it cannot be read.",
    inputSchema: noArguments,
    write: false,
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
    description: "List the platform's system custodial wallets (custody.wallets.read).",
    inputSchema: { type: "object", properties: { status: { type: "string", description: "Filter, e.g. active or archived." } }, additionalProperties: false },
    write: false,
    async handler(args, { session }) {
      exactKeys(args, ["status"]);
      const status = identifier(args, "status", false);
      const data = (await session.request<{ items?: unknown[] }>("GET", `/api/operator/custody/wallets${status ? `?status=${encodeURIComponent(status)}` : ""}`)).data;
      return { items: (data?.items ?? []).map((wallet) => pickFields(wallet, WALLET_FIELDS)) };
    },
  },
  {
    name: "custody_wallet_create",
    description: "Create a system custodial wallet. Answers CUSTODY_DISABLED where the node has no custody mode. No signing or spending is possible through this server.",
    inputSchema: {
      type: "object",
      properties: { chain: { type: "string" }, label: { type: "string" }, purpose: { type: "string" }, reason: reasonProperty },
      required: ["chain", "label", "reason"],
      additionalProperties: false,
    },
    write: true,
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
    description: "Rename or re-describe a system custodial wallet.",
    inputSchema: idSchema({ label: { type: "string" }, purpose: { type: "string" } }),
    write: true,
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
    description: "Archive a system custodial wallet.",
    inputSchema: idSchema({}, [], true),
    write: true,
    describe: (args) => ({ action: "custody.wallet.archive", target: String(args.id) }),
    async handler(args, { session }) {
      exactKeys(args, ["id", "confirm", "reason"]);
      requireConfirm(args, "archiving a wallet");
      const id = uuid(args, "id");
      const response = await session.request("POST", `/api/operator/custody/wallets/${id}/archive`, { needsRecent: true });
      return written(response.status, pickFields(response.data, ["id", "status"]), id);
    },
  },
  {
    name: "custody_wallet_transfer_custodian",
    description: "Hand a system custodial wallet to another node admin.",
    inputSchema: idSchema({ toAdminId: { type: "string" } }, ["toAdminId"], true),
    write: true,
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
    description: "List platform invitations.",
    inputSchema: { type: "object", properties: { status: { type: "string", enum: ["pending", "accepted", "revoked", "expired"] } }, additionalProperties: false },
    write: false,
    async handler(args, { session }) {
      exactKeys(args, ["status"]);
      const status = oneOf(args, "status", ["pending", "accepted", "revoked", "expired"], false);
      const data = (await session.request<{ items?: unknown[] }>("GET", `/api/operator/invitations${status ? `?status=${status}` : ""}`)).data;
      return { items: (data?.items ?? []).map((invitation) => pickFields(invitation, INVITATION_FIELDS)) };
    },
  },
  {
    name: "invitation_create",
    description:
      "Create a platform invitation. SENSITIVE: the result contains the one-time inviteUrl, which is a credential. Show it only to the person who asked for it; never store or repeat it elsewhere. It is not written to the activity log.",
    inputSchema: {
      type: "object",
      properties: {
        kind: { type: "string", enum: ["dapp-builder", "node-admin"] },
        email: { type: "string" },
        displayName: { type: "string" },
        nodeAdminRole: { type: "string", description: "Built-in role for kind=node-admin (never node-owner)." },
        verified: { type: "boolean", description: "Verified invitations need confirm: true." },
        confirm: { type: "boolean", description: "Must be true for kind=node-admin or verified=true. Ask the owner first." },
        expiresInHours: { type: "integer", minimum: 1, maximum: 720 },
        note: { type: "string" },
        reason: reasonProperty,
      },
      required: ["kind", "reason"],
      additionalProperties: false,
    },
    write: true,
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
      return written(response.status, pickFields(response.data, ["id", "kind", "inviteUrl", "expiresAt", "verified", "nodeAdminRole"]), String(response.data?.id ?? `kind:${kind}`));
    },
  },
  {
    name: "invitation_revoke",
    description: "Revoke a platform invitation.",
    inputSchema: idSchema({}, [], true),
    write: true,
    describe: (args) => ({ action: "invitation.revoke", target: String(args.id) }),
    async handler(args, { session }) {
      exactKeys(args, ["id", "confirm", "reason"]);
      requireConfirm(args, "revoking an invitation");
      const id = uuid(args, "id");
      const response = await session.request("POST", `/api/operator/invitations/${id}/revoke`, { needsRecent: true });
      return written(response.status, pickFields(response.data, ["id", "status"]), id);
    },
  },
  {
    name: "money_read",
    description: `Read money data (money.read; the node audits these reads). resource: ${Object.keys(MONEY_READ_RESOURCES).join(", ")}. Resources named *-accounts, *-intents, *-issued, *-by-tenant, *-floats and *-creation are lookups and need id (user, intent, tenant or record id).`,
    inputSchema: {
      type: "object",
      properties: {
        resource: { type: "string", enum: Object.keys(MONEY_READ_RESOURCES) },
        id: { type: "string" },
        query: { type: "object", description: "Optional query parameters, e.g. {limit: 50}.", additionalProperties: { type: ["string", "number", "boolean"] } },
      },
      required: ["resource"],
      additionalProperties: false,
    },
    write: false,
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
    description:
      "Operator recovery action on money flows (fiat-event-replay; payout-advance/return/recover/park/restart; on-ramp-resume/refund; treasury-resolve/close; dex-settle-review). Changes real value state: refused locally unless confirm is true and a reason is given. Audited by the node and in the local activity log.",
    inputSchema: {
      type: "object",
      properties: {
        action: { type: "string", enum: Object.keys(MONEY_RECOVER_ACTIONS) },
        id: { type: "string", description: "Record id (event, payout, intent or swap operation)." },
        treasury: { type: "object", description: "For treasury-resolve/close: {chain, tenantId, projectReference}." },
        expectedVersion: { type: "integer", description: "For dex-settle-review: the operation's current version." },
        providerRefundId: { type: "string", description: "Optional, on-ramp-refund." },
        confirm: { type: "boolean", description: "Must be true." },
        reason: reasonProperty,
      },
      required: ["action", "confirm", "reason"],
      additionalProperties: false,
    },
    write: true,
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
    description: "Read one platform genesis creation operation (money.read): state, version, quote with fee/minimum balance/payer/expiry, asset and transaction ids. Read this for the exact version before platform_genesis_authorize_accept.",
    inputSchema: { type: "object", properties: { id: { type: "string", description: "Genesis operation id (32 or 64 hex)." } }, required: ["id"], additionalProperties: false },
    write: false,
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
    description:
      "Platform genesis, one call: re-bind this session's fresh authority, get a fresh quote and accept it only if it is within your caps and payer. Never signs or broadcasts (platform_genesis_continue does that, separately). Refusals carry a code: STALE_OPERATOR_SESSION, QUOTE_OVER_CAP, PAYER_MISMATCH, VERSION_CHANGED. After VERSION_CHANGED, call platform_genesis_status for the current version and retry with a NEW requestId.",
    inputSchema: {
      type: "object",
      properties: {
        id: { type: "string", description: "Genesis operation id." },
        version: { type: "integer", minimum: 0, description: "Operation version from platform_genesis_status." },
        maxNetworkFeeBaseUnits: { type: "string", description: "Digit-only cap, e.g. \"10000\" (0.01 ALGO)." },
        maxMinimumBalanceBaseUnits: { type: "string", description: "Digit-only cap, e.g. \"100000\" (0.1 ALGO)." },
        expectedPayerAddress: { type: "string", description: "The payer address from platform_genesis_status; the quote must name exactly this payer." },
        requestId: { type: "string", description: "Optional UUID to make a retry idempotent; generated when omitted." },
        reason: reasonProperty,
      },
      required: ["id", "version", "maxNetworkFeeBaseUnits", "maxMinimumBalanceBaseUnits", "expectedPayerAddress", "reason"],
      additionalProperties: false,
    },
    write: true,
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
    description:
      "Platform genesis: authorize and CONTINUE the operation. On mainnet this signs and BROADCASTS the real, irreversible asset-creation transaction and spends real fees. Requires confirmIrreversible: true; run platform_genesis_authorize_accept first and ask the owner before calling.",
    inputSchema: {
      type: "object",
      properties: {
        id: { type: "string", description: "Genesis operation id." },
        version: { type: "integer", minimum: 0, description: "Operation version from platform_genesis_status." },
        confirmIrreversible: { type: "boolean", description: "Must be true. Broadcasts on mainnet; cannot be undone." },
        requestId: { type: "string", description: "Optional UUID to make a retry idempotent; generated when omitted." },
        reason: reasonProperty,
      },
      required: ["id", "version", "confirmIrreversible", "reason"],
      additionalProperties: false,
    },
    write: true,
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
    name: "audit_tail",
    description: "Most recent node-admin audit rows (audit.read), newest last. actionPrefix filters by action name.",
    inputSchema: { type: "object", properties: { limit: { type: "integer", minimum: 1, maximum: 200 }, actionPrefix: { type: "string" } }, additionalProperties: false },
    write: false,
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
    description: "Ask the node to verify its audit hash chain, then recompute it locally when it is short enough. full=true re-walks from genesis (rate limited).",
    inputSchema: { type: "object", properties: { full: { type: "boolean" } }, additionalProperties: false },
    write: false,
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
    description:
      "Generic READ of an operator/node-admin route. Allowed only for GET routes in the allow-list generated from the node's route-permission map; anything else is refused locally. There is no generic write tool.",
    inputSchema: {
      type: "object",
      properties: { path: { type: "string", description: "Absolute path, e.g. /api/admin/fiat-payouts/abc." }, query: { type: "object", additionalProperties: { type: ["string", "number", "boolean"] } } },
      required: ["path"],
      additionalProperties: false,
    },
    write: false,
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
