# Node Host Setup — self-hosting an AZOA node

**Audience:** Operators standing up and running a self-hosted AZOA node in a real
environment.
**Scope:** How the .NET 10 WebAPI process and the SurrealDB instance it owns are
provisioned, configured, and booted. Data-engine reality is **SurrealDB, sole
engine** — this guide supersedes the Postgres/EF sections in `GO-TO-PROD.md` and
`RESIDUAL-RISK-RUNBOOK.md`, which predate the SurrealDB cutover.
**Last updated:** 2026-07-05

---

## 0. What a "node" is here

An AZOA node is two cooperating processes:

- **The WebAPI** — the .NET 10 ASP.NET Core host (`AZOA.WebAPI.dll`). It serves the
  AZOA protocol (identity, actions, holons, swaps, action graph bundles, bridge) over HTTP with
  dual auth (JWT + `X-Api-Key`).
- **A SurrealDB instance it owns** — the sole data engine. The node reads and
  writes durable state (actions, idempotency claims, VAA replay ledger, bridge
  rows) here. **Balances are read from the chain, never stored** — the source of
  truth for value is the chain confirmation / settlement callback, not a row in
  SurrealDB.

One WebAPI talks to one SurrealDB. There is no external message broker and no
second database. Everything else (chain RPC endpoints, a Wormhole Guardian
network, fiat settlement partners) is reached over the network per config.

---

## 1. Prerequisites

- **.NET 10 SDK** (build) / .NET 10 runtime (run). Any .NET 10 host works; the
  supported deploy shapes are local `docker-compose` and Railway (see §8.7).
- **podman or Docker** — to run SurrealDB (and, for the full local stack, the
  WebAPI + frontend images). The `dev-up` scripts auto-detect `docker compose`
  v2, `docker-compose` v1, `podman-compose`, or `podman compose`.
- **SurrealDB**: the preserved **legacy local** composition uses
  `surrealdb/surrealdb:v3.1.4` with RocksDB. The new production/CI target is the
  immutable 3.2.0/SurrealKV `sync=every` contract in
  [`deploy/railway/surreal-contract.json`](../deploy/railway/surreal-contract.json).
  Normal promotion preserves an already approved database; it never changes
  engine/path or downgrades an existing volume. Fresh CI must certify this exact
  target before release; historical local 3.1.4 results are insufficient.
- **Node 20+** — only if you also run the reference frontend.

---

## 2. Provisioning SurrealDB

### 2.1 Local / dev (the fast path)

`./dev-up.sh` (or `./dev-up.ps1` on Windows) brings up SurrealDB as part of the
full stack via `docker-compose.dev.yml`, applies the generated schema, and starts
the WebAPI + frontend. See `RUNBOOK.md` §1 for every flag; the essentials:

```bash
./dev-up.sh              # build images, preserve the DB volume, apply pending schema
./dev-up.sh --reset-db   # DESTRUCTIVE: wipe the SurrealDB volume, then bring up
./dev-down.sh            # stop, preserve volume
./dev-down.sh --wipe     # stop and drop the surrealdb_data volume
```

Local endpoints after boot (`RUNBOOK.md` §1):

| Service   | URL                     | Notes |
|-----------|-------------------------|-------|
| SurrealDB | http://localhost:8000   | `root` / `root`, persistent volume `surrealdb_data` |
| WebAPI    | http://localhost:5000   | health `/health`, swagger `/swagger/v1/swagger.json` |
| Frontend  | http://localhost:3000   | Next.js reference UI |

Remap the SurrealDB host port with `SURREALDB_HOST_PORT` if 8000 is taken.

### 2.2 Standalone SurrealDB (any host)

To run SurrealDB yourself (managed service, bare container, another host), start
it with a **durable RocksDB store on a persistent volume**, matching the Railway
service definition in `RUNBOOK.md` §2:

```bash
surreal start --user root --pass <pass> --bind 0.0.0.0:8000 rocksdb:///data/db
```

- Mount a persistent volume at `/data` so the store survives restarts.
- RocksDB syncs its WAL per commit (`SURREAL_SYNC_DATA: "true"` in the compose
  env) — this is the durable path that satisfies the **G1 durability gate**
  (see §4). The fsync mode is not introspectable at runtime, so it is a
  deploy-time review item, not a runtime probe (see the boot self-check in §6).

### 2.3 Applying the schema

The node's schema lives generated in `Persistence/SurrealDb/Generated/Schemas/`
plus `Persistence/SurrealDb/Migrations/`. It is applied by the **`surrealforge`
schema CLI**, idempotently, via a `schema_migration` ledger (already-applied
files are skipped). Development and production deliberately use different paths:

- **Development** — the API container entrypoint applies schema automatically.
  Explicit `-Reset` / `--reset` asks the launcher to invoke that same packaged
  CLI; the host does not restore or run a separate .NET tool.
- **Production** — a one-shot `azoa-schema` service runs
  `/usr/local/bin/docker-entrypoint.sh schema` from the exact digest promoted
  for `azoa-api`. It applies schema with owner credentials and provisions the
  database-scoped runtime user. The API requires `AZOA_SKIP_MIGRATIONS=1` and
  refuses owner/schema credentials.

The entrypoint overlays immutable shipped files from
`Persistence/SurrealDb/CompatibilityBaselines/` before running timestamped
forward migrations. This prevents a generated-schema edit from bypassing or
tripping SurrealForge's filename-and-checksum ledger. Never use `--force` for a
normal upgrade.

A fresh SurrealDB needs no out-of-band setup: the runner bootstraps
`DEFINE NAMESPACE/DATABASE IF NOT EXISTS`. Check applied migrations with
`surrealforge migrate status`.

---

## 3. Required environment / config

Production binds the WebAPI from the isolated `SurrealRuntime` config section.
Development may fall back to `SurrealDb`; Production rejects that credential
family so schema-owner authority cannot enter the API process.

