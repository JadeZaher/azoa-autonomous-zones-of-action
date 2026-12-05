// Route tables behind money_read and money_recover. Tests check every entry against the generated allow-list.

/** money.read GET routes by resource; `{id}` is the one placeholder. `path: null` means the resource is lookup-only. */
export const MONEY_READ_RESOURCES = {
  "fiat-events": { path: "/api/admin/fiat-events" },
  "fiat-payouts": { path: "/api/admin/fiat-payouts", withId: "/api/admin/fiat-payouts/{id}" },
  "fiat-payout-accounts": { path: null, withId: "/api/admin/fiat-payouts/accounts/{id}" },
  "fiat-reversals": { path: "/api/admin/fiat-reversals", withId: "/api/admin/fiat-reversals/{id}" },
  "fiat-reversal-accounts": { path: null, withId: "/api/admin/fiat-reversals/accounts/{id}" },
  "on-ramp-lots": { path: "/api/admin/on-ramp-lots" },
  "on-ramp-intents": { path: null, withId: "/api/admin/on-ramp-lots/intents/{id}" },
  "on-ramp-issued": { path: null, withId: "/api/admin/on-ramp-lots/accounts/{id}/issued" },
  "project-treasuries": { path: "/api/admin/project-treasuries" },
  "project-treasuries-by-tenant": { path: null, withId: "/api/admin/project-treasuries/tenant/{id}" },
  "tenant-payout-floats": { path: null, withId: "/api/admin/tenant-payout-floats/{id}" },
  "platform-token": { path: "/api/admin/platform-token" },
  "platform-token-creation": { path: null, withId: "/api/admin/platform-token/creation/{id}" },
  "platform-token-partitions": { path: "/api/admin/platform-token/partitions" },
  "checkout-capabilities": { path: "/api/operator/fiat/checkout-capabilities" },
} as const satisfies Record<string, { path: string | null; withId?: string }>;

export type MoneyResource = keyof typeof MONEY_READ_RESOURCES;

export interface RecoverAction {
  method: "POST";
  path: string;
  /** True when the node route takes no body (the reason stays in the activity log only). */
  noBody?: boolean;
  needs?: "treasury" | "expectedVersion";
}

/** Operator recovery actions; each is a money.operate (dex: recovery.operate) write the node audits. */
export const MONEY_RECOVER_ACTIONS: Record<string, RecoverAction> = {
  "fiat-event-replay": { method: "POST", path: "/api/admin/fiat-events/{id}/replay", noBody: true },
  "payout-advance": { method: "POST", path: "/api/admin/fiat-payouts/{id}/advance", noBody: true },
  "payout-return": { method: "POST", path: "/api/admin/fiat-payouts/{id}/return" },
  "payout-recover": { method: "POST", path: "/api/admin/fiat-payouts/{id}/recover" },
  "payout-park": { method: "POST", path: "/api/admin/fiat-payouts/{id}/park" },
  "payout-restart": { method: "POST", path: "/api/admin/fiat-payouts/{id}/restart", noBody: true },
  "on-ramp-resume": { method: "POST", path: "/api/admin/on-ramp-lots/intents/{id}/resume" },
  "on-ramp-refund": { method: "POST", path: "/api/admin/on-ramp-lots/intents/{id}/refund" },
  "treasury-resolve": { method: "POST", path: "/api/admin/project-treasuries/resolve", noBody: true, needs: "treasury" },
  "treasury-close": { method: "POST", path: "/api/admin/project-treasuries/close", needs: "treasury" },
  "dex-settle-review": { method: "POST", path: "/api/operator/dex/operations/{id}/settle-review", needs: "expectedVersion" },
};
