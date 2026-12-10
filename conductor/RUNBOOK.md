---
type: runbook
---

# AZOA — Session Runbook

**Last updated:** 2026-10-18 (Codex continuation) · **Candidate branch:** `feat/node-admin-release` ·
**Last commit:** see `git log -1`; main/upstream remain `9c2f4580` at this checkpoint, before the scoped QA delivery. Verify Git and Railway state rather than treating historical deployment entries as current. Resume at §7; see the node-admin track's release validation for exact tested source and remaining conditions.

> **Rewritten from scratch 2026-10-17** at the owner's request. The previous 2,127-line runbook
> (Aug–Sep 2026 programs: Phases 0–4, the ArdaNova production-readiness waves, launch-readiness L0,
> decisions D1–D55) is preserved verbatim in git: `git show 0522fdf:conductor/RUNBOOK.md`.
> Standing decisions from it that still bind are summarized in §3.
>
> **Two files are named RUNBOOK.md.** This one is the *session/continuation* runbook. The root
> [`RUNBOOK.md`](../RUNBOOK.md) is the *operational* reference (dev-up/down, deploy, diagnostics).
> Don't merge them, and don't restate ops procedures here.

---

## 2.0 Current state (2026-11-27, AZOA lane integration pass) - read this first

> Supersedes the 2026-10-18 header and §2 below, which are historical (platform-stub-closeout round 4).