| Variable | Required | Notes |
|---|---|---|
| `SurrealRuntime__Endpoint` | yes (prod) | SurrealDB URL, e.g. `http://surrealdb.railway.internal:8000`. |
| `SurrealRuntime__Namespace` | yes | e.g. `azoa`. |
| `SurrealRuntime__Database` | yes | e.g. `azoa`. |
| `SurrealRuntime__User` / `SurrealRuntime__Password` | yes (prod) | Database-scoped runtime `EDITOR` credentials provisioned by `azoa-schema`; never owner/root credentials. |
| `SurrealRuntime__AuthenticationScope` | yes (prod) | Must be `Database`. The named client adds `Surreal-Auth-NS` and `Surreal-Auth-DB` for SurrealDB 3 database-user Basic authentication. Omission remains a Development-only root compatibility path. |
| `SurrealRuntime__G1DurabilityAcknowledged` | yes | Must be `true` outside `IntegrationTest` or the node **refuses to boot** (§6). Operator's ack that the store fsyncs per commit. |
| `AZOA_SKIP_MIGRATIONS` | yes (prod) | Must be `1`; Production API boot never applies schema. |
| `ASPNETCORE_ENVIRONMENT` | yes | `Production` gates Swagger off and enforces the secret guards + G1 ack. |
| `ForwardedHeaders__Enabled` | proxy deploys | Disabled by default. Enable only with explicit `KnownProxies`/`KnownNetworks`, or with both trust-all and edge-only acknowledgement on a platform whose edge is the sole ingress. |
| `ForwardedHeaders__TrustAll` / `ForwardedHeaders__EdgeOnlyDeploymentAcknowledged` | Railway template | Both are `true` in the Railway edge-only template. They are unsafe on a directly reachable self-hosted port. |
| `Jwt__Key` | yes (**SECRET**) | JWT signing key, ≥32 chars. No default — boot fails without it outside Development/IntegrationTest. |
| `Jwt__Issuer` / `Jwt__Audience` | optional | Default `AZOA.WebAPI` / `AZOA.Client`. |
| `NodeOperator__Username` | yes on first boot | Static reserved-operator username, 3–64 canonical lowercase characters. |
| `NodeOperator__Password` | yes on first boot (**SECRET**) | Generated 24–72 byte secret; only its bcrypt hash is persisted. |
| `NodeOperator__CredentialRevision` | yes on first boot | Positive monotonic integer. Increment for every username/password rotation; rollback is refused. |
| `NodeOperator__SessionMinutes` | optional | Dedicated operator-session lifetime, 5–30 minutes (default 20). |
| `AZOA__WalletEncryptionKey` | yes (**SECRET**) | At-rest key for platform wallet generation. No default — `WalletKeyService` throws without it. |
| `Registration__Enabled` | yes (prod) | Node-wide switch for anonymous account creation: `POST /api/user/register`, a first wallet sign-in (`POST /api/user/auth/verify` for an unbound wallet) and a first federated (OAuth) sign-in. `false` refuses all three on any host; an already-linked wallet or provider account always signs in. |
| `Registration__AllowPublicSelfServiceInProduction` | yes (prod) | Production-only acknowledgement. Absent or `false` refuses anonymous account creation in Production **even when `Registration__Enabled` is true** — see §8.10. Setting it `true` is a deliberate open-node decision (the 2026-10-18 Railway QA node runs with it `true`; a node that custodies another product's users should not). |
| `Kyc__Provider` | yes (prod) | Node identity provider. Base ships `identomat`. A Production host **refuses to boot** on `manual`/`mock`/`unavailable`/unknown (`KycRuntimeSafety.GuardProductionProviderIsReal`). |
| `Kyc__ApprovalValidityDays` | optional | How long a granted approval stays current; default `365`, clamped 1–3650. Distinct from `Kyc__SubmissionExpiryDays` (how long an unfinished attempt may sit). |
| `CustodialAccounts__CustodyMode` | yes for wallets | `Disabled`, `DevelopmentOnly`, or the production mode the node recognises — see §8.2. Members mint a platform-held wallet (`POST /api/wallet/generate`) only once they pass the KYC gate (403 `KYC_FORBIDDEN` otherwise). |
| `PORT` | injected | On Railway the entrypoint binds `ASPNETCORE_URLS=http://0.0.0.0:$PORT` (falls back to 5000). Do not also pin `ASPNETCORE_URLS`. |

Only the separate schema job receives `SURREALFORGE_*` (`_URL`, `_NS`, `_DB`,
`_USER`, `_PASS`) plus `AZOA_RUNTIME_USER` / `AZOA_RUNTIME_PASSWORD`. Its owner
credentials must not be copied to `azoa-api`.

Production also requires a persistent Data Protection key ring at
`DataProtection__KeyRingPath` (the Railway template mounts `/app/data`). All
replicas that accept the same public cursor must share that ring and application
name.

### Secrets

`Jwt__Key`, `NodeOperator__Password`, `AZOA__WalletEncryptionKey`,
`SurrealRuntime__Password`, the schema job's `SURREALFORGE_PASS`, and any faucet
mnemonic **must come from a secret store / deploy env, never committed
appsettings**. The base `appsettings.json` ships these as empty placeholders on
purpose — a real deploy MUST replace them before any wallet or seed is created.
For the full per-key list and the secret audit gate, see **`GO-TO-PROD.md` §2**
(read its storage reality through this guide, not its Postgres DSN row).

---

## 4. Choosing a network mode

Blockchain network selection is config-driven (`appsettings.json` →
`Blockchain`):

- `Blockchain:Mode` — `Live` (default). Chain calls hit real RPC endpoints.
- `Blockchain:DefaultChain` — e.g. `Algorand`.
- `Blockchain:DefaultNetwork` — `Devnet` | `Testnet` | `Mainnet`. Each chain has
  a per-network `NodeUrl` / `IndexerUrl` block with an `IsEnabled` flag
  (mainnet ships `IsEnabled: false` until you deliberately enable it).

What each network implies for the **Wormhole bridge trust root**:

- **Devnet** — the "tilt" Guardian set (index `0`, single guardian) is shipped
  and test-verified in `appsettings.Development.json`. Works out of the box; no
  operator action.
- **Testnet / Mainnet** — the Guardian set is **NOT shipped** (absent ⇒
  fail-closed: every VAA rejected). You MUST populate and independently verify
  the real Guardian set per **`GUARDIAN-SET-SETUP.md`** before Wormhole value can
  flow. `RealValueEnabled` and the launch gates in `GO-TO-PROD.md` §1 govern
  when real cross-chain value is allowed; signature verification itself is
  unconditional and has no config key.

The faucet (`Blockchain:Faucet:Algorand:Mnemonic`) is a **secret**, testnet-only.

### 4.1 Which value routes are real (read before enabling any value flow)

Not every chain's value path is production-real yet. The node is built so the
unfinished ones are **fail-closed** — they refuse rather than move value badly —
but an operator MUST know which is which before flipping anything on:

- **Algorand — partial primitives, no launchable bridge.** Ed25519 keygen,
  signing, and selected on-chain operations exist, but the complete reviewed
  lock/mint/burn/release lifecycle and production custody do not. Its bridge
  capability therefore remains fail-closed.
- **Solana / Wormhole / Ethereum — fail-closed, keep disabled.** These value
  routes are also **not production-complete**. Missing work includes a real
  Solana SPL transfer pipeline, Wormhole VAA **sequence parsing**, Ethereum
  **secp256k1** keygen/signing, and reviewed production custody.

**Verify:** with `RealValueEnabled=false`, every real-chain bridge value attempt,
including Algorand, is rejected rather than silently no-op'd. Wormhole requests
remain hard-blocked even if the global switch is accidentally enabled.

**Forward-compat residual (record before you make actions shareable).** Value-node
actor derivation currently reads the **action definition** owner (`action.UserId`).
That is correct only while a run's actor equals the action owner. **If actions ever
become shareable/public** (a run driven by someone other than the action author),
the value-node actor MUST switch from `action.UserId` to the **run** owner
(`run.UserId`) so value acts as the run's driver, not the template's author.
This is a launch-safe residual today (actions are not shareable) — flag it for the
change that makes them so.

---

## 5. Running the node — single instance vs scale-out

- **Single instance is the supported posture pre-launch.** One WebAPI + one
  SurrealDB is fully correct: the exactly-once guarantees (idempotency claims,
  atomic state transitions, VAA replay ledger) live in SurrealDB, shared by every
  request the instance handles.
- **Rate limiting is in-memory, per instance.** ASP.NET's built-in fixed-window
  limiter keeps its counters in process memory. Two replicas do **not** share a
  quota — a client can spend the limit against each independently. Per
  `GO-TO-PROD.md` §3 / `RESIDUAL-RISK-RUNBOOK.md` §2, horizontal scale-out needs
  a distributed rate-limit store (Redis fixed-window) first. Until then, run one
  instance.
- The **reconciliation background sweep** (`Reconciliation:Enabled=true`) and any
  hosted loops assume a single writer per node. Do not run two nodes against the
  same SurrealDB namespace/database expecting coordinated sweeps.

---

## 6. Health / readiness — what to check post-boot

- **`/health`** — mapped by `Observability/HealthCheckExtensions.cs`
  (`MapHealthChecks("/health", …)`), returns JSON listing each check
  (`storage-db` via `StorageHealthCheck.CanConnectAsync`, plus the provider
  monitor). A healthy node returns `200`. If `storage-db` is Unhealthy, SurrealDB
  is unreachable from the API's perspective (see `RUNBOOK.md` §3).
- **Boot self-check (Program.cs, non-`IntegrationTest`):**
  1. Refuses to boot unless `SurrealDb:G1DurabilityAcknowledged=true` — the
     durability ack described in §2.2 / §3.
  2. Probes SurrealDB through the same `ISurrealExecutor` the app uses
     (`RETURN 1`), proving DI + connection + auth line up. A failure here aborts
     boot with the configured endpoint in the message.
- **Post-boot checklist:**
  - `curl http://<node>/health` → 200, `storage-db` Healthy.
  - `surrealforge migrate status` → schema ledger matches on-disk files.
  - Swagger reachable only in Development / IntegrationTest (gated off in
    Production, by design).
  - Confirm the intended `Blockchain:DefaultNetwork` and, for testnet/mainnet,
    that the Guardian set is present and verified.

---

## 8. Going to production — operator checklist

AZOA is built so the **safe path is the automatic one**: fail-closed defaults,
boot guards that refuse to start on a missing secret, and a trust root that
rejects everything until you supply and verify it. What is left for launch is
therefore not code — it is the small set of **explicit config, secret, and
trust-root decisions that only the operator can own**. The code track can make
the safe path automatic; it cannot decide *your* KMS provider, *your* Guardian
addresses, or *when* real value is allowed to flow. Those are yours. This
section is the checklist for making them — each item is what you DO, why it
matters, and how you confirm it took.

The full production-readiness gate lives in **`GO-TO-PROD.md`**; this section is
the node-operator view of the same finish line and does not duplicate its
sign-off table.

### 8.1 Provision the secrets (the load-bearing step)

Supply every secret from your secret store / deploy env — **never** committed
appsettings. The base `appsettings.json` ships these as empty placeholders on
purpose. Always required:

- `Jwt__Key` — JWT signing key, ≥32 chars, random and rotated.
- `AZOA__WalletEncryptionKey` — at-rest key material for platform wallet
  generation.
- `SurrealRuntime__Password` — database-scoped API runtime password, shared by
  reference from the schema job.
- `SURREALFORGE_PASS` — SurrealDB owner password, present only on the one-shot
  schema service.

Required only if you enable the matching feature:

- The selected external **KYC provider metadata and secrets**
  (`Kyc__VeriffApiKey` + `Kyc__VeriffBaseUrl`, or
  `Kyc__Hosted__ProviderName` + `Kyc__Hosted__BaseUrl` +
  `Kyc__Hosted__ApiKey` + `Kyc__Hosted__WebhookSecret`) — keep values in the
  host store and never set an external profile ready until §8.5 is satisfied.
- The **platform signing mnemonic** (`Blockchain__Faucet__Algorand__Mnemonic`,
  and any custodial platform-account seed) — testnet-only for the faucet; do not
  fund on mainnet unless deliberate.

**Why it's fail-safe:** `Program.cs` guards these. Outside
Development/IntegrationTest the node **refuses to boot** without `Jwt__Key`, and
`WalletKeyService` throws without `AZOA__WalletEncryptionKey` — a deploy that
forgot a secret fails loudly at startup, never silently with a weak default.

**Verify:** the node boots clean with the real secrets set, and a config audit
confirms none of these values live in a committed file. For the complete
per-key list and the audit gate, see **`GO-TO-PROD.md` §2** (read its DB row as
the `SurrealDb__*` reality of this guide, not its legacy Postgres DSN).

### 8.2 Choose your key custody (recommended for real value)

The tenant custodial-account capability treats the current AES-GCM key derived
from `AZOA__WalletEncryptionKey` as **development-only**. It stores no recovery
seed phrase for these bootstrap wallets. Deterministic identity creation and an
available KYC provider remain usable as independent readiness dimensions, so a
node with custody off still verifies people.

`CustodialAccounts__CustodyMode` is the operator's declaration of which custody
the node is running, and the node recognises exactly three answers:

| Value | Meaning | Preconditions |
|---|---|---|
| `Disabled` | No wallet provisioning. | none |
| `DevelopmentOnly` | Local E2E only; never a live network. | `Development` host **and** `Blockchain__Mode=Simulated` |
| `Platform` (alias `Node`) | The production mode: the node itself custodies tenant wallet material under the operator's KEK. | `AZOA__WalletEncryptionKey` present (≥32 bytes, already boot-validated) **and** `Blockchain__Mode` **not** `Simulated` |

`Platform` is the value to set on a real deployment. The predicate lives in
`Services/Custody/CustodyModeResolver.cs` and every wallet-creating path resolves
through it, so `walletReady` and the `unavailableReason` a tenant sees are one
answer rather than three re-derivations. An unrecognised mode, a missing KEK, or
`Blockchain__Mode=Simulated` on a Production host each keep custody closed and
say which of the three it was.

`Platform` is the *enabling* half only: it lets wallet provisioning succeed off a
developer's laptop. It does **not** satisfy the KMS/HSM recommendation below, and
it does not add float caps or a Production boot guard. Read the next two
paragraphs before you set it on a node that will hold real value.

**Verify:** with `CustodyMode=Platform` and the KEK set, `walletReady` is true and
`unavailableReason` is empty; clear the KEK and the reason names the KEK, not a
generic failure.

For production custody, implement and provision a **KMS/HSM-backed key store**.
The code exposes a custody seam
(`IKeyCustodyService`) that is the single audited decrypt→sign→zero choke point,
but no production KMS/HSM implementation is registered in this release. Setting
`CustodialAccounts__CustodyMode=KmsHsm` is therefore an explicit unavailable
state, not a feature toggle.

**This is mandatory for real/live value.** Development-only simulated custody
exists solely for local E2E and must not be promoted to a live network.

**Verify:** with the KMS store wired, no value-bearing private key is
recoverable from app config alone.

**Key-rotation pending-key marker (persist it on a volume).** Live key rotation
writes a **pending-key marker** (the re-wrap recovery marker) via a file store
at `AZOA:Rotation:PendingKeyFilePath`. On an ephemeral container (Railway and
most PaaS), point that path at a **mounted persistent volume** — otherwise a
crash mid-rotation loses the recovery marker and the rotation cannot resume
cleanly. Give the file **restrictive permissions**: it is a key-confirmation
oracle (though AES-GCM makes offline guessing infeasible, treat it as sensitive).

**Verify:** `AZOA:Rotation:PendingKeyFilePath` resolves to a mounted volume path
(not container-local scratch) and the file is not world-readable.

### 8.3 Sign the mainnet enablement gate before flipping any chain to real value

Before you set a chain's `Mainnet.IsEnabled=true` or `Blockchain__Bridge__RealValueEnabled=true`,
sign off a documented checklist. Do **not** flip these until every box is true:

- Real on-chain signing has been verified on testnet (a real transaction signs,
  broadcasts, and confirms).
- The chain you are enabling has a complete, independently reviewed real-value
  route. **No chain meets that gate today**; keep `RealValueEnabled=false` until
  the missing provider and custody work in §4.1 lands and passes review.
- Production key custody is in place (§8.2).
- Guardian sets for the target network are provisioned **and** independently
  verified (§8.7 / `GUARDIAN-SET-SETUP.md`).
- A security review of the value path has been signed off.

**Why:** flipping to mainnet early moves real value over paths that may not yet
be fully signed, custodied, or trust-rooted. The gate is the deliberate stop.
The hard launch gates and the sign-off table are in **`GO-TO-PROD.md` §1**;
Guardian-set verification is **`GUARDIAN-SET-SETUP.md`**.

### 8.4 Fund the platform account and alert on low balance

A custodial signer needs native gas (**ALGO** on Algorand) to pay transaction
fees. This is pure ops:

- Provision the platform account and **fund it** with enough native token to
  cover expected fee volume.
- Set up **low-balance alerting** so the account is topped up before it runs
  dry — a drained fee account stalls every custodial write.

**Verify:** the account holds a working balance and an alert fires on a test
threshold.

### 8.5 Select KYC deliberately

**Identomat is the node default.** Base configuration ships
`Kyc__Provider=identomat`; the adapter reports UNAVAILABLE with the exact missing
key NAMES until the `Kyc__Identomat__*` secrets are supplied at deploy time, so
naming it selects the policy without pretending it is configured. A Production
host **refuses to boot** when `Kyc__Provider` resolves to `manual`, `mock`,
`unavailable`, or an unknown value: a misconfigured node must fail at start, not
fail closed on every sponsor's verification. Development overrides the default to
`manual`, which accepts validated credential-free HTTPS document references and
requires an operator to approve/reject them; manual approval is explicitly
non-authoritative and never satisfies a value-operation gate.

**Two expiry clocks, not one.** `Kyc__SubmissionExpiryDays` (default 30) bounds
how long an UNFINISHED attempt may sit before it is abandoned.
`Kyc__ApprovalValidityDays` (default 365, clamped 1–3650) is how long a granted
APPROVAL stays current. They were the same number, which meant every verified
sponsor was pushed back through identity check a month after being approved. Set
the approval clock to your regulator's re-verification interval — twelve months
is the shipped default.

**Where the applicant lands when they finish.** Identomat's `/begin` has no
top-level redirect parameter at all; the only documented one is the per-session
`general.returnUrl` override. Set `Kyc__Identomat__ReturnUrl` to a **public HTTPS**
URL on your product and the adapter forwards it as that override. Loopback,
private address space, and credential-bearing URLs are refused and nothing is
sent — the applicant then stays on the vendor page and your app resumes from the
callback plus its own polling, exactly as it does today when the key is unset.

The node control plane stores multiple secret-free provider profiles and a
versioned selection per tenant. A profile key is bound to its installed adapter
key and cannot be repointed after creation. The operator edits display name,
enabled state, policy version, and assurance level at `/operator/providers`;
the API evaluates host configuration separately. Responses expose only
`requiredConfigurationKeys`, `missingConfigurationKeys`, configured booleans,
profile `version`, and `trustRevision`. They never expose API keys or webhook
secrets. A tenant sees and selects only profiles whose readiness is exactly
`READY`.

Profile changes use compare-and-swap (`expectedVersion`) so two operator
browsers cannot silently overwrite one another. Trust-bearing changes advance
`trustRevision`; submissions and approvals remain bound to the tenant
selection, provider, policy, and assurance provenance that produced them.

**The tenant provider override is OFF by default.** The provider a tenant
verifies through IS that tenant's compliance policy, so a tenant-selectable
override that ships enabled is tenant-chosen policy on a node that custodies
someone else's real users. `PUT /api/tenant/kyc/provider` refuses with
`TENANT_PROVIDER_OVERRIDE_NOT_ENABLED`, and `GET /api/tenant/kyc/providers`
returns an empty menu, unless **both** of these agree:

```text
Kyc__TenantProviderOverride__Enabled=true
Kyc__TenantProviderOverride__AllowedTenantIds__0=<tenant-user-id>
```

Add one indexed entry per admitted tenant. `*` as an entry admits every tenant
and should be a deliberate, audited choice, not a shortcut. The operator's own
route, `PUT /api/nodeoperator/tenants/{tenantId}/kyc-provider`, is never gated by
this — the operator is the custodian, and repointing a tenant is their call.

Provider selection is not sufficient to authorize KYC. The reviewed trust profile
is node configuration; base ships it populated for Identomat and Development
overrides it for `manual`:

```text
Kyc__ApprovalPolicy__PolicyVersion=identomat-hosted-v1
Kyc__ApprovalPolicy__AssuranceLevel=document-and-liveness
Kyc__ApprovalPolicy__TrustedProviderKeys__0=identomat
Kyc__ApprovalPolicy__AllowManualInDevelopment=false
```

All four fields fail closed by default. Policy/assurance labels are exact-match;
changing either requires re-verification. `AllowManualInDevelopment=true` is
valid only for a Development host with `Blockchain__Mode=Simulated` and
`Blockchain__Bridge__RealValueEnabled=false`. Manual approval is explicitly
non-authoritative and cannot satisfy a value-operation KYC gate. Approvals
without a future expiry or the current versioned provenance envelope are denied.

Other provider options are explicit but unavailable until reviewed integrations
land:

- `Kyc__Provider=veriff` selects the fail-closed Veriff adapter stub.
- `Kyc__Provider=hosted` selects the generic hosted-provider scaffold. Its keys
  are `Kyc__Hosted__ProviderName`, `Kyc__Hosted__BaseUrl`,
  `Kyc__Hosted__ApiKey`, `Kyc__Hosted__WebhookSecret`,
  `Kyc__Hosted__SessionPath`, and `Kyc__Hosted__StatusPath`.
- Any other value is unknown and fails closed; it never falls back to manual.

`veriff` and `hosted` report unavailable even when their config is complete.
They are extension contracts, not working integrations. Do not enable one until
it has durable idempotent attempts, persisted hosted sessions, raw-body webhook
signature verification, event replay protection, attempt/user mapping, and
CAS terminal status — the bar `identomat` already meets. Full contract:
`TENANT-CUSTODIAL-ONBOARDING.md`.

**Note:** the **mint path is KYC-gated** — an unverified user is rejected at
the single mint choke point with no asset created, whether it arrives via the
allocation door or a raw mint call. Whether wallet-generation should also be
gated pre-KYC (a zero-balance wallet before verification) is a deployment policy
decision you make; by default wallet provisioning is allowed pre-KYC.

**Verify:** an unverified, expired, indefinite, or stale-policy user is denied
at mint (403); `manual` reports available only in Development; production
manual, `veriff`, `hosted`, and unknown values report unavailable and do not
create a submission; a freshly approved submission's `expiresAt` is
`Kyc__ApprovalValidityDays` out, not `Kyc__SubmissionExpiryDays`; and a tenant
that is not on `Kyc__TenantProviderOverride__AllowedTenantIds` gets
`TENANT_PROVIDER_OVERRIDE_NOT_ENABLED` from `PUT /api/tenant/kyc/provider` and an
empty list from `GET /api/tenant/kyc/providers`.

### 8.6 Onboard the first tenant

The provisioning surface (`api/tenant`) and the step-by-step onboarding runbook
already exist. As the operator you actually execute them for your first tenant:

- Register the first tenant user. On a closed node (§8.10) neither email registration nor a
  first wallet or OAuth sign-in can create it: open the registration window
  (`Registration__AllowPublicSelfServiceInProduction=true`), have the tenant principal sign
  up once, then close it again. Its wallet or provider link keeps working after the window
  closes, because only NEW account creation is gated.
- Mint its **tenant-scoped API key** with `tenant:provision`, `wallet:manage`,
  `kyc:read`, and `kyc:submit` by calling JWT-Operator-only
  `POST /api/apikey/tenant` with the existing tenant user id, a name, and a
  1–365 day expiry. The raw key is returned once with no-store headers; store it
  as a tenant-side secret. The endpoint accepts no arbitrary scopes or origins.
- Call the create-only `PUT /api/tenant/custodial-accounts/{externalSubject}`
  with a stable `Idempotency-Key`, then persist only the returned public ids and
  readiness fields. A claimed user is resolved, never overwritten.

Follow the generic onboarding steps: register tenant → mint tenant-scoped key →
provision children → issue child credential → resolve by external id.

**Verify:** the tenant's key authenticates, and an external user id resolves to
the expected user.

### 8.7 Provision Guardian sets and run the Railway deploy

**Guardian sets.** For testnet/mainnet, the Wormhole Guardian set is the bridge
**trust root** and is **not shipped** — absent ⇒ every VAA is rejected
(fail-closed). Retrieve the ordered Guardian address list, verify it byte-for-byte
across at least two independent authoritative sources, drop it into the
per-environment appsettings under `Blockchain:Wormhole:GuardianSets`, and sign
the verification checklist. Full procedure: **`GUARDIAN-SET-SETUP.md`**.

**The deploy.** Production uses digest-pinned API and frontend images, a
**separate SurrealDB service**, and an `azoa-schema` one-shot job built from the
same digest as the API. Require the schema job to finish successfully before
promoting the API. It alone receives database-owner credentials; the API runs
with the database-scoped runtime account and refuses boot migrations. The full
Railway procedure is in **`deploy/railway/DEPLOY.md`** and **`RUNBOOK.md` §2**.

**SurrealDB version note.** Production/CI consumes the single immutable 3.2.0
SurrealKV contract in `deploy/railway/surreal-contract.json`; the default local
3.1.4/RocksDB volume is retained as a legacy development profile. Those profiles
are not interchangeable. Require fresh schema/application/crash-durability CI
against the production target. Normal promotion admits only the approved image
and digest and preserves its database; mutable or incompatible current services
need separately reviewed storage-preserving maintenance. Never use the fresh
blueprint URI, a source redeploy or a downgrade to convert an existing volume.

**Verify:** `/health` returns 200 with `storage-db` Healthy, `surrealforge
migrate status` matches the on-disk files, and for testnet/mainnet the Guardian
set is present and its checklist signed.

### 8.8 Set up the brand-boundary CI guard

AZOA must not leak third-party-tenant brand strings into its own surface. A CI
check enforces this boundary (a "no third-party brand strings" grep, promoted to
a required pipeline stage). As the CI owner, wire this check into the pipeline so
the brand boundary cannot silently regress.

**Verify:** the check runs as a required stage and fails the build on a
deliberately introduced brand string.

### 8.9 Seed and operate the reserved node authority

Node authority no longer promotes an ordinary user. The API owns one reserved
identity (`a20a0000-0000-4000-8000-000000000001`,
`node-operator@azoa.invalid`) and binds it durably on first launch. Its token is
dedicated to node operations, API-key-forbidden, and never enters ordinary
user or tenant login.

Set this complete triplet on the API before the first Production boot:

```text
NodeOperator__Username=node-operator
NodeOperator__Password=<generated 24-72 byte secret>
NodeOperator__CredentialRevision=1
NodeOperator__SessionMinutes=20
```

`SessionMinutes` may be 5–30. The password belongs in the host secret store; the
database receives only a bcrypt hash. A partial seed, invalid credential shape,
or absent first-boot seed refuses Production startup. The Railway template
creates the username, revision, session lifetime, and a generated password slot.
Capture the usable password in the node owner's password manager.

After the serial deployment is healthy, open the frontend at
`/operator/login`. The operator session lasts no longer than 30 minutes and
carries `token_use=node_operator`, the current credential revision,
`operator:admin`, and `node:govern`. It is held only by the frontend's
SameSite=Strict, HttpOnly operator cookie. Do not copy it into browser storage or
use it as an ordinary Bearer/API-key credential.

Use the console in this order:

1. Verify persistence and service readiness on `/operator`.
2. Configure provider credentials in Railway/the host secret store, redeploy,
   and use `/operator/providers` to inspect the exact required/missing variable
   names. The console never reads secret values.
3. Enable and version only a `READY` provider profile. `trustRevision` advances
   when trust-bearing policy changes, making older approval provenance stale.
4. Assign each tenant's provider from `/operator/tenants`. Tenant self-service
   at `/kyc` is refused unless you admitted that tenant to
   `Kyc__TenantProviderOverride__AllowedTenantIds` (§8.5).
5. Work `/operator/reviews` only when the API reports
   `humanReviewAllowed=true`. Manual review is Development simulation, not an
   external-provider override.

**Rotation:** change the static username and/or password, increment
`NodeOperator__CredentialRevision`, and redeploy. The same revision with
different credentials and every revision rollback are refused. A restart may
omit the seed only after the durable binding exists, but keeping the current
secret-backed seed makes configuration drift detectable.

**Session response:** **End operator session** clears only this browser. The
separately confirmed **Revoke all operator sessions** action is for credential
exposure, handoff, or incident response and invalidates every operator session
server-side.

`AdminBootstrap__SeedEmail` / `AdminBootstrap__SeedSecret` remain a legacy
compatibility check only. Do not configure them for a new node. Production
still refuses a half-configured legacy pair so an old deployment error cannot
remain silent.

**Verify:** the reserved credentials reach `/operator`; an ordinary user JWT
and an `X-Api-Key` do not. Rotation succeeds only with a higher revision, global
revocation signs out all browsers, and ordinary sign-out leaves other browsers
active.

### 8.10 Close public self-registration

`POST /api/user/register` is `[AllowAnonymous]`. On a node that custodies another
product's real people, "nobody self-registers here" has to be a control rather
than a habit, so two keys guard it and Production needs both:

```text
Registration__Enabled=true
Registration__AllowPublicSelfServiceInProduction=false
```

The same switch (`SelfRegistrationPolicy.IsAllowed`) governs every anonymous
path that can create an account, because each of them is account creation:

| Path | Creates an account when | Already-linked identity |
|---|---|---|
| `POST /api/user/register` | the switch allows it | n/a |
| `POST /api/user/auth/verify` (wallet sign-in) | the wallet is unbound **and** the switch allows it (`WalletAuthManager.VerifyAsync`) | always signs in |
| OAuth callback (federated sign-in) | no binding exists **and** the switch allows it (`ExternalLoginService.CreateUserForIdentityAsync`) | always signs in |

A refused wallet sign-in returns `403` with code `SELF_REGISTRATION_DISABLED` — only after
the signature proof verified, so it cannot be used to probe anything a caller does not
already control; every proof failure stays a generic `401`. A refused OAuth sign-in
redirects to the frontend with `error=registration_closed`. Owner decision 2026-10-18
(QA finding H-A): before this, a closed node still minted wallet accounts anonymously.

Resolution order, enforced identically at the controller and at
`UserManager.RegisterAsync` so a non-HTTP caller inherits the same answer:

- `Registration__Enabled=false` → refused on any host, any environment.
- Not Production → allowed (this is what lets local and integration hosts seed
  users).
- Production → refused unless `Registration__AllowPublicSelfServiceInProduction`
  is **explicitly** `true`. Base `appsettings.json` ships it `false`, so a node
  that inherits the file verbatim never opens anonymous account creation by
  accident.

Refusal is `403` with code `SELF_REGISTRATION_DISABLED` and a message that states a NODE fact
("Public self-registration is disabled on this node") and never a user fact, so
the endpoint cannot be used to probe whether an account exists.

**QA node exception.** The Railway node used for live QA (`ardanova` project, `azoa-api`)
runs with `Registration__AllowPublicSelfServiceInProduction=true` by owner decision
(2026-10-18) so email registration can be exercised. That is a QA-node setting, not a
template default: a node that custodies real people leaves it `false`.

Accounts on a closed node arrive the operator's way instead: register the tenant
principal yourself (§8.6), mint its tenant-scoped key, and let the tenant
provision its own child users through `PUT /api/tenant/custodial-accounts/...`.

Uniqueness is adjudicated by the `user_username` and `user_email` UNIQUE indexes
(`Persistence/SurrealDb/Generated/Schemas/user.surql`) rather than by a read of
every user before the write. Two simultaneous registrations for one email now
lose at the index; before, both passed the scan.

**The case rule is now uniform on the write side.** Those indexes are
case-**sensitive** — they compare the stored bytes — so folding has to happen in every
writer or not at all. All three fold: self-registration (`UserManager.RegisterAsync`),
profile update (`UserManager.UpdateAsync`) and tenant provisioning
(`TenantManager.ProvisionChildAsync`) each store the value trimmed and lower-invariant.
A tenant that provisions `Alice@Example.com` therefore lands on the same stored bytes as
a self-registration of `alice@example.com`, and the second one loses at the index instead
of becoming a second account for one address.

The login path still holds a line behind that, for rows written before the writers folded:
`UserManager.LoginAsync` resolves the **exact** row first, accepts a lone case-insensitive
match, and resolves **nothing** when two rows fold together — it never lets row order decide
which of two password hashes an address authenticates against. Nothing this node writes
today can create that ambiguity; the branch exists for data that predates the fix.

A registration the store refuses returns one message —
*"This account could not be created. The email or username may already be in
use."* — and performs **no** read. It does not name the field that collided:
doing so needed a scan of every user, on an anonymous endpoint, which both
restored the O(n) cost this section removed and told a stranger whether an
address is registered. If you want the field-level message back, the fix is a
targeted indexed lookup on `IUserStore`, not a scan.

**Verify:** with `ASPNETCORE_ENVIRONMENT=Production` and the acknowledgement
absent, `POST /api/user/register` returns `403` and creates no row; a wallet
sign-in from a wallet no account is linked to returns `403`
`SELF_REGISTRATION_DISABLED` and creates no row, while a linked wallet still signs in; setting
`Registration__Enabled=false` returns the same `403` in every environment; a
profile update to `Alice@Example.COM` reads back as `alice@example.com`; and a
refused registration returns the single message above without the node reading
the user table.

### 8.11 The platform reserve

The reserve is the operator-owned custodial account that every unit a sponsor or
a worker ever receives comes **from**. It holds the platform unit and every
project asset, it is the manager / reserve / freeze / clawback authority stamped
on assets this node creates, and it pays the chain fees (§8.4 is the same
account).

**It has no secret of its own.** The reserve key *is* the per-chain platform key
you provisioned in §8.2 (`AZOA__Algorand__PlatformMnemonic` and friends), resolved
through `IKeyCustodyService`. The address is derived **inside** the custody door,
as a by-product of proving the node can sign as the reserve — so a chain whose
platform key is missing or malformed resolves **no reserve address at all**,
rather than one that looks fundable and can never spend.

```text
Reserve__Chains__0=Algorand
Reserve__FungibleMintTarget=PlatformReserve
Reserve__ExpectedAddresses__Algorand=<the address you verified>
Reserve__SeparateFeePayerAccount=false
```

- **`Chains`** — the chains the reserve may operate on. A reserve operation on a
  chain absent from a **non-empty** list is refused before any key is touched, so
  a node cannot quietly start holding value on a chain nobody approved. An empty
  list means "no restriction" and is the unconfigured default.
- **`FungibleMintTarget`** — where a fungible asset this node creates is minted.
  `PlatformReserve` (the default) makes the reserve the creator and the holder of
  all four ASA authorities, and opens the asset's reserve ledger row.
  `CallerWallet` is the legacy shape and **cannot broadcast on Algorand**: an
  ASA-create is signed with the platform key, so a create whose sender is a
  caller's custodial wallet has a sender the signature does not match. Do not use
  it outside a simulated chain.
- **`ExpectedAddresses`** — the load-bearing operator assertion. Fill this in per
  environment once you have read the derived address and verified it against the
  chain. From then on a mismatch between the configured key and the declared
  address fails **every** reserve operation on that chain closed, which is how a
  swapped or mistyped mnemonic is caught at first use instead of after value has
  moved to an account nobody expected.
- **`SeparateFeePayerAccount`** — reserved. There is no separate fee-payer key;
  the reserve pays fees. Leave it `false`.

**Named partitions — the node-side oversubscription check.** For each asset the
reserve holds, the node keeps one `platform_reserve_ledger` row carrying named
partitions (`contributor`, `investor`, and anything a tenant declares) with
`declared` / `issued` / `held` / `returned` counters. Every draw is checked
against `issued + held - returned <= declared` and refused when it would
oversubscribe. This lives on the node — not only in a tenant's database — because
sponsor exchanges and contributor holds draw from the **same** reserve: a
partition policed in one caller's database can be overdrawn by the other caller.

Two consequences worth knowing before you operate this:

- A partition that was never **declared** cannot be drawn from. That is
  deliberate: auto-creating a partition on first draw would let a caller invent
  unlimited availability by naming one nobody declared.
- An asset whose ledger row failed to open is inert, not dangerous. The create
  returns `Code = RESERVE_LEDGER_UNREGISTERED` with the asset id, and every draw
  against it is refused until the row is registered.

**Verify:** with the platform mnemonic set, a reserve read resolves an address and
it matches `Reserve__ExpectedAddresses__<Chain>`; with the mnemonic blank, the
same read fails with an error naming the chain and no address is returned.

### 8.12 Named node admins and the azoa-node CLI

The reserved operator (§8.9) is one shared password. Named node admins give each person
their own Ed25519 key, an authenticator (TOTP) and a role, and every action is recorded in a
hash-chained audit log. They work from the `azoa-node` CLI (`tools/azoa-node-cli`, README
there). The legacy operator and its web console keep working unchanged beside them. Design:
`Services/NodeAdmin/AGENTS.md`.

**Configuration (API service):**

```text
NodeAdmin__RootPublicKeys=<comma list of base64url Ed25519 public keys>   # break-glass root keys
NodeAdmin__RootKeyRevision=1                                              # monotonic; raise it to end every root session
NodeAdmin__Audience=https://api.your-node.example                         # optional; defaults to PUBLIC_ORIGIN
NodeAdmin__SessionMinutes=15                                              # optional; 5-30
NodeAdmin__ChallengeKey=<random secret>                                   # optional; default derives from Jwt__Key
```

The audience is the node's one canonical public origin (`https://host[:port]`, no path, no
trailing slash). Clients sign it into every login, and the CLI refuses a challenge for any
other origin. It is the **API's** public origin, the one the CLI connects to. On Railway the
frontend's `PUBLIC_ORIGIN` names the frontend, so set `NodeAdmin__Audience` explicitly on
`azoa-api`. If it is missing or invalid, node-admin login answers 503 `NODE_ADMIN_UNAVAILABLE`. The node
still boots and the legacy operator still works. A malformed root key, a missing revision, or
an env revision lower than the one the database last saw disables **root** login only, with a
critical log line. Boot is never refused for these.

