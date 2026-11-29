---
type: guideline
title: AZOA editorial rules
status: active
---

# Editorial rules

Applies to every reader-visible AZOA text: notes, workflow guides, news, landing copy, social posts.
Source review: `content-review-2026-11-29/azoa-ardanova.md` (external, owner's documents).

## Rules

**R1. Allegory is labelled allegory.** Metaphors (`conductor/personas/metaphor-bridges.md`) and scenarios open with
"Imagine…" or "Example (not a live deployment):". Never present a co-op, shop, kitchen or agency as a real tenant,
partner, pilot or deployment. Every bridge states where it breaks, in the post.

**R2. No invented evidence.** No invented customers, pilots, partners, quotes, interviews, user counts or statistics.
Personas are hypotheses; never cite them as research.

**R3. Claims match code and the live node.** Current state to respect (re-check before each publish):
- Self-registration is closed on this node by configuration; the operator provisions accounts (`Managers/UserManager.cs:434-445`, `Registration:Enabled`; Production also requires `Registration:AllowPublicSelfServiceInProduction`); refusal at `Controllers/UserController.cs:40-44`.
- Card payments and marketplace commerce are a plan (`conductor/tracks/marketplace-commerce_20261128/plan.md`, Phase 0 unchecked).
- Fiat settlement is not enabled; real-value bridge routes are off (`README.md:146`, `app/terms/page.tsx` §01).
- Four-eyes approval is deferred (`Services/NodeAdmin/AGENTS.md:384`).
- ArdaNova's economy is simulated (ArdaNova `appsettings.json` `Azoa.Mode: Simulated`). Say "the first application being built against AZOA; its economy is a simulation today".
- Fractional ownership is deferred pending counsel; AZOA is only a notary record.
- Managed-tenant delegation is a plan (`conductor/tracks/managed-tenant-delegation_20261128/spec.md`).
- Published-hash pin: `Managers/ActionManager.cs:1732` requires the hash only when `acknowledgeEconomicEffects` is true; `:1766` checks it whenever a hash is sent; `EnforceEconomicConsent` returns early for the action's owner (`:231-232`), so owner-run actions skip the economic consent check.
- Idempotency keys scope run admission; step identity is deterministic, not a per-step caller key.
Scope guarantees: "within a node, for runs admitted under a key", never bare "exactly once".

**R4. Banned words unless a cited artefact backs them:** "trustless", "decentralized", "compliant", "regulated",
"audited", "bank-grade", "secure by design". Also avoid "immutable" and "guaranteed". If backed, the artefact is
linked in the same paragraph.

**R5. No financial promise.** Nothing implying token value, price, returns, yield, investment or regulatory approval.
AZOA is not a tax or regulator authority (`conductor/product.md`).

**R6. Every technical claim cites a code file** (repo path, line where useful) in the source notes, and a public
link where the repo is public.

**R7. External standards are checked against the fetched primary document.** FedNow, Stripe, ISO 20022, GDPR, NIST:
fetch the source, save it to `.omc/research/`, quote the section, link the exact version. Known trap: FedNow rejects
a duplicate message ID and requires a status inquiry before a resend with a new ID; it does not replay the first
outcome (review A-H2).

**R8. No drafting notes in reader text.** No "TODO", "TBD", "[citation]", internal decision IDs (D44), track names, or
"per the owner" in published copy.

**R9. Calls to action only to things a reader can do today:** read the source on GitHub, self-host from
`docs/NODE-HOST.md`, read a guide, contact the operator. Not "create an account", "open the workspace", "start
accepting cards" while those are closed or planned.

**R10. Status words are consistent.** One agreed status sentence for ArdaNova and for registration, reused everywhere.

**R11. Explain the practice, not the product.** Lead with the problem anyone running shared money and identity has;
AZOA is the worked example, not the pitch.

## Pre-publish checklist

- [ ] Reader persona and bridge ID named in the brief.
- [ ] Every bridge has its "where it breaks" sentence in the body.
- [ ] Every scenario labelled as illustration (R1).
- [ ] No customer, partner, pilot, quote or number that is not sourced (R2).
- [ ] Each capability sentence checked against the R3 state list and current `origin/main`.
- [ ] Banned words search returns nothing unbacked (R4): `trustless|decentrali[sz]ed|compliant|regulated|audited|bank-grade|secure by design|immutable|guarantee`.
- [ ] No token value, return or approval implication (R5).
- [ ] Source notes list a code file for every technical claim (R6).
- [ ] External standard quoted from a saved primary document, section pinned (R7).
- [ ] No drafting notes or internal IDs (R8).
- [ ] Every CTA works today for an anonymous reader (R9).
- [ ] Gated topics: gate is met (first relying-party client registered and issuer address live / commerce Phase 0 / counsel sign-off).
- [ ] Dates: `publishedAt` is real; `modifiedAt` set on edits.
- [ ] Content tests run once at the end of the batch (`frontend/src/content/*.test.ts*`).