- **Fiat brand stamping is live (2026-11-30).** `Fiat__BrandStampingStartedAt` was set on the live API at
  `2026-11-30T12:55:37Z` (#28): fiat attempts first made at or after that instant carry the brand stamp
  (`Providers/Fiat/FiatRailProvider.cs:207-213`) and new connected accounts open under Stripe-managed risk
  (`Providers/Fiat/StripeConnectGateway.cs:149-175`, `losses.payments=stripe`). Do not move the instant
  backwards: earlier attempts are deliberately unstamped.
- **Commerce track rev 5 (2026-11-30, D58/D59).** Every current partner (Aevani, Glitxz, ArdaNova, AZOA) is
  broker mode; Aevani and Glitxz hold no Stripe key. Phase 0a-i is partitioned for parallel build in
  `tracks/marketplace-commerce_20261128/metadata.json` → `partitions` (re-verify against HEAD before fan-out). Rev 5.1 (critic review): s1 is a directory-only move, s8 owns the namespace rename; s7 waits for ArdaNova AN-1; one owner decision (Q4 / O35a, key-compromise resume rule) awaits confirmation with its default stated in the plan.

- **KYC providers stand alone (2026-11-27, branch `feat/kyc-standalone-providers-didit`, PR open, not merged).**
  AML screening is provider-neutral (`Kyc:Screening:Sources`, fail-closed `AML_SCREENING_SOURCE_UNCONFIGURED`)
  and Didit is a second complete KYC+AML provider (`/api/kyc/callback/didit`). No Didit sandbox run yet:
  `Providers/Kyc/AGENTS.md` §didit, `Services/Kyc/AGENTS.md` §screening-sources / §didit-aml.
- **Pre-deploy check (person keys).** Before enabling a second KYC vendor on a node with existing identities, run
  `SELECT provider, count() AS bindings FROM kyc_identity WHERE person_key_version = 1 GROUP BY provider;`
  (read-only). Recipe-1 bindings are matched through the legacy-key lookup; remove that lookup once the count is
  zero for `person_key_version = 1 AND recipe_two_person_key = NONE` (re-verified records learn their recipe-2 key) or each counted provider is confirmed to send alpha-2 (`Services/Kyc/AGENTS.md` §person-key-country).
- **KYC deploy procedure (PR #16), in this order:**
  1. Pause AML operator decisions (the review desk) for the rollout window.
  2. Deploy azoa-schema (applies migration 20261127_120000).
  3. Deploy azoa-api and wait for `/health` Healthy, including the `kyc-schema` check.
  4. After the old API has fully drained, run `Persistence/SurrealDb/Maintenance/resequence_kyc_screening_result.surql`
     (`surreal sql --endpoint <url> --user <owner> --pass <pass> --ns azoa --db azoa < ...`; idempotent, re-run any time).
  5. Run the precedence pre-check query below and review the listed lineages in the AML review desk.
  6. Resume operator decisions.

  If the API is deployed before the schema, nothing breaks: the new pod stays not-ready (`kyc-schema` Unhealthy), receives
  no traffic, and the previous pod keeps serving until step 2 completes. Rows the old pod writes after step 2 read
  MANUAL_REVIEW until healed (by the next AML write of that person or by step 4); a healed row older than the lineage head
  is marked `healed_out_of_order` and its clear never counts (Services/Kyc/AGENTS.md §deploy-order).
- **KYC open follow-ups (PR #16).** Real-SurrealDB test of two writers racing for one sequence beyond the 8-writer case;
  a forced failed/rolled-back sequence assignment test; readiness check exercised under the EDITOR runtime user (INFO FOR
  TABLE permission); raising the Didit webhook rate limit (`RateLimiting:KycCallback`); upstream erasure and monitor
  stop at the vendors; a Didit monitoring reconciliation poll.
- **Pre-deploy check (AML precedence).** Lineages whose effective AML decision can change under the new stream rule
  are exactly those with an operator verdict followed by a later non-operator row. Upper-bound count (read-only):
  `SELECT count() FROM (SELECT lineage_key FROM kyc_screening_result WHERE policy_version != "azoa-manual-review-v1" AND lineage_key IN (SELECT VALUE lineage_key FROM kyc_screening_result WHERE policy_version = "azoa-manual-review-v1") GROUP BY lineage_key) GROUP ALL;`
  The exact flip (clear -> MANUAL_REVIEW) needs per-lineage ordering and is not one query; review the listed lineages
  in the AML review desk after deploy (they appear there if they flipped).
- **Known behaviours (KYC).** A document stays bound to its first user after revocation; AML monitors of a revoked
  lineage keep running at the vendor; all Didit webhooks share one `kyc-callback` partition (60/min per remote IP)
  and Didit does not retry a 429, so raise `RateLimiting:KycCallback:PermitLimit` if bursts are expected (owner decision).
- **Open item: KYC erasure does not reach vendors.** `KycIdentityErasureService` tombstones local PII only;
  it has no provider hook. Data still held at vendors after an AZOA erasure: Identomat (session result,
  registered AML monitor query = name + DOB), Didit (KYC session with document images and biometrics; saved
  standalone AML screenings with name, DOB, document number). Didit `DELETE /v3/session/{id}/delete/` exists
  (`DiditKycProviderService.DeleteProviderSessionAsync`) but is wired only for late-session cleanup.

- **Branches.** All 22 remote branches except `codex/c7-storage-maintenance-image-20261102` are
  already in `main` (ancestors) or squash-merged (PRs #1-#15 all MERGED). That one branch is a
  one-shot, branch-pinned image-publication workflow that would replace `conformance-release.yml`;
  it is deliberately NOT merged. No branch is deleted; delete-candidates are listed in the integration report.
- **main** = origin/main `4627503e` plus the local fixes below (unpushed; the reviewer and orchestrator push).
- **Fixed in this pass.** (1) Ride-along access-link signature now binds `res` and `returnUrl`
  (`Services/Auth/AccessLinkMintingService.cs` `ComputeSignature`), closing a stateless-verify swap of the
  target resource or return URL; links minted before this commit no longer verify (<= 7-day TTL, pre-launch).
  (2) The three conditional-UPDATE CAS sites in `Services/Commercial/CommercialPrimitivesService.cs`
  (invoice pay, invoice void, payment-request pay) now retry on SurrealDB write conflicts so the loser gets
  409 Conflict instead of a 500. (3) `.agentgraph/` is git-ignored.
- **Open, owner-only.** See `OPERATOR-TASKS.md` (Cloudflare DNS for `api.azoa`, Identomat dashboard
  workflows and callback drill, SurrealDB 8020 governance gate, Stripe live drill, custody/chain cutover,
  Railway Wait-for-CI). Also: contract drift with ArdaNova (see report), allocation contract section 6 is
  stale versus D47, and the publish-approval policy toggle is in-memory (resets to config on restart).
- **Open decision (needs owner).** Access-link `returnUrl` is format-validated only (`AccessLinkMintingService.TryValidateOptionalReturnUrl`), so any logged-in user can mint a signed redirect to any site. The frontend origin (`/documents`) can differ from `HostedBaseUrl` (node origin), so no existing setting fits; decide an allow-list (cf. `Fiat:Checkout:AllowedReturnOrigins`) before launch.
- **Verification honesty.** The SurrealDB-backed CAS paths were reviewed, not executed: no SurrealDB was
  available locally (port 8020 gate in `OPERATOR-TASKS.md` section 3).

---

## 1. Goal

**Active program: `platform-stub-closeout`** ([track](tracks/platform-stub-closeout_20261015/plan.md)).
Owner's words (2026-10-15): *"Close out all existing stubs on the platform, making sure especially the
KYC/KYB is set up. Identomat first for sure. But also Stripe, with absolutely no stubs or deferrals
unless absolutely needed, tracked in a deferred.md in the conductor track."* Plus: consolidate all
branches into `main`; *"push back on deferrals unless impossible."*

**Method (owner-set):** a four-round loop. Each round = two parallel independent assessments
(adversarial + optimism/sycophancy) → reconciled plan → adversarial plan review + fix → parallel
implementation waves → independent review and fix passes (≤2 cycles per lane).

**Constraints that bind:**
- **One integrated build/test/lint/typecheck/schema sweep at the very end**, after round 4. Collect
  fixes through the rounds; no build→fix loops. Static review ≠ executed verification — say which.
- `deferred.md` holds only genuine external blockers with evidence, owner, unblock and closure check.
  Implementation size is never a deferral; next-round work is "carry-forward", not deferral.
- Identomat workflows don't exist yet (owner-authorized mocking; config IDs never fabricated).
  Stripe stays in dev/test mode.
- `git push`, tags, NuGet/npm publishes and Railway deploys are the **owner's** steps unless granted.
- The program ends with a merge-to-main sweep (`--no-ff` of the feature branch, sweep on main, push
  when green and the owner says so).

**Other tracks:** `launch-readiness` (L0 closed 2026-09-09, L1–L7 not started — paused while this
program runs) and `terminology-neutralization-cutover` (consumer cutover) remain in
[tracks.md](tracks.md); neither is being worked now.

---

## 2. State

**Round 4 executed 2026-10-17: all 7 lanes + D-8 + the W3 fix batch are merged into
`feat/platform-stub-closeout`; the whole solution compiles (0 errors, warnings ≤ 25). The integrated test
sweep has NOT run — most new tests are *Authored* only.** Owner decision (2026-10-17): push `main` for
**live QA on Railway** (owner turns off Railway "Wait for CI"; Railway SurrealDB volume reset per D-9) and
defer further loops until after QA → [`round4-post-qa-deferrals.md`](tracks/platform-stub-closeout_20261015/round4-post-qa-deferrals.md).

- **History:** Codex (VS Code, rollout `01a13fa5`, `~/.codex/sessions/2026/10/15/`) ran rounds 1–3 on
  2026-10-15 and stopped mid-round-3 at 23:04Z. Claude Code checkpointed it as `3d08ace`, finished
  round 3 with lanes N/A/B/C/V, and committed the join as `baf1224`. Session `oasis-sleek-38` merged
  that with its retired-vocabulary sweep as `0522fdf`; this branch fast-forwarded to it.
- **Compile:** a real build of `0522fdf` (by `oasis-sleek-38`, in its own worktree) gives **247 unique
  first-wave errors**, the same set as `baf1224` alone. List with root causes:
  `.omc/research/round3-join-compile-errors-2026-10-16.txt` and
  [round3-join-ledger.md](tracks/platform-stub-closeout_20261015/round3-join-ledger.md) §Post-join state.
  Test projects never compiled.
- **SurrealForge (owner's library, `C:\Users\atooz\Programming\Projects\surrealforge`):** **1.3.0 is
  on nuget.org** (published 2026-10-17 09:29 MDT by the CI-gated publish workflow, run `39045148834`;
  all seven packages + symbols; restorable from 09:34). Code final at `b5a7d52`, `main` = `586e316`.
  Final review verdict PUBLISH (integration 47/47 on 3.2.4/3.1.4 × memory/RocksDB, 1202 unit).
- **CONFIRMED + FIXED (in SurrealForge, 2026-10-17): raw-transaction error attribution.** Measured on
  3.1.4 and 3.2.4: an aborted `BEGIN; …; COMMIT;` fails every slot ([1] "not executed due to a failed
  transaction", [2] culprit, [3] "…cancelled transaction", [4] "Cannot COMMIT: …"; a write conflict's
  "can be retried" appears only in [4]). `EnsureAllOk` used to throw slot [1], so **every AZOA conflict
  catch on a raw transaction (THROW markers, `IsUniqueViolation`) and every `RetryOnConflictAsync` was
  dead.** 1.3.0 throws the first non-collateral slot (`SurrealResponse.cs:107`, `FindBlamedSlot` `:125`).
  AZOA needs no edits — only the 1.3.0 bump.
- **Round 4 plan is FINAL** — [`round4-plan.md`](tracks/platform-stub-closeout_20261015/round4-plan.md)
  (R3, `c854f2c`): seven worktree lanes (L1 core/platform W0→W1→W2, L2 identity, L3 money incl. D-8
  tenant-funded payouts, L4 security, L5 chains, L6 verification, L7 frontend/SDK), self-merge in a fixed
  order guarded by `scripts/round4/merge-check.mjs`, per-lane + cross-cutting review → one fix batch →
  the sweep. Estimate 35–45 agent runs (~10 short re-checks), ~60–120M tokens, 5–7 days. Inputs, all
  recorded in the ledger §Round-4 inputs: both assessments, two controller audits, two liveness sweeps
  (the identity/consent one recovered from its transcript → `round4-input-liveness-identity.md`).
  **Executed** — merges #1–#9 + #5b (D-8); W3 review ledger `round4-review-ledger.md` (7 reviews, 1 FAIL
  remediated, all HIGH re-checked); fix batch merged `afaa46dc`…`75b23986`; final fix round (core2 / gates2 /
  money2 / frontend2) merging before the push. Execution notes in §8.
- *Historical — how the round-4 inputs arrived:*
  - adversarial assessment → `tracks/platform-stub-closeout_20261015/round4-assessment-adversarial.md` —
    **DONE 2026-10-17.** Bottom line: no KYC, KYB or Stripe journey works end to end even in principle,
    and the causes are internal defects. New: C2 the generated schema predates rounds 1–3 (61 tables, ~120
    fields missing; **missing UNIQUE indexes fail open**, so schema regen must precede any runtime work);
    C6 SurrealForge typed filters lowercase enum values (`ExpressionTranslator.cs` `NormaliseValue`), so
    the KYC active-submission guard fails open and operator queues are empty, and captured-null filters
    bind NULL not NONE (both queued into SurrealForge 1.3.0); C3 first-party KYC begin has no route; C7
    fungible creation isn't registered in DI (dev API should fail to boot); H1/H2 no Identomat refresh
    path, KYB gates nothing; H4/H5/H6/H10 exchange/DEX undeclared, child credentials 503, governance
    gates lifted without a verdict, webhook delivery disabled. Proposes WP0 (compile + DI) → WP1 (schema
    + stale index) → WP2–WP12 in parallel → sweep. **Coverage gap:** its fail-closed SurrealQL sweep
    (binding names, strict validator, array captures, positional offsets, 3.x syntax) never reported,
    so round 4 must re-run it.
  - reconciled `round4-plan.md` — drafted; adversarial critic **REJECT with 9 targeted changes**
    (liveness CRITICALs uncovered; `Program.cs` DI order can silently bypass `RiskHoldValueGate`;
    post-podman prerequisites; W1-vs-W0 race; SurrealQL re-sweep to W1; security-review gaps; unowned
    files). Owner decisions taken (§3 Round 4). Plan being revised around the compact executor-lane
    model; then a short critic re-review.
  - optimism-challenge assessment → `.../round4-assessment-optimism.md` — **DONE 2026-10-17.** Headlines:
    "KYC/KYB set up", "Stripe complete", "exactly-once" and "lanes A/C closed" are not yet true (KYC
    stores and WTT quotes don't compile; `OffRampService.cs:452` uses an undeclared `requestedQuantity`;
    Jupiter fee-cap has 9 unassigned locals; Tinyman parser reads a nonexistent SDK property).
    Probe-backed: Ganache 7.9.2 rejects EIP-1898 (switch fixtures to Hardhat); `surrealforge up` won't
    drop the stale index without `--allow-destructive`. It challenges IDENTOMAT-RECOVERY as a deferral
    (retry plus `/delete/` of late arrivals works without the vendor). Ten carry-forwards are unrecorded
    deferrals. Proposed sequencing: one fix batch → compile-until-clean (6–8 builds) → one full sweep →
    ≤3–4 targeted fix batches; ~9–12 waves total.
  - SurrealForge 1.3.0 re-review of `3aacd25..2067ae4`: **PUBLISH AFTER FIXES** — anchor both
    classifiers (strip the client prefix; require the vendor shape at the start, since user data echoed in
    errors can steer substring matches); capture parallel same-id / UNIQUE races; fix the pre-existing
    buffered-flush collateral blame (buffered transactions never reached `IsRetryableConflict`); scope
    the CHANGELOG claims. Fix pass running; then a final re-review → owner publishes.

### Review ledger

| Phase | Checkpoint | Findings | Verdict |
|---|---|---|---|
| Rounds 1–2 (Codex, 2026-10-15) | per-package cross-lane source reviews | see `round1-closeout.md`, `round2-closeout.md` | static-accepted; runtime pending |
| R3 lane N — NFT lifecycle | opus correctness + security, 1 cycle + LOWs | 2 HIGH stalls, cross-tenant MEDIUM, conflict-retry MEDIUM → fixed | **PASS** |
| R3 lane A — WTT bridge | opus correctness + security, 2 cycles | cancel-after-confirmed HIGH, tenant recipient/relayer-fee HIGH (owner decision), envelope wedge, 5-min heuristic, Platform-type spoof → fixed | **PASS-with-deferred** (LOWs) |
| R3 lane B — Hold/exchange/fiat reversal | opus correctness + security, 2 cycles | array-capture HIGH, reversal over-recovery HIGH ×2, custody-tenant MEDIUM, rounding, contention, watermark → fixed | **PASS-with-deferred** — 2 clawback crash-path MEDIUMs are MUST-FIX before real cards |
| R3 lane C — DEX/Ethereum | opus correctness + security, 2 cycles | executed-swap-as-absent HIGH, cleanup lane-pin HIGH, nonce holes, resolver never Fails, RPC-key leak → fixed; nonce reuse verified safe | **PASS-with-deferred** (LOWs + deploy-blocking index) |
| R3 lane V — verification harness | opus review, 1 cycle + LOWs | fakes encoded our assumption (D4 unsound), non-hermetic E2E, CI build broken → fixed | **PASS** |
| R3 orchestrator fixes | lane reviewers verified | signing-fence binding names; validator FOR/closure workarounds; `AssignRecord` for array captures (14 sites); compile cascade | **PASS** (verified by reviewers) |
| SurrealForge 1.2.1→1.3.0 | opus pre-publish review + 2 re-reviews | regex-literal regression, breaking `ToString()`, unanchored classifiers, buffered-flush blame → fixed | **PUBLISH** final `b5a7d52`; **published** 2026-10-17 |
| R3 join | `round3-closeout.md` | — | **CLOSED 2026-10-16** (`baf1224`) |
| Round 4 assessments | adversarial + optimism + 2 controller audits + 2 liveness sweeps | ledger §Round-4 inputs | **DONE** |
| Round 4 plan | opus critic: R1 REJECT (9 changes) → R2 ACCEPT-WITH-CHANGES → R3 final | `round4-plan.md` §Revision history | **FINAL** (`c854f2c`) |
| Round 4 execution | — | — | **W0 launching** |
| `credential-third-party-issuance` Phase 4 | `feat/harden-credential-issuance-phase4` (from `3ddda497`) | Adversarial review (`6b52d676` + re-review `3aac8f35` PASS); security review (`53a5fbaf` REJECTED 4 blocking findings -> fixed `TryAssignDappRoleAsync` watermark + live role gate, `WalletAsync` proven wallets, atomic `SurrealNftStore` mutations, terminal workflow refusals -> re-review `128e1f9c` PASS); SurrealDB `v3.1.4` `62/62`, unit/gates `129/129` | **PASS** (`CredentialRevoke` lifted) |

Full evidence for every row, with file:line, is in the [join ledger](tracks/platform-stub-closeout_20261015/round3-join-ledger.md).

---

## 3. Decisions

**This program (2026-10-16 / 10-17):**
- **Continue the four-round loop as planned**; checkpoint the Codex tree first (`3d08ace`) rather than
  converging early — owner's call.
- **Four test layers added** (lane V): backend HTTP flows, MSW feature slices with the real SDK client,
  Vitest browser mode, hermetic Playwright E2E (`azoa-e2e` compose project, ports 3200/5200).
- **SDK client-side `DexAdapter`/`JupiterAdapter`/`TinymanAdapter`: retire only** (round 4). SDK swaps
  go through the backend durable lifecycle; update `AGENTS.md:86` parity wording.
- **WTT under a tenant credential delivers only to the user's own custodial wallets; relayer fee must
  be `"0"`.** "Own" = proven custody (`IKeyCustodyService.CanSignAsync`); client wallet creation is
  always `External`. Signature-verified External wallets are a round-4 follow-up.
- **SurrealForge gaps are fixed in SurrealForge**, not worked around in AZOA. Owner grant 2026-10-17:
  *"feel free to send patches into surrealforge — we have the repo locally and own it."* Push/tag/publish
  stay with the owner.
- **`IsUniqueViolation` becomes public; the release ships as 1.3.0** (new public API → minor).
- **Runbook rewritten lean** (this file); old one in git.

**Round 4 (2026-10-17):**
- **SurrealForge 1.3.0 published final** (final code `b5a7d52`; integration 47/47 on
  3.2.4/3.1.4 × memory/RocksDB, 1202 unit). No local-pack/rc machinery. **Release flow changed
  2026-10-17 (owner-approved):** SurrealForge's `publish.yml` now runs via `workflow_run` after `CI`
  succeeds on a push to `main`, packs the exact CI-tested `head_sha`, and `--skip-duplicate` skips
  pushes that don't bump the version; the GitHub-Release trigger was removed (commit `203b76c`). The
  owner authorized pushing; `main` = `586e316` (1.3.0 merge), CI → publish in progress. A sweep-found
  library bug becomes a 1.3.1: bump `Directory.Build.props`, merge to `main`, push.
- **Compile-only builds per lane are allowed** (`dotnet build` / `tsc` / SDK build). Tests, lint gates,
  schema goldens and E2E still run once in the integrated sweep.
- **`AwaitingSignature` gets a submit-signed route** (exact-byte verification against the saved plan →
  broadcast → reconcile to terminal; idempotency key leaves `InProgress`).
- **Execution model:** ~5–7 large executor lanes, each in its own git worktree with full permissions,
  doing implementation + compile-check + its own self-review/fix loop, and merging its own branch into
  `feat/platform-stub-closeout` (ordered merges; rebase + compile clean before merging; `--no-ff`;
  never push or force). Then **one comprehensive independent review** (correctness + transaction scope,
  security, test quality) → one fix batch → the integrated sweep. Replaces per-lane reviewers.
- **Delegated child credentials:** build the missing pieces; enable in test configs; turn production on
  only after the route-authorization gate and tenant-branch flows pass the sweep.
- **KYB gates:** custodial accounts, tenant-on-behalf value scopes (at `ITenantConsentGate`), and
  payout price schedules.
- **Exchange/DEX activation:** declare the modules now; production on per chain only after that chain's
  local protocol fixture passes; anything still off at the end → `deferred.md` entry.
- **Tenant-priced payouts are tenant-funded** (owner chose this over the min-price default): a tenant
  price schedule is allowed, but a payout at a tenant price is funded from the tenant's own balance, not
  the node's. Needs a tenant-funded payout source and a balance-coverage check before any send.
- **D-8 owner decisions (2026-10-17):** float credited net of Stripe fees; tenant-funded collects go to a
  tenant-attributed reserve partition; cross-scope arbitrage capped via `on_ramp_lot.pricing_scope_key`. D-8 critic verdict
  ACCEPT-WITH-CHANGES, all 7 changes built (merged `9f484c6b`).
- **Schema generation reset (2026-10-17):** fresh DB instead of baselines + forward migrations. **Owner step before the next
  Railway deploy: reset the SurrealDB volume** (drops what is there today; pre-launch, no customer data).
- **Merged to `main` + pushed once mid-round (owner, 2026-10-17):** `main` = `e0deb11` (W0). First CI run red as expected;
  Railway waits for green CI, so production stayed on `c6c55dd`. Next push only after the sweep.
- Defaults taken (not asked): Identomat recovery closed via retry + `/delete/`; Veriff → `deferred.md`
  unless test credentials arrive; Eth/Sol custody parity stays design-only (accepted-with-changes
  amendment) with an owner line in `deferred.md`; minimal first-party UI (verify identity, add funds,
  cash out); the live Identomat drill needs the owner to create the two configs (raised when L2 reaches it).

**Standing decisions from the prior runbook that still bind** (full text: `git show 0522fdf:conductor/RUNBOOK.md`):
- **D8** — Identomat callback is an untrusted trigger; `/result/` is the only authority.
- **D23/D24/D25** — person-key uniqueness per tenant by default; AML screening ships with KYC; `KycIdentity` has retention + erasure.
- **D43/D45** — AZOA owns the Stripe rail (fiat is first-class, no sidecar). **D44** — token-native, chain-first; fiat is only on/off-ramp. *D45's "on/off-ramp only, not project checkout" scope is superseded by D56; D56's tenant-owned Stripe accounts by D57.*
- **D56 (2026-11-28, owner) — supersedes D45.** AZOA runs marketplace commerce for its tenant products,
  checkout included (Aevani goods store; Glitxz auctions, memberships, print-on-demand). Each tenant keeps
  its own Stripe account as merchant of record; AZOA acts on it with tenant-scoped restricted keys and
  tenant-scoped webhook endpoints. This is a second, separate **goods rail** (`Services/Commerce/**`,
  `/api/commerce/*`): it never mints, redeems or moves platform units, so the unit rail's real-value gates
  (Blockchain mode, D27/D36 custody) neither block it nor can be bypassed through it; goods have their own
  launch gates GC1-GC5. Tenants are provisioned dynamically (self-serve after KYB), with no per-tenant
  deploy or env variable. D43 and D44 still bind. Track:
  [marketplace-commerce_20261128](tracks/marketplace-commerce_20261128/spec.md).
  *Considered and not chosen:* a narrower option where AZOA provides per-tenant Stripe credentials, the
  webhook inbox, identity/KYB/AML and step-up as services while Aevani and Glitxz keep their own ledgers
  (about 30 days, less migration risk). It was set aside because it leaves two ledgers to maintain and gives
  new OverseasGenAI tenants nothing until a full commerce rail exists; O1 chose the single AZOA ledger.
- **D57 (2026-11-28, owner) — supersedes D56's "each tenant keeps its own Stripe account" (O2) for
  first-party products.** Escherbridge, LLC's Stripe account is the one broker platform account: it is
  merchant of record for Aevani and Glitxz, takes their card payments and pays their sellers, artists and
  affiliates as connected accounts under it. Products are ledger tenants with enforced sub-balances on one
  commingled Stripe balance, plus a node reserve and a node treasury check. The unit rail shares the account
  but keeps its own restricted key, webhook endpoint and inbox; each rail acts only on objects it created.
  Outside ventures deployed by OverseasGenAI bring their own Stripe account and stay their own merchant of
  record — a later follow-on track (`commerce-byo-stripe-account`), trigger: the first outside venture ready
  to take payments. Escherbridge payouts are manual (owner switches the live schedule in the Dashboard; a
  launch gate). A seller's debt may be set off across sub-products only through that seller's own earnings,
  behind a broker switch that stays off until every seller agreement carries the clause. Sub-products are
  holons of one registered type under a broker holon, managed by one command service; money facts stay
  ledger tables. Rest of D56 still binds. Track:
  [marketplace-commerce_20261128](tracks/marketplace-commerce_20261128/spec.md) revision 3.
  *The "later follow-on track" clause is superseded by D58.*
- **D58 (2026-11-29, owner O27) — supersedes D57's deferral of own accounts.** Two credential modes per
  partner (sub-product) per environment, both in the commerce track: **broker** (AZOA acts on the
  partner's behalf on the Escherbridge account; Escherbridge is merchant of record; node sub-balance) or
  **own-keys** (the partner's own restricted keys and webhook secrets; the partner is merchant of record).
  The mode lives on the durable `commerce_credential_binding` row and every Stripe call resolves through
  one seam (`ICommerceCredentialResolver`), never ambient config. Switching is drain-first with a pinned
  tail. Rest of D57 stands. Spec revision 4, §8.0-§8.9.
- **D59 (2026-11-30, owner O31-O38) — who uses which mode, and what the AZOA route must carry.**
  (1) A separate legal entity **must** bring its own keys for now; Aevani, Glitxz, ArdaNova and AZOA itself
  are not separate entities, so all are **broker**. (2) Aevani and Glitxz reach Stripe **only through
  AZOA** — no Stripe key on either product; the removed direct code (Glitxz `1df7d4e6`, Aevani
  `394b8db1`) is the behavioural reference: Glitxz's payout state machine and Aevani's connected-account
  readiness rule. (3) ArdaNova is a broker partner from Phase 0a-i. (4) Own-keys partners are invoiced for
  metered usage; no per-payment cut; own-keys does not require a Connect platform. (5) A refund in
  `awaiting_credentials` resumes when valid keys are registered again on that binding. (6) Stripe carries
  connected-account losses (`losses.payments=stripe`, `requirement_collection=stripe`, Express dashboard); a
  transfer reversal can be refused on an empty seller balance, so refund-after-payout can leave the
  platform balance covering the gap. (7) Partner-brought sellers get payout accounts as **commerce payees**
  (goods rail), never by re-keying the unit rail's per-person payout account; its F-H8 403 stays.
  (8) `Fiat__BrandStampingStartedAt` set on the live API at **2026-11-30T12:55:37Z**: brand stamping and
  the Stripe-managed-risk account shape are on from that instant. Spec revision 5, §2a.
- **D46** — KYC is uniform: full document KYC plus a provisioned custodial wallet.
- **D13/D15** — amounts carry currency (no `ulong`); USD only for now.
- **D22** — the bridge is generic over capability and protocol.
- **D27/D36** — production custody before real fiat value; custody seam provider-agnostic, KMS vendor deferred.
- **D28/D35/D51** — terminology neutralization; `ActionGraphBundle`, `ActionDefinition`, `User`. Enforced now by `tests/AZOA.WebAPI.Tests/Architecture/RetiredVocabularyGuardTests.cs` (no quest/avatar/STAR/ODK/game words in shipped source).
- **No `git push` from a workflow** — record READY TO PUSH; the push is an explicit owner step.

---

## 4. Assumptions

Highest reversal cost first. The top line is the likeliest to be wrong.

1. **Static-review approvals hold at runtime** · default: treated as unverified until the sweep · to
   reverse: the sweep will show it; budget several fix waves (four fail-closed classes were found by
   reading alone, and the sweep will surface layered errors).
2. **Identomat standard mode has no child session; the parent id is the session token** (D4
   downgraded; fakes default to standard mode) · to reverse: if the owner's real workflows enable
   additional-information mode, adapt the adapter + fakes; confirm when workflows exist.
3. **The WTT "custodial only" reading of "user's own wallets"** · to reverse: add a persisted
   signature-proof flag for External wallets and accept those (a planned follow-up anyway).
4. **SurrealForge 1.3.0 behavior changes are acceptable for other consumers** (`IsUniqueViolation`
   tightened; strict check one-way) · to reverse: a 1.3.1 patch.

---

## 5. Environment & gotchas

- **Repo/branch:** `feat/platform-stub-closeout` (local only, unpushed). `main` = `bb512cf`, 60 ahead of `upstream/main`.
  Single remote: `upstream` (`github.com/JadeZaher/azoa-autonomous-zones-of-action`).
- **Round-4 worktrees** (created by the lanes; `git worktree list`): `..\oasis-sleek-r4-<lane>` on
  `r4/<lane>`; W0 helpers on `r4/core-chains` and `r4/core-fiat`. The main checkout must stay clean —
  lanes merge into it. Worktrees are removed after the W3 review.
- **Parallel session `oasis-sleek-38`** works in worktree `C:\Users\atooz\Programming\Projects\oasis-sleek-vocab`
  on `chore/retired-vocabulary-sweep`. Protocol: it merges our checkpoints only at quiet points (we
  send a hash), re-applies its rename as a logged pass, returns a merged hash; we fast-forward. It
  never writes to this checkout. `round3-join-ledger.md` lines quoting the retired word list are pinned
  as history in its `sweep.py`.
- **⚠ INCIDENT 2026-10-17 07:43:34 MDT — the podman WSL machine is gone.** The WSL distribution
  `podman-machine-default` was unregistered (`wsl -l` shows no distributions; the `wsldist` folder is
  empty; no Lxss registry entries). Every container and volume inside it was lost, including
  `azoa-dev-surrealdb` and its data and `logseq-ai-hub`. **Cause (found 2026-10-17):** a separate
  Claude Code disk-cleanup session in `C:\Users\atooz` (session `f315249a…`) ran
  `wsl --shutdown` + `wsl --unregister Ubuntu` + `wsl --unregister podman-machine-default` at 13:43Z,
  after the owner selected "Nuke everything now" (334 GB reclaimed). Its preview listed the Ubuntu
  home contents but not the podman containers' data. The SurrealForge agent's throwaway test
  containers were running and were killed mid-run. The base image and cache survive, so the machine
  can be recreated empty. **Recovered 2026-10-17 08:53 (owner decision): `podman-machine-default`
  recreated empty** — podman 5.7.1, 6 CPU / 2 GiB / 100 GiB, **rootless** (`podman machine set
  --rootful` if needed; SurrealDB RocksDB containers use `--user 0:0`), Docker-API pipe proxy not
  available (podman CLI is fine). `azoa-dev-surrealdb` does not exist until `.\dev-up.ps1 -ResetDb`
  rebuilds it (pre-launch, reseedable); `logseq-ai-hub` needs its own redeploy by the owner.
- **Containers (podman, before the incident):** `azoa-dev-surrealdb` (SurrealDB **3.1.4**, host :8020,
  the shared dev DB); `logseq-ai-hub` owned :3000 (another app). E2E runs as compose
  project `azoa-e2e` (own volume; ports 3200/5200). SurrealForge tests use throwaway containers
  (`surrealforge-test-121` :8031 / 3.1.4 :8032) — reap after use.
- **Credentials:** values live in the ignored root `.env` under `IDENTOMAT_API_KEY`,
  `STRIPE_SECRET_API_KEY_DEV`, `STRIPE_PUBLISHABLE_API_KEY_DEV` (+ `_LIVE` — do not use),
  `Fiat__Test__WebhookSecret`, `Kyc__Identomat__CallbackApiKey`. Never print them; scan commits for
  them (a node one-liner compared every `.env` value against staged files at each checkpoint — keep
  doing that).
- **Sweep prerequisites, in order:** `round4-plan.md` §8 (P-1 compose provider under rootless podman →
  P0 1.3.0 restore → P1 schema regen → P2 upgrade rehearsal → P3 `dev-up -ResetDb` → P4 SDK build →
  P5 local chains, Stripe CLI, Identomat configs). The frontend imports the *built* `azoa-sdk`, so
  `npm run build` the SDK before any frontend typecheck.
- **Railway upgrade risk (was "DEPLOY-BLOCKING"; downgraded by the round-4 plan §1):** no `.surql` on
  `main` defines `ethereum_preparation`, so the stale `ethereum_preparation_nonce` index can't exist
  there; W1 ships a defensive `REMOVE INDEX IF EXISTS` anyway (`surrealforge up` never drops indexes
  without `--allow-destructive`). The real risk is new non-optional fields and UNIQUE indexes against
  old rows — W1's old-row rule and sweep P2 (upgrade rehearsal) cover it.
- **Root `AZOA.WebAPI.csproj` compiles every `**/*.cs` in the repo**, including under `frontend/` —
  lane V's .NET egress probe is a `.csx` file for that reason.
- **Codex trace tools:** `.omc/research/claude-resume/codex-tail.mjs <rollout.jsonl> N` prints the last
  N progress messages of a Codex rollout; `codex-files.txt` has per-lane edit history. ChatGPT `cx_`
  share links 403 to WebFetch — read `~/.codex/sessions` instead.
- **Bash heredocs on this machine mangle backslashes** — write scripts with the Write tool.

---

## 6. Key files

- `conductor/tracks/platform-stub-closeout_20261015/round3-join-ledger.md` — **the** evidence file:
  every finding (file:line), owner decision, round-4 carry-forward, product defects D1–D9, sweep order.
- `.../round3-closeout.md` — one-page round-3 summary and round-4 seed.
- `.../round3-transaction-scope-review.md` — SurrealDB concurrency model + reviewer checklist (use it in every review).
- `.../round3-claude-resume.md` — lane protocol, shared-file rules, lane V ownership.
- `.../plan.md`, `.../deferred.md` — loop rules and the two genuine deferrals.
- `.omc/research/round3-join-compile-errors-2026-10-16.txt` — 247 compile errors.
- `Core/Surreal/AGENTS.md` — signing-fence binding rule; `AssignRecord` vs `Assign` (§generated-statement-scope).
- `Helpers/AGENTS.md` §Identity evidence serialization — why `KycEvidenceFence` must stay one statement.

---

## 7. Continuation plan

### RESUME HERE (2026-10-18 - node-admin release and tenant AI QA)

The Claude handoff's partial `feat/node-admin-fix` at649d501c is preserved in its
original worktree. Its finished/reviewed batch and the tenant economic workflow
AI track are integrated on `feat/node-admin-release`, with the latest tested
source checkpoint `aff895da`. Verify actual `git status`, `git worktree list` and
`upstream/main` before acting; the remote is **upstream**. This checkpoint records
no main push or Railway write yet.

The owner-authorized delivery is a scoped QA update: final evidence/secret/merge
checks, isolated `--no-ff` merge into main, identical-tree proof, push upstream,
then verify API/schema/frontend deployments at the exact pushed revision. Review
[combined validation](tracks/node-admin-rbac-cli_20261018/release-validation.md)
and the independent coordinator evidence before each delivery. Local focus/reflow
proof passes, but formal UX research remains open and the recorded failure
studies remain unchanged. AI production configuration is default-disabled and
unconfigured; never put the Pi provider key into source, browser state or logs.

After deployment, confirm migrations/health and expected503 NODE_ADMIN_UNAVAILABLE
at the root challenge before owner public-key/audience configuration. The owner
alone performs the prepared [live drill](tracks/node-admin-rbac-cli_20261018/owner-live-drill.md)
in their own terminal. The agent never generates or reads that owner's private
key. The92-failure broad integration snapshot, Stripe hermetic settlement gap,
vendor readiness, development dependency findings, CI gate, human validation and
two qualifying UX studies remain separate full-release conditions. Do not report
scoped QA delivery as production launch approval. The detailed
[settlement follow-up](tracks/node-admin-rbac-cli_20261018/hermetic-stripe-settlement-followup.md)
remains open.

### ▶ RESUME HERE (2026-10-17 evening — live QA on Railway; loops deferred until after QA)

1. **Verify state.** `git status`, `git log -5 --oneline` on `feat/platform-stub-closeout` and `main`;
   `git worktree list` (round-4 worktrees `../oasis-sleek-r4-*` can be removed once their branches are merged).
   Check whether `main` was pushed (`git rev-list --count upstream/main..main` = 0) and which Railway deployment is live.
2. **Pushed 2026-10-17 as `5dc1b239`** (fix-core2/gates2/money2 merged; fix-frontend2 merged as `ce1a8450` and shipped in a follow-up push). If redoing: the gate is fix-core2 (API startup DI deadlock broken + host proven to start;
   9 `UpdateOnly`/`DeleteOnly`-without-`Where` write paths fixed). Merge each finished final-round branch with
   `scratchpad/merge-lane.ps1` (recreate from §5 if the scratchpad is gone: base merge in worktree → build →
   merge-check → secret-scan → `--no-ff` into the main checkout → identical-tree check). Then `git switch main`,
   `git merge --no-ff feat/platform-stub-closeout`, secret-scan `upstream/main..main`, push (owner-approved).
3. **QA deploy (owner steps):** Railway "Wait for CI" off on the AZOA services; reset the Railway SurrealDB
   volume (D-9 generation reset); confirm the deploy reaches healthy and the schema job applies `--no-reconcile`.
4. **During QA:** record every finding in `round4-post-qa-deferrals.md` §Recorded during QA. Don't fix one at a time —
   batch them.
5. **After QA:** one fix round over the QA findings + the deferral ledger's engineering items → the integrated
   sweep (plan §8) → CI green → **re-enable Railway "Wait for CI"** (release blocker) → close round 4
   (`round4-closeout.md`, metadata `round_states.4 = closed`).

**Agent git note:** mid-session the permission classifier started denying git to subagents; the owner chose
orchestrator-run merges with per-command approval. Fixers edit files and report changed-file lists; the
orchestrator commits and merges.

---

## 8. Session log

### 2026-10-17 (afternoon–evening) — round 4 executed (Claude Code, orchestrator)
- Done: W0 compile convergence (247 errors → 0) + W1 schema regen (131 tables, old-row DEFAULT ALWAYS) +
  seven W2 lanes merged in order (L7 swapped ahead of L6) + D-8 tenant-funded payouts (critic
  ACCEPT-WITH-CHANGES, owner D-8a/b/c); `main` pushed once mid-round at W0 (`e0deb11`, CI red as expected,
  Railway held); W3: 7 independent reviews (RV-L4 FAIL) → 6 fixers → bounded re-checks of every HIGH → merged;
  owner D-9 (generation reset) and D-10 (provenance on transfer, chain is source of truth).
- Found and fixed along the way: double clawback on an ambiguous broadcast; one Ethereum tx settling two
  operations; Solana false "never landed"; DApp-manager escalation via child credentials; reversal pause
  bypassed by the bare KYC gate; NFT recipient resolution after duplicate wallets; payout setup permanent
  lock-out; silently empty operator pages.
- Found by L6, fixed in the final round (fix-core2): API startup DI deadlock (every host test + the real process
  hung); SurrealForge 1.3.0 `UpdateOnly`/`DeleteOnly` without `Where` throws (9 prod write paths).
- Retro: a fail-closed compile is not a running app — the deadlock passed every build, review and 4,700 unit
  tests; only starting the host found it. "Unknown treated as absent" recurred on three money rails.
  Cross-lane seams (scope delegation × scope-trusting policy) produced the worst security bug.

### 2026-10-16 → 10-17 — Codex resume, round 3 completed, round 4 started (Claude Code)
- Done: recovered the Codex trace from `~/.codex/sessions`; checkpoint `3d08ace`; lanes N/A/B/C/V
  delivered and reviewed (correctness + security), ≤2 fix cycles each; four fail-closed classes found
  and fixed tree-wide (fence binding names, validator FOR/closure, single-record-as-array capture,
  `user` reserved word → SurrealForge); compile cascade partly fixed; round-3 join `baf1224`; merged
  with the vocabulary sweep → `0522fdf`; SurrealForge 1.2.1 → 1.3.0 prepared and reviewed; runbook
  rewritten.
- Reviewed: every lane plus SurrealForge — see §2 ledger.
- Done since (2026-10-17 morning): podman machine recreated (rootless) after the incident; round-4
  assessments, two controller audits and two liveness sweeps recorded; SurrealForge 1.3.0 finished,
  reviewed, release flow switched to publish-after-CI (`203b76c`) and **published** (`586e316`);
  round-4 plan through three critic rounds to **final** (`c854f2c`).
- In flight: round-4 W0 (L1 `r4/core` + helpers A/B).
- Blocked on the owner: Identomat KYC/KYB configs + live sessions (`deferred.md`
  IDENTOMAT-WORKFLOWS); `logseq-ai-hub` redeploy.
- Retro:
  - **Fail-closed code passes deny-path review.** Every big round-3 bug made a feature *refuse
    everything*. Only allow-path real-database tests catch that.
  - **Fakes derived from our own adapter agree with it by construction** (D4). Derive them from the
    captured vendor docs.
  - **Challenging carry-forwards on money paths pays:** the clawback rung hid two reachable
    over-recovery bugs plus a full-share clawback.
  - **When two APIs return the same error class, check they agree on which error they report**
    (`EnsureAllOk` vs the unit-of-work path).
  - **A sub-agent report delivered mid-turn can be silently absorbed.** The identity/consent liveness
    sweep (2 CRITICAL) never reached the ledger until its transcript was read back. At every join,
    reconcile the list of launched agents against the reports recorded.
- Next: §7 step 1.

---

## 9. Recommended invocations

1. **W0 / W2 lanes:** **one opus executor per lane** (`oh-my-claudecode:executor-high`), background,
   each owning a worktree; opus helpers only on the disjoint subtrees plan §4 names. Trigger: the
   owner's compact executor-lane model, with lanes that self-review and self-merge.
2. **W1 re-sweep and the D-8 design critic:** **one read-only opus agent each.** Trigger: new
   fail-closed classes are found only by reading; D-8 is new money design.
3. **W3:** **parallel opus reviewers** (`/code-review` high + `/security-review` on every money/auth
   lane), separate contexts prompted to refute, then ≤3 fixers. Trigger: plan §7; never self-approve.
4. **Sweep:** **inline**, because it's one sequential gate pass and failures batch; fixers by domain in
   worktrees.

## 10. §commerce-keys — commerce Stripe keys on the Escherbridge account (marketplace-commerce 0a-i)

Spec §8.1, §8.3; code `Services/Commerce/Credentials/AGENTS.md`. Commerce never uses the unit rail's `Fiat__*` key.

**Slots** (Railway variables, per environment `test|live`): `Commerce__Stripe__{env}__RestrictedKey` (must start
`rk_{env}_`; `sk_` refuses boot), `__RestrictedKeyNext` (rotation only), `__BrokerAccountId` (`acct_…`, required with a
key; stand-in for the broker claim row until 0a-ii), `__AccountWebhookSecret`, `__ConnectWebhookSecret` and their
`…Previous` (`whsec_…`), and `Commerce__Stripe__ApiBaseUrl` (must be `https://api.stripe.com`). Empty = commerce off for
that environment. **A wrong-shaped value disables commerce but does not stop the API** (decision M2, security review of
PR #36: the live unit rail shares the process). Every commerce call then refuses `Misconfigured`, and one critical log
line `Commerce is DISABLED: misconfigured node slots` names the slot path (never the value). One bad slot in either
environment (e.g. only `live`) disables commerce in **both** test and live, fail-closed by design. Fix the slot and
redeploy.

**Create the key** (Dashboard, restricted): the spec §8.1 list (Checkout Sessions, PaymentIntents, Charges and Refunds,
Transfers, Disputes + Files write, Account Links write; Balance, Balance Transactions, Events, Payouts read; Tax
calculations write) **plus Account: read**, which the seam's account check (`GET /v1/account`) needs. Without it every
resolve refuses `KeyLacksPermission` (the circuit stays closed). No `webhook_write`, no Billing; never tag it as an agent
key. The connected-account create permission is unverified: prove it in test mode first.

**Rotate the restricted key:** create the new key -> set it as `RestrictedKeyNext` -> deploy -> the daily health probe
(or a restart) must report `nextMatches=true` -> move it to `RestrictedKey`, clear `RestrictedKeyNext` -> deploy -> revoke
the old key in the Dashboard. If the old key is believed leaked, revoke first and treat waiting refunds as `leaked`
(O35a: find-first before any resend, operator acknowledges the reconciled list).

**Roll a webhook secret:** roll in the Dashboard (both signatures valid for up to 7 days) -> put the new secret in
`…WebhookSecret` and the old one in `…WebhookSecretPrevious` -> deploy -> clear `…Previous` after the overlap.

**Node goods circuit open** (log `Commerce node goods circuit OPEN`): Stripe rejected the commerce key (401 on a
platform-scope check). A single partner's connected account refusing calls (403 `account_invalid`) does not open it.
Commerce calls stop (refunds park in `awaiting_credentials`). Check the key in the Dashboard (revoked? restore access),
fix the slot, deploy. The circuit re-probes the key on demand after 60 s, backing off to 15 min, and closes as soon as
the key verifies; the daily health probe also re-checks.

**Signature-failure burst** (log `Commerce webhook signature-failure burst`): alert only; money keeps flowing. Usually a
rolled secret not yet in config, or forged traffic. Check `…WebhookSecret[Previous]` against the Dashboard.

**Endpoint topology** (record here, operator task; not readable from the repo): the Escherbridge account should have
three endpoints: the unit endpoint (all events), the commerce account endpoint and the commerce Connect endpoint
(`connect=true`) at `/api/commerce/webhooks/stripe/{account|connect}`. List them in the Dashboard per environment and
record ids and subscribed event types below when they are created.

| Environment | Endpoint | Id | Events |
|---|---|---|---|
| test | unit | _to record_ | all |
| test | commerce account | _to record_ | _to record_ |
| test | commerce connect | _to record_ | _to record_ |
