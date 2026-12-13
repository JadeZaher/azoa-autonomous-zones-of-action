import { readFileSync } from "node:fs";
import Ajv from "ajv";
import { afterEach, describe, expect, it } from "vitest";
import manifestDocument from "../../node-admin-tools/manifest.json";
import schema from "../../node-admin-tools/manifest.schema.json";
import { allowedGetTemplates, matchAllowedGet } from "../src/allowlist.js";
import { MONEY_READ_RESOURCES, MONEY_RECOVER_ACTIONS } from "../src/moneyRoutes.js";
import { toolList } from "../src/tools.js";
// @ts-expect-error plain .mjs helpers shared with the generators
import { PERMISSIONS_SOURCE, ROUTE_MAP_SOURCE, parseRouteMap } from "../scripts/route-map.mjs";
// @ts-expect-error plain .mjs helper shared with the sync script
import { MANIFEST_PATH, routeKey, syncManifestRoutes } from "../scripts/manifest-routes.mjs";
import { createHarness, type Harness } from "./harness.js";

interface Route { method: string; template: string; source: string; permission: string | null; recent: boolean }
interface Tool {
  name: string; description: string; inputSchema: { properties: Record<string, any>; required?: string[]; [key: string]: any };
  extraChecks?: { when: unknown; check: string; argument: string }[]; pickListOverrides?: { when: { argument: string; equals?: unknown }; pickList: string[] }[];
  permission: string | null; permissionFromRoute?: true; extraPermissions?: { when: unknown; permission: string }[];
  class: "read" | "write" | "consequential" | "irreversible"; classOverrides?: { when: unknown; class: Tool["class"] }[];
  confirmArgument: string | null; remoteAddsConfirm?: true; ticket: boolean; serverStateVersion: string | null;
  routes: Route[]; pickList: string[] | null; sensitiveOutput?: string[]; deniedPathPatterns?: string[];
  annotations: { readOnlyHint: boolean; destructiveHint: boolean };
}
const manifest = manifestDocument as unknown as { neverGrantablePermissions: string[]; tools: Tool[] };
const byName = (name: string) => manifest.tools.find((tool) => tool.name === name)!;

const permissionsSource = readFileSync(PERMISSIONS_SOURCE, "utf8");
const KNOWN_PERMISSIONS = new Set([...permissionsSource.matchAll(/public const string \w+ = "([a-z][a-z.]*\.[a-z.]+)";/g)].map((match) => match[1]!));
const routeMap = parseRouteMap(readFileSync(ROUTE_MAP_SOURCE, "utf8"), permissionsSource);
const read = (relative: string) => readFileSync(new URL(`../../../${relative}`, import.meta.url), "utf8");
const ELEVATED_MONEY = ["money.operate", "recovery.operate", "platform.genesis"];
const allPermissionsOf = (tool: Tool) => [tool.permission, ...(tool.extraPermissions ?? []).map((extra) => extra.permission), ...tool.routes.map((route) => route.permission)].filter((permission): permission is string => permission !== null);

describe("manifest shape", () => {
  it("validates against manifest.schema.json", () => {
    const validate = new Ajv({ strict: false, allErrors: true }).compile(schema);
    expect(validate(manifestDocument), JSON.stringify(validate.errors)).toBe(true);
  });
});