**Bootstrap, in order:**

1. `azoa-node keygen --name root --kind root`. The passphrase is mandatory for root keys. The
   command prints the public key and its fingerprint; the private key never leaves the machine.
2. `azoa-node root env ...` renders `NodeAdmin__RootPublicKeys` / `NodeAdmin__RootKeyRevision`.
   With `--railway ... --yes` it sets them after showing a diff. Redeploy the API.
3. `azoa-node login --root`. This is an Ed25519 challenge with no TOTP. Root holds only
   `admins.*`, `roles.*` and `audit.read`. It bootstraps people and reads audits. It can never
   move money, decide KYC, govern, run genesis or operate recovery.
4. `azoa-node admins create --username alice --role node-owner`. The enrollment token (≤ 4 h) is
   printed once; hand it to Alice out of band.
5. Alice, on her own machine, runs `azoa-node enroll --origin https://api.your-node.example`.
   She pastes the token at the hidden prompt, scans the QR code into her authenticator, and the
   CLI signs a proof with her new key. She is now `pending_activation`.
6. `azoa-node admins activate <id> --fingerprint <fp>`. Root, or an admin who dominates Alice,
   confirms the fingerprint Alice read out over a separate channel. Alice can then
   `azoa-node login` (key + TOTP) and call operator routes with `azoa-node api <METHOD> /api/...`.

