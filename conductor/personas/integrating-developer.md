---
type: persona
name: Integrating developer
role: developer of a relying-party product (Aevani/Glitxz-style)
product: AZOA API, SDK, tenant credentials
status: hypothesis
---

# Integrating developer

**Evidence.** [E] UX personas `qa-uxqa-keyboard`, `qa-uxqa-zoom`, `qa-uxqa-gold-member` are developers finding
wallets, settings and integration (`uxqa/passes/05-release-readiness/personas.json`). [E] Tenant API keys with fixed
scopes (`uxqa/fixtures/tenant-designer.md` step 4). [E] Child credentials live 15 minutes
(`Managers/TenantManager.cs:21`), scopes are the intersection of tenant and member grant
(`Services/Consent/AGENTS.md:50`), revoked or expired keys are refused (`Services/Consent/DelegatedChildCredentialGate.cs:41`).
[E] Browser request keys persist across reloads (`frontend/src/lib/persisted-request-key.ts`). [E] Aevani and Glitxz as
tenants are planned (`conductor/tracks/marketplace-commerce_20261128/spec.md`). [E] An OIDC sign-in provider is on
main (`Controllers/Oidc/OidcAccountControllers.cs`, `Services/Oidc/`); no relying-party client is registered and its
public issuer address is not yet resolvable. Background below is [H].

## Situation
Small team building a store, auction or community app; wants identity, approvals and money handled by
something they do not have to write, without handing their users to a platform.

## Job to be done
Call one API that does the right thing on retry, scopes what the app can do as a user, and fails loudly.

## What they know from other parts of life [H]
- Shipping: manifests, tracking numbers, "delivered" scans, a parcel sent twice because the label printer jammed.
- Restaurant POS: an order ticket number; reprinting a ticket must not cook two meals.
- Hotel key cards: a card that opens one door for one stay and then dies.
- Library loans: due dates, holds, renewals.

## Vocabulary
idempotency key, 409, retry with backoff, webhook, scope, OAuth/OIDC, TTL, sandbox, SDK, rate limit.

## Fears and distrust
- Hidden retries that double-charge; docs that disagree with behaviour.
- Lock-in, closed SDKs, "contact sales".
- Crypto plumbing leaking into their UX.

## Would share a piece that
Shows real code and a failure case, with a pattern they can copy into any stack.

## Facts that matter to them
- Apache-2.0 (`LICENSE`).
- Run admission is keyed; a step's identity is deterministic (`Services/Actions/AGENTS.md`). Not a per-step caller key.
- Preview is a GET (`Controllers/ActionController.cs:188`).
- Sign in with AZOA: the provider exists (`Services/Oidc/`); posts are GATED until a first relying-party client is registered and the issuer address is live.
- Self-registration is closed on this node by configuration; the operator provisions accounts (`Managers/UserManager.cs:434-445`, `Registration:Enabled`; Production also requires `Registration:AllowPublicSelfServiceInProduction`).
