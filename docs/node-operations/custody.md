---
type: doc
scope: docs/node-operations
---

# Custody

## Custody mode

`CustodialAccounts__CustodyMode` is resolved by `CustodyModeResolver` (`Services/Custody/CustodyModeResolver.cs:42-53`), the one predicate every
caller shares. Absent means `Disabled`. Values: `Disabled`; `DevelopmentOnly` (Development host with `Blockchain:Mode=Simulated` only);
`Platform` or `Node` (node-held keys under `AZOA__WalletEncryptionKey`, needs >= 32 characters and a non-Simulated chain); `KmsHsm`
(recognised, never available: no adapter). As observed on 2026-12-05: `Platform`, encryption key set.

## Member wallets

`POST /api/wallet/generate` mints a platform-held wallet only for a member past the KYC gate (403 `KYC_FORBIDDEN` otherwise)
(`Controllers/WalletController.cs:130`). Exemptions: [verification-and-kyc.md](verification-and-kyc.md#exempt-mint-paths-owner-decision-pending).
Keys are encrypted wallet rows, decrypted only inside `IKeyCustodyService`, re-wrapped by key rotation
(`Services/Custody/AGENTS.md` §rotation).

## System custodial wallets (platform-held, operator-managed)

Wallets the platform itself holds, for roles such as fee payer or reserve. Design: `Services/Custody/AGENTS.md` §system-wallets.

| Action | Route | Permission | Recent login |
|---|---|---|---|
| status, list | `GET /api/operator/custody/status`, `GET .../wallets` | `custody.wallets.read` | no |
| create | `POST /api/operator/custody/wallets` | `custody.wallets.create` | yes |
| rename | `PATCH /api/operator/custody/wallets/{id}` | `custody.wallets.manage` | yes |
| archive | `POST .../wallets/{id}/archive` | `custody.wallets.manage` | yes |
| transfer custodian | `POST .../wallets/{id}/transfer-custodian` | `custody.wallets.manage` | yes |

(`Services/NodeAdmin/NodeAdminRoutePermissions.cs:194-199`.) Web console page: `/operator/custody`.

Rules that matter:

- **Two rows, one key.** The key sits on an ordinary `wallet` row (`WalletType.Platform`) so key rotation re-wraps it; metadata is in
  `system_custodial_wallet` (chain, address, label, purpose, `active|archived`, custodian). Owner id is a reserved id no user holds.
- **Custody gate first.** Create answers `CustodyModeResolver` before any audit row or key work: `409 CUSTODY_DISABLED` and nothing is generated.
- **Audit.** Each action writes an `intent` row before the change (audit outage -> 503 `AUDIT_UNAVAILABLE`, nothing changes) and `ok|failed` after;
  target `system_wallet:<id>`; no key material in detail.
- **Custodian** is an admin id or `legacy-operator`. Root never holds one. Transfer target must be an active admin whose live permissions include
  `custody.wallets.manage`. Only the current custodian, or a node-owner / the legacy operator as break-glass, may reassign.
- **Archived wallets are read-only** (key retained). Mutations CAS on `revision`.
- **No spend path.** No route signs or spends from a system wallet; spending stays on treasury and step-up paths. Deferred until the step-up
  operator-principal follow-up lands ([known-gaps.md](known-gaps.md)). Funding a wallet is done outside AZOA, to its address.
- `custody.wallets.read` is deliberately **not** in `NodeAdminPermissions.Reads`, so governance, operations and auditor do not inherit it
  (`Core/NodeAdminPermissions.cs:41-43`).

**Doc drift:** `Services/NodeAdmin/AGENTS.md:76` still says governance, operations and auditor "read the wallet list too". The code and
`Services/Custody/AGENTS.md` §system-wallets (Read grant) say they do not; the code wins.

Procedures: [runbooks/create-custody-operator.md](runbooks/create-custody-operator.md), [runbooks/create-system-wallet.md](runbooks/create-system-wallet.md).

**Verify:** `GET /api/operator/custody/status` reports custody available; the new wallet appears in the list with `active` status; the audit tail
shows an `intent` then `ok` row naming the actor and `system_wallet:<id>`.