**Roles** (built in, immutable): `node-owner` (everything), `governance` (governance params,
fee schedule, treasury, plus every read), `compliance` (KYC read/decide/configure, user
directory, audits), `operations` (money and recovery, plus every read), `auditor` (every read
plus audits), `custody-operator` (system custodial wallets and audits only: `audit.read`,
`custody.wallets.read|create|manage`). Custom roles are any subset of the catalog. No one can create or assign a role
with more than they hold. The last owner-capable admin cannot be removed. Admins cannot
suspend, revoke or MFA-reset themselves. Every existing operator route maps to exactly one
permission (`Services/NodeAdmin/NodeAdminRoutePermissions.cs`). Routes that need a recent
operator login also need a node-admin login from the last 10 minutes. The answer otherwise is
403 `STEP_UP_REQUIRED` with `x-azoa-auth-requirement: recent-node-admin-login`, and the CLI
re-logs in and retries.

**MFA and keys:** TOTP is SHA-1, 6 digits, 30 s. Five wrong codes lock the admin, starting at
15 minutes and doubling per repeat up to 24 h. `azoa-node mfa reset <id>` returns an admin to
enrollment and revokes their keys and sessions; only root receives the new token.
`azoa-node keys add` (step-up, the new key proves possession) adds a second key.
`keys revoke` removes one.