describe("drift against the C# route map", () => {
  it("route permissions equal the map (run `npm run sync:manifest` after changing it)", () => {
    expect(syncManifestRoutes(manifestDocument, routeMap)).toEqual(manifestDocument);
    expect(MANIFEST_PATH.pathname).toMatch(/node-admin-tools\/manifest\.json$/);
  });

  it("every route-map route resolves to exactly one map row, and a stale route is reported", () => {
    const stale = { ...manifestDocument, tools: [{ ...manifest.tools[0], routes: [{ method: "GET", template: "/api/gone/{id}", source: "route-map" }] }] };
    expect(() => syncManifestRoutes(stale, routeMap)).toThrow(/not in the C# route map/);
    expect(new Set(routeMap.map((row: { method: string; template: string }) => routeKey(row.method, row.template))).size).toBe(routeMap.length);
  });

  it("node-admin-controller and public routes still exist in the controllers with the declared permission", () => {
    const audit = read("Controllers/NodeAdminAuditController.cs");
    const policies = read("Services/NodeAdmin/NodeAdminAuthorization.cs");
    expect(read("Controllers/NodeAdminAuthController.cs")).toMatch(/\[Route\("api\/node-admin"\)\][\s\S]*\[HttpGet\("me"\)\]/);
    expect(audit).toMatch(/\[Route\("api\/node-admin\/audit"\)\]\s*\[Authorize\(Policy = NodeAdminPolicies\.AuditRead\)\]/);
    expect(audit).toMatch(/\[HttpGet\("verify"\)\]/);
    expect(policies).toMatch(/AuditRead = "NodeAdmin:audit\.read"/);
    expect(read("Controllers/RegistrationPolicyController.cs")).toMatch(/\[HttpGet\("policy"\)\]/);
    expect(read("Observability/HealthCheckExtensions.cs")).toMatch(/MapHealthChecks\("\/health"/);
    const nonMap = manifest.tools.flatMap((tool) => tool.routes).filter((route) => route.source !== "route-map");
    expect([...new Set(nonMap.map((route) => `${route.method} ${route.template} ${route.permission}`))].sort()).toEqual([
      "GET /api/node-admin/audit audit.read",
      "GET /api/node-admin/audit/verify audit.read",
      "GET /api/node-admin/me null",
      "GET /api/registration/policy null",
      "GET /health null",
    ]);
  });

  it("money_read and money_recover reach exactly the routes the stdio tables hold", () => {
    const readTemplates = Object.values(MONEY_READ_RESOURCES).flatMap((spec) => [spec.path, "withId" in spec ? spec.withId : null]).filter(Boolean) as string[];
    const recover = Object.values(MONEY_RECOVER_ACTIONS).map((action) => `${action.method} ${action.path}`);
    expect(byName("money_read").routes.map((route) => route.template).sort()).toEqual([...readTemplates].sort());
    expect(byName("money_recover").routes.map((route) => `${route.method} ${route.template}`).sort()).toEqual([...recover].sort());
    expect(byName("money_read").inputSchema.properties.resource.enum).toEqual(Object.keys(MONEY_READ_RESOURCES));
    expect(byName("money_recover").inputSchema.properties.action.enum).toEqual(Object.keys(MONEY_RECOVER_ACTIONS));
  });
});

describe("permissions architecture (HR-1)", () => {
  it("every tool declares a known permission; null is allowed only where the permission comes from elsewhere", () => {
    for (const tool of manifest.tools) {
      if (tool.permission === null) {
        expect(["whoami", "api_get"], `${tool.name} has no permission`).toContain(tool.name);
        if (tool.name === "api_get") expect(tool.permissionFromRoute).toBe(true);
      } else {
        expect(KNOWN_PERMISSIONS.has(tool.permission), `${tool.name}: unknown permission ${tool.permission}`).toBe(true);
      }
      for (const permission of allPermissionsOf(tool)) expect(KNOWN_PERMISSIONS.has(permission), `${tool.name}: unknown ${permission}`).toBe(true);
    }
  });

  it("a tool's permission matches its routes, except the one documented stricter route", () => {
    const stricterRoutes: Record<string, string[]> = { money_recover: ["recovery.operate"] };
    for (const tool of manifest.tools.filter((candidate) => candidate.permission !== null)) {
      for (const route of tool.routes.filter((candidate) => candidate.permission !== null)) {
        const allowed = [tool.permission, ...(stricterRoutes[tool.name] ?? [])];
        expect(allowed, `${tool.name} ${route.method} ${route.template}`).toContain(route.permission);
      }
    }
  });

  it("never-grantable permissions, root and node-owner administration, and webhook secrets have no entry", () => {
    expect([...manifest.neverGrantablePermissions].sort()).toEqual(["catalog.manage", "keys.rotate"]);
    for (const permission of manifest.neverGrantablePermissions) expect(KNOWN_PERMISSIONS.has(permission)).toBe(true);
    const routes = manifest.tools.flatMap((tool) => tool.routes);
    for (const tool of manifest.tools) {
      expect(allPermissionsOf(tool).filter((permission) => manifest.neverGrantablePermissions.includes(permission)), tool.name).toEqual([]);
      expect(tool.name).not.toMatch(/root|owner|secret|webhook|rotate|catalog|key/i);
    }
    for (const route of routes) {
      expect(route.template).not.toMatch(/webhook|\/oidc\/|key-rotation|holon-types|\/mcp(\/|$)/i);
      if (route.template.startsWith("/api/node-admin/")) expect(route.template).toMatch(/^\/api\/node-admin\/(me|audit(\/verify)?)$/);
    }
  });

  it("no pick-list carries a secret-bearing field; the one-time invite URL is declared sensitive", () => {
    const secretLike = /secret|password|passphrase|private|seed|signing|webhook|apikey|totp|hmac|credential|refresh/i;
    for (const tool of manifest.tools) {
      for (const field of tool.pickList ?? []) {
        expect(field, `${tool.name} pick-list`).not.toMatch(secretLike);
        if (/url$/i.test(field)) expect(tool.sensitiveOutput, `${tool.name}.${field}`).toContain(field);
      }
    }
  });

  it("api_get cannot reach a webhook-registration or /mcp path even though the route map lists them", () => {
    const patterns = (byName("api_get").deniedPathPatterns ?? []).map((source) => new RegExp(source, "i"));
    expect(patterns.length).toBeGreaterThan(0);
    const secretRoutes = routeMap.filter((row: { method: string; template: string }) => row.method === "GET" && /webhook-registration/.test(row.template));
    expect(secretRoutes.length).toBeGreaterThan(0);
    for (const row of secretRoutes) {
      const path = `/${row.template.replace(/\{[^}]+\}/g, "abc")}`;
      expect(patterns.some((pattern) => pattern.test(path)), path).toBe(true);
      expect(matchAllowedGet(path), path).toBeNull();
    }
    expect(patterns.some((pattern) => pattern.test("/mcp"))).toBe(true);
  });
});

describe("api_get exposure", () => {
  it("no allowed GET template reaches a never-grantable permission, oidc, webhook-registration, node-admin administration or /mcp", () => {
    const permissionOf = new Map(routeMap.filter((row: { method: string }) => row.method === "GET").map((row: { template: string; permission: string | null }) => [row.template, row.permission]));
    const templates = allowedGetTemplates();
    expect(templates.length).toBeGreaterThan(20);
    for (const template of templates) {
      expect(manifest.neverGrantablePermissions, template).not.toContain(permissionOf.get(template));
      expect(`/${template}`, template).not.toMatch(/oidc|webhook-registration|^\/api\/node-admin\/(admins|roles|root)|^\/mcp/i);
    }
    expect(matchAllowedGet("/api/admin/oidc/clients")).toBeNull();
  });
});

describe("invitation_create and custody_wallet_update declarations", () => {
  it("OD-4: a node-admin invite checks the role against the effective scope and never returns inviteUrl remotely", () => {
    const invitation = byName("invitation_create");
    expect(invitation.extraChecks).toEqual([{ when: { argument: "kind", equals: "node-admin" }, check: "roleWithinEffectiveScope", argument: "nodeAdminRole" }]);
    expect(invitation.pickList).toContain("inviteUrl");
    expect(invitation.pickListOverrides).toHaveLength(1);
    expect(invitation.pickListOverrides![0]!.when).toEqual({ argument: "kind", equals: "node-admin" });
    expect(invitation.pickListOverrides![0]!.pickList).not.toContain("inviteUrl");
    expect(invitation.pickListOverrides![0]!.pickList).toEqual(invitation.pickList!.filter((field) => field !== "inviteUrl"));
  });

  it("custody_wallet_update is consequential (ticket, confirm added remotely) only when purpose is present", () => {
    const update = byName("custody_wallet_update");
    expect(update.class).toBe("write");
    expect(update.classOverrides).toEqual([{ when: { argument: "purpose", present: true }, class: "consequential" }]);
    expect(update.ticket).toBe(true);
    expect(update.remoteAddsConfirm).toBe(true);
  });
});

describe("class rules", () => {
  const rank = { read: 0, write: 1, consequential: 2, irreversible: 3 } as const;

  it("read tools only GET; everything else sends reason; annotations are honest; exactly the ticketed tools bind a state version", () => {
    for (const tool of manifest.tools) {
      const label = tool.name;
      expect(tool.annotations.readOnlyHint, label).toBe(tool.class === "read");
      expect(tool.annotations.destructiveHint, label).toBe(rank[tool.class] >= rank.consequential);
      const highest = Math.max(rank[tool.class], ...(tool.classOverrides ?? []).map((override) => rank[override.class]));
      expect(tool.ticket, label).toBe(highest >= rank.consequential);
      expect(tool.serverStateVersion !== null, `${label} state version iff ticketed`).toBe(tool.ticket);
      if (tool.class === "read") {
        expect(tool.routes.every((route) => route.method === "GET"), label).toBe(true);
        expect(tool.inputSchema.required ?? [], label).not.toContain("reason");
      } else {
        expect(tool.routes.some((route) => route.method !== "GET"), label).toBe(true);
        expect(tool.inputSchema.required, label).toContain("reason");
      }
      for (const override of tool.classOverrides ?? []) expect(rank[override.class], label).toBeGreaterThan(rank[tool.class]);
    }
  });

  it("consequential and irreversible tools have a confirm argument (or the remote adds one) and irreversible ones use their own", () => {
    for (const tool of manifest.tools.filter((candidate) => rank[candidate.class] >= rank.consequential || candidate.classOverrides)) {
      if (tool.confirmArgument === null) {
        expect(tool.remoteAddsConfirm, tool.name).toBe(true);
      } else {
        expect(Object.keys(tool.inputSchema.properties), tool.name).toContain(tool.confirmArgument);
        if (tool.class !== "write") expect(tool.inputSchema.required, tool.name).toContain(tool.confirmArgument);
      }
    }
    expect(byName("platform_genesis_continue").confirmArgument).toBe("confirmIrreversible");
  });

  it("money, recovery and genesis writes are consequential or irreversible, never plain writes", () => {
    for (const tool of manifest.tools.filter((candidate) => candidate.class !== "read" && allPermissionsOf(candidate).some((permission) => ELEVATED_MONEY.includes(permission)))) {
      expect(rank[tool.class], tool.name).toBeGreaterThanOrEqual(rank.consequential);
    }
  });

  it("pins every non-read tool's minimum class, so a quiet downgrade is a red test", () => {
    const pinned: Record<string, Tool["class"]> = {
      custody_wallet_create: "write", custody_wallet_update: "write", custody_wallet_archive: "consequential",
      custody_wallet_transfer_custodian: "consequential", invitation_create: "write", invitation_revoke: "consequential",
      money_recover: "irreversible", platform_genesis_authorize_accept: "consequential", platform_genesis_continue: "irreversible",
      platform_genesis_confirm: "irreversible", onramp_partition_set: "consequential", price_schedule_register: "consequential",
    };
    expect(manifest.tools.filter((tool) => tool.class !== "read").map((tool) => tool.name).sort()).toEqual(Object.keys(pinned).sort());
    for (const [name, minimum] of Object.entries(pinned)) expect(rank[byName(name).class], name).toBeGreaterThanOrEqual(rank[minimum]);
  });

  it("a node-admin invitation also needs admins.manage (OD-4)", () => {
    expect(byName("invitation_create").extraPermissions).toEqual([{ when: { argument: "kind", equals: "node-admin" }, permission: "admins.manage" }]);
  });
});

describe("the stdio server reads the manifest", () => {
  let harness: Harness;
  afterEach(async () => harness?.close());

  it("lists exactly the manifest's tools with its descriptions and schemas", () => {
    expect(toolList).toEqual(manifest.tools.map(({ name, description, inputSchema }) => ({ name, description, inputSchema })));
  });

  it("every non-read manifest tool is refused locally without a reason, before any node call", async () => {
    harness = await createHarness();
    for (const tool of manifest.tools.filter((candidate) => candidate.class !== "read")) {
      const result = await harness.call(tool.name, { confirm: true, confirmIrreversible: true });
      expect(result.json.error.code, tool.name).toBe("REFUSED_LOCALLY");
      expect(result.json.error.message, tool.name).toMatch(/reason/i);
    }
    expect(harness.node.requests).toHaveLength(0);
  });
});
