# Dashboard layout components

## Audience

Every navigation group declares an audience. Individual items may narrow it; filtering happens before group labels and separators render. Operator-audience entries (the Admin group) show only to a ready member whose `dappRole` is `dapp:manager` (the admin APIs' role). `NEXT_PUBLIC_AZOA_OPERATOR_CONSOLE` no longer shows them, and a loading or ordinary member sees none (GL-11 NEW-1). Node operators hold their JWT in an HttpOnly cookie scoped to `/api/operator` (see `app/operator/AGENTS.md`), so the member sidebar cannot see it; they reach `/operator/*` directly. Display only: server policies stay authoritative. Server policies remain authoritative.

## Accessible navigation

The icon-only mobile sheet trigger is named “Open navigation” and the sheet is titled “Navigation.” The decorative Menu icon is hidden from the accessibility tree. The trigger provides a minimum 44-pixel target; Base UI owns expanded-state and dialog keyboard behavior. The dashboard's independently scrolling main region is keyboard-focusable and has a visible focus outline so enlarged-text users can scroll it without a pointer.

Group labels use the complete muted foreground token. Reducing that text to 60%
opacity produced 3.44:1 contrast at 11 pixels on the dark sidebar in the guarded
pass-02 diagnostic, affecting every route with the desktop sidebar. Keep visual
hierarchy through size, weight and spacing rather than fading these labels.

## Tenant-administrator entries

`audience: 'tenant-admin'` (business verification, KYC provider, payout balance) shows only when `AzoaContext.member` is ready and `isTenantAdministrator` (the profile's `ownerTenantId` is set). The same three routes carry a `layout.tsx` with `OrganizationAdminGate`, so a direct visit by anyone else shows one sentence and mounts no page, hence no tenant request. This is presentation: the server's tenant policies stay authoritative. The debug toggle lives inside the collapsed "Builder & Advanced" group, not the header.