**Revocation:**

- One session: `azoa-node sessions revoke <handle>`, or `logout` for your own.
- One admin: `admins suspend|revoke <id>` or `admins revoke-sessions <id>`. A role or status
  change ends that admin's sessions immediately.
- Root sessions: `azoa-node root revoke-sessions` is root-only. Admins cannot sign root out.
- To cut a root **key** off (lost laptop, or an owner who must end root access), remove it
  from `NodeAdmin__RootPublicKeys`, raise `NodeAdmin__RootKeyRevision`, and redeploy. Every
  root session ends; rolling the revision back disables root login.

**Audit:** every node-admin write is chained in `node_admin_audit` (an intent row before the
action, the outcome after) with `admin:<id>` / `root:<fp>`. So is every denial. The domain
audits (KYC control, governance, fee, treasury, action recovery) also name the real actor:
`legacy-operator`, `admin:<id>` or `root:<fp>`. Run `azoa-node audit verify` periodically. It
recomputes the chain and pins the last verified `(seq, hash)` locally, and alerts if the head
ever regresses. A database root can still rewrite the whole chain; the chain detects edits,
it does not prevent them. External signed checkpoints are deferred.

**Legacy coexistence:** the reserved operator's password session (§8.9) keeps every route it
had, and its behaviour is unchanged. The operator web console still uses it, and named admins
have no web console yet. Both principals can be active at once. Prefer named admins for
day-to-day work, and keep the legacy password in the owner's vault for the console.

**Platform operator accounts.** A platform operator is a named admin holding a single
operator role. Create one with
`azoa-node operator create --username carol --display-name "Carol" --role custody-operator`.
It is the same enrollment as `admins create` (token printed once, `enroll`, `activate`), but
the CLI refuses any role other than a platform operator role before calling the node, so this
command can never mint a `node-owner`. Whoever runs it still needs `admins.manage` and must hold
every permission the role grants (root always may).

**System custodial wallets.** Wallets the platform itself holds, created and managed by
custody operators at `/operator/custody` in the console, or through
`/api/operator/custody/*` (`azoa-node api ...`). Creating one answers
`CustodialAccounts__CustodyMode` first: on a node where custody is unavailable (the shipped
`Disabled` included) the answer is 409 `CUSTODY_DISABLED` and nothing is generated. The key
is stored like every custodial key (encrypted wallet row, rewrapped by key rotation, decrypted
only inside `IKeyCustodyService`). Every create, rename, archive and custodian transfer is
chained in `node_admin_audit` with the acting operator and the wallet id. No route signs or
spends from these wallets; spending stays on the treasury paths. Design:
`Services/Custody/AGENTS.md` §system-wallets.

**AI-operated service account.** `tools/azoa-node-mcp` is a stdio MCP server that lets an AI act as one named admin
(for example `ai-operator`, roles `operations` + `custody-operator`; create it with `azoa-node admins create`, enroll and
activate as above). It signs the same Ed25519 + TOTP login, re-logs in before writes so the 10-minute recent-login rule holds,
and offers typed tools (custody wallets, invitations, money reads and operator recovery, audit, a generic read limited to an
allow-list generated from `NodeAdminRoutePermissions.cs`). It has no generic write tool, every write needs a reason and is
logged locally as well as in the node audit as `admin:<id>`, and `money_recover` refuses without an explicit confirm. Key
and TOTP seed live outside the repo (`AZOA_NODE_ADMIN_KEY_FILE`, `AZOA_NODE_ADMIN_TOTP_FILE`), which makes the account
single-factor: grant it only roles you are content to have an unattended process hold, and revisit before real value. Setup and
registration: `tools/azoa-node-mcp/README.md`.

**Verify:** `azoa-node whoami` shows your principal and permissions. A `compliance` admin
gets 403 `PERMISSION_DENIED` on `PUT /api/node-governance/fee-schedule`. A root session gets
the same 403 there. `GET /api/node-governance/fee-audit` names `admin:<id>` for a governance
admin's change. `azoa-node audit verify` exits 0.

---

### 8.13 Invite-only onboarding

Production defaults to `Registration__Mode=InviteOnly`: password registration, first wallet sign-in and first OAuth sign-in
need an operator invitation (`Open` / `Closed` are the alternatives; `Registration__Enabled=false` always closes). Issue one from
the operator console (Invitations) or the CLI:

```text
azoa-node invite create --kind dapp-builder [--email a@b.c] [--display-name "Ada"] [--unverified] [--expires-in-hours 168] [--note "..."]
azoa-node invite create --kind node-admin --role <built-in role, not node-owner> [--email ...] [--display-name ...]
azoa-node invite list [--status pending|accepted|revoked|expired]
azoa-node invite revoke <id>
```

The link (`<Registration__Invitations__BaseUrl or Auth__FrontendBaseUrl>/invite#<token>`, the token in the URL fragment so it never reaches a server log) is shown once. `verified` is an explicit opt-in on `POST /api/operator/invitations` (absent means false; the CLI sends it, `--unverified` turns it off). A verified builder
invitation makes the invitee fully verified for value paths in every posture (never over an AML hold or a vendor rejection);
revoke it with `POST /api/operator/users/{userId}/invite-attestation/revoke`. A node-admin invitation creates a pending admin
that still completes TOTP enrolment and needs activation by a dominating admin (§8.12). Every grant and revoke is chained in
the node-admin audit. Design: `Services/PlatformInvitations/AGENTS.md`.

**Registering the `azoa-authenticator` mobile client (do not do this in production yet).** Clients are registered by the
operator with `POST /api/admin/oidc/clients` (recent operator session):

```json
{ "displayName": "AZOA Authenticator", "verifiedDomain": "<your domain>", "firstParty": true, "allowSignup": false,
  "confidential": false, "redirectUris": ["azoa-auth://oidc"] }
```

Two limits today: the client id is generated by the node (returned as `clientId`; it cannot be chosen as `azoa-authenticator`),
and redirect URIs must be `https` (or loopback `http` in Development), so the custom scheme `azoa-auth://oidc` is refused by
`OidcMembership.IsValidRedirect` / `OidcAuthorize.IsAcceptableRedirect`. Use an https app link or extend those two checks first.
OIDC access tokens are refused on the AZOA API routes; enrolment and KYC calls use the password session token.

## 9. Cross-links

- **`RUNBOOK.md`** — local stack control (`dev-up`/`dev-down`), the Railway
  production deploy (WebAPI image + separate SurrealDB service, entrypoint
  migration behavior), and diagnostics.
- **`GO-TO-PROD.md`** — the production-readiness gate checklist and full config /
  secret list (note: its DB sections predate the SurrealDB cutover — use this
  guide for data-engine setup).
- **`GUARDIAN-SET-SETUP.md`** — Wormhole Guardian-set trust-root setup +
  two-source verification, required for testnet/mainnet bridge value flow.
- **`RESIDUAL-RISK-RUNBOOK.md`** — operator runbook: exactly-once guarantees,
  reconciliation, stuck-bridge ops, manual-intervention gates.
- **`DEVELOPMENT.md`** — developer setup, `dev-up` variants,
  bring-your-own-SurrealDB / host-run variants, troubleshooting.
