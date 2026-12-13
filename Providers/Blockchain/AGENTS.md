# Providers/Blockchain — agent notes

Directory-level rationale for the blockchain providers. Terse one-line doc-comments
live in the code; the "why" and cross-cutting seams live here.

## Â§atomic-group-observation

`IAtomicTransferGroupObservationModule` is an evidence-only capability. Its
Algorand implementation uses Indexer records as the authority for a confirmed
two-leg group and validates every immutable field: transaction id, group id,
sender, ASA, recipient, amount, and the absence of close-to, clawback, and rekey
fields. Before any HTTP request, the Algorand adapter requires canonical
uppercase base32 transaction digests, canonical 32-byte base64 group digests,
and a positive invariant-culture ASA id. Both legs must have the same positive
confirmed round. If Indexer has
not indexed a leg, Algod can only classify it as pending, unseen, or pool
rejected; it can never upgrade that leg to confirmed. Observation performs no
persistence, signing, broadcast, settlement transition, or ownership mutation.

The capability also accepts `AtomicTransferGroupObservationEvidence` for a
durable receipt-driven reconciler. This is a secret-free projection of the same
facts needed for observation (chain/network, asset, source, destinations,
amounts, group and transaction ids); it deliberately has no signing context or
wallet material. The original request overload remains for direct callers and
first validates into this evidence type. A provider must treat both overloads as
identical read-only evidence paths.

## Â§network-instance-isolation

`IBlockchainProvider.Initialize` mutates a provider's network client and active
network. Therefore a registered provider is never a singleton instance shared by
network cache keys. `BlockchainProviderFactory` receives
`BlockchainProviderRegistration` creators, creates one fresh provider for each
canonical `(chainType, network)` pair, and initializes it exactly once through a
`Lazy` cache. Production DI registers the concrete providers as transient and
hands creators to the singleton factory; consumers resolve only through
`IBlockchainProviderFactory` and must not call `Initialize` themselves.

All shipped providers inherit `BaseBlockchainProvider`: constructors allocate no
network clients, factory binding constructs those resources exactly once, and a
factory-bound instance rejects later public `Initialize` calls. A standalone
provider may initialize itself lazily for a direct unit test or local tool, but a
factory registration must return it still unbound. Third-party implementations
that bypass the base class remain responsible for honoring the interface contract.
The factory rejects undefined `ChainNetwork` values and disabled live networks
before invoking a registration creator; simulated mode is the intentional
network-free exception.

This is a settlement precondition: network-specific treasury routing and any
future fee settlement may rely on a returned provider remaining bound to the
requested chain/network. The factory tests exercise concurrent real Solana
resolution and assert that resolving Testnet cannot retarget the cached Devnet
provider.

## §bridge — capability modules, not a boolean

### The seam

There are no bridge primitives on `IBlockchainProvider` and no `SupportsBridging` property.
Capability is expressed by implementing a module that `TryGetModule` resolves at runtime:

- `IBridgeSourceLeg` — `LockAsync`, `ReleaseAsync`
- `IBridgeTargetLeg` — `MintWrappedAsync`, `BurnWrappedAsync`

**Absence IS the fail-closed refusal, structurally.** A chain that cannot bridge does not
implement the module, so there is no method to call, no refusal body that could regress into a
fabricated `Ok`, and no boolean that could be set true by mistake. This is strictly stronger
than the boolean it replaced, and it can express a direction asymmetry the boolean could not:
Algorand is a proven SOURCE and deliberately not a target.

The orchestrator (`Services/CrossChainBridgeService.cs`) resolves two legs plus one
`IBridgeProtocol<TProof>` and runs a single lifecycle; it contains no chain name in any
decision. See `Services/AGENTS.md` §bridge.

### Verification path (there is exactly one)

Cross-chain proof / VAA verification is **not** a provider method. `IBlockchainProvider`
deliberately has **no `VerifyBridgeProofAsync`** — it was removed in B2 because the provider
overrides returned `true` unconditionally (an always-true verifier that lies). Verification
belongs to the PROTOCOL:

    Services/Bridge/WormholeProtocol.cs → Services/WormholeAdapter.cs
        → Services/Wormhole/Secp256k1VaaSignatureVerifier.cs

`WormholeProtocol` is the only seam the orchestrator can reach verification through; the
adapter is its Guardian-API transport and the single hardened guardian-quorum implementation,
which stays fail-closed and unconditional. Do **not** reintroduce a provider-level verifier. No
always-true boolean may exist on a verification path anywhere in the tree.

**Unconditional means unconditional: there is no configuration key.** The
`Blockchain:Wormhole:RequireFullSignatureVerification` escape hatch was REMOVED. It defaulted to
fail-closed, but it was a switch that turned off the guardian-quorum check authorising a wrapped
mint on the target chain, and no such switch may exist on a value path. `WormholeConfig` now
carries no boolean at all, and `WormholeAdapterTests` pins both halves: a structurally perfect VAA
still fails closed without a registered `IVaaSignatureVerifier`, and no combination of
configuration produces a structural-only acceptance.

### Real broadcast vs absent capability

A leg implementation MUST either broadcast a real transaction and return the real tx id, or
fail loud. A fabricated-success `Ok(op-id)` on a value path is forbidden (it makes the bridge
record value that never moved). `BridgeLock` carries an explicit `PendingConfirmation` flag so
"broadcast but unconfirmed" can never be read as settled.

- **Algorand — SOURCE leg, real and proven.** Lock and release broadcast real signed
  transactions and prove vault control, vault balance, and recipient opt-in against chain state
  before signing. No target leg: no canonical platform-controlled wrapped ASA lifecycle exists.
  See `Algorand/AGENTS.md`.
- **Solana — no legs.** `SolanaTransactionSigner` is genuinely complete; what is missing is the
  provider-side SPL build→submit pipeline and a reviewed bridge lifecycle on top of it. The
  refusal is never a signer problem, and `SolanaProviderSplPipelineTests` pins that by
  asserting the real `ISolanaSPLModule` is still present alongside the absent bridge legs.
- **Ethereum — no legs.** Same shape: the EIP-1559 value pipeline and its signer are real; the
  bridge lifecycle is unbuilt.
- **Simulated — both legs.** The explicitly synthetic provider is the only one that implements
  source and target, and every identifier it returns carries the reserved `sim:` marker.

### Solana canonical-byte contract (coordination with the B1 signer worker)

`ITransactionSigner.Sign(byte[] canonicalTxn, SigningKeyMaterial key)` is chain-agnostic:
the **provider** owns producing `canonicalTxn`; the **signer** owns the Ed25519 signature
over exactly those bytes. For Solana the contract this side assumes (and any real Solana
provider pipeline MUST produce) is:

- `canonicalTxn` = the **serialized Solana message** (NOT a full transaction, NOT base64):
  the wire-format message = `[header (3 bytes)][account keys][recent blockhash (32 bytes)]
  [compiled instructions]`, serialized with the standard short-vec (compact-u16) length
  prefixes, exactly the byte sequence a Solana validator hashes and that clients sign.
- The signer returns the **fully-assembled submittable wire transaction** —
  `[compact-u16 signature count][64-byte Ed25519 signatures...][message bytes]`,
  produced by `Transaction.Populate(message, [signature]).Serialize()`. The provider
  does **NOT** reassemble anything: it base64/base58-encodes the returned bytes as-is
  and submits them straight to the RPC `sendTransaction` boundary.
- The signing key is the fee-payer / first required signer; the provider MUST place that
  pubkey first in the message account-keys so signature order matches. The signer
  fails closed if `Message.AccountKeys[0]` is not the signing key's public key.

Until a real Solana pipeline is built to this contract, Solana implements no bridge leg.

### Conformance (FR-6) — the gate a route passes before it is enabled

`tests/AZOA.WebAPI.Tests/Conformance/` is a shared, provider-agnostic battery that EVERY concrete
`IBlockchainProvider` in this assembly is run through. Enrollment is by reflection: adding a
provider class enrolls it, and a provider the harness cannot construct fails by name. There is no
opt-in and no opt-out, which is the point — a chain added later inherits the whole battery instead
of relying on someone remembering to copy the tests.

It certifies eight invariants this codebase has actually violated: no fabricated success, unknown
is never Confirmed (including the vacuous-null trap), non-retrying broadcast, confirm-timeout is a
pending marker rather than a failure, per-user signing never falls back to a platform key, amounts
round-trip past the old `ulong` ceiling, capability honesty, and fail-closed errors that name the
real cause.

It does NOT duplicate the per-chain pipeline suites (`Signing/AlgorandProviderTransactTests.cs`,
`SolanaProviderSplPipelineTests.cs`, `EthereumProviderPipelineTests.cs`, `BridgePrimitivesTests.cs`).
Those drive real build→sign→submit→confirm pipelines against chain-specific stubs and remain the
decisive evidence for anything that needs a blockhash, a nonce or suggested params. Where the
shared battery cannot reach such a state, that is recorded as a declared verdict with the suite
that carries the proof — never a silent skip. See `tests/AZOA.WebAPI.Tests/Conformance/AGENTS.md`
for the enrollment mechanism and the exemption policy; `Certification_report` prints the matrix.

### Security invariants (reviewer checklist)
- No fabricated-success return on any lock/burn/mint/release value path.
- A chain without a reviewed lifecycle implements NO leg — never a leg with a refusal body.
- No always-true verifier anywhere (provider-level verify removed; the protocol path is the
  only verifier and is fail-closed).
- Missing signer/config ⇒ explicit error, never a silent fake-Ok.
- Real tx hash (from `BuildSignSubmitAsync`) is returned on success, not a synthetic op-id.
- No double-broadcast: broadcast step is non-retrying; confirm-timeout ⇒ pending marker.
- Preconditions the chain enforces (opt-in, full-supply-for-destroy, vault control) are READ
  from chain state, never assumed.

## §value-rail-factory — registering a rail that is not a chain (D9)

`IBlockchainProviderFactory` now extends `IValueRailProviderFactory`. The split exists
because the chain-typed factory made a non-chain rail **type-impossible** to register:
registration was `Func<IBlockchainProvider>`, resolution returned `IBlockchainProvider`, and
`ResolveEnabledNetworkConfig` demanded a `ChainNetwork`. A fiat rail is not a chain provider
and has no Devnet.

Both blockers are gone:

- `ValueRailProviderRegistration(railId, Func<IValueRailProvider>, resolveEndpoint)` registers
  any rail. `BlockchainProviderRegistration(chainType, Func<IBlockchainProvider>)` is a
  subclass with `IsChainRail = true` and no endpoint resolver — every existing call site is
  source-compatible, since `Func<T>` is covariant in `T`.
- A chain rail resolves its endpoint from `Blockchain:Chains` exactly as before. A non-chain
  rail brings its OWN `RailEnvironment -> BlockchainNetworkConfig?` resolver, because that
  config section is keyed Devnet/Testnet/Mainnet. Returning null for an environment means
  "disabled for this rail".

`GetProvider(chainType, ChainNetwork)` still returns `IBlockchainProvider` and throws a clear
error naming `IValueRailProvider` if asked for a rail that is not a chain. Instances are
cached per (rail, environment **name**) rather than per `ChainNetwork`, so a rail whose
environments are not chain networks still gets one independent instance per environment.

Binding order in `CreateInitializedProvider` is narrowest-first: `BaseBlockchainProvider` gets
the factory-only entry point that also marks the instance non-rebindable; any other chain
provider gets the chain-shaped `Initialize`; only a rail that is not a chain gets
`InitializeRail`.

Simulated mode redirects only CHAIN rails to `SimulatedBlockchainProvider`. A non-chain rail
is left alone: a simulated blockchain is not a stand-in for a payment processor, and treating
it as one would fake money.

`GuardAgainstUnregisteredEnabledChains` is unchanged and must stay that way. It reads
`Blockchain:Chains` DIRECTLY and diffs against the registered chain types, deliberately not
via `GetAllEnabledProviders`, which silently skips unregistered chains and would make the
exact defect the guard exists to catch invisible. Its registered-chain list in `Program.cs`
(`registeredBlockchainChainTypes`) must stay in sync with the registration array beneath it;
`ValueRailSeamTests` asserts both directions against the real shipped `appsettings.json`.

`BlockchainProviderNotFoundException` now derives from `ValueRailProviderNotFoundException`,
so every existing `catch` keeps working.

## §client-signed transfers (D-3, round 4)

`ClientSigning/IClientSignedTransferModule` is implemented by Algorand, Ethereum and Solana
(`*Provider.ClientSigning.cs`). Plans are built by the same code paths custody uses (Solana shares
`PlanValueMessageAsync` with `PrepareValueTransferAsync`), never signed or sent at plan time, and every module re-derives
the plan from its recovery fields before trusting it. See `Services/Blockchain/AGENTS.md` §client-signed operations.

- **Ethereum nonces (RV-L5-01/-05).** A plan reserves its own signer nonce in `ethereum_preparation` (see
  `Ethereum/AGENTS.md` §client-signed nonces); submit and every hash attribution re-prove that reservation.
- **Solana absence (RV-L5-02).** `Expired` comes only from a complete finalized-ancestry scan (the reviewed WTT
  `ScanWttMessageHistoryAsync`) that starts at the first finalized block past the blockhash's last valid height and walks
  parent links to the plan's context slot, 32 blocks per reconcile pass, resuming from the cursor the observation returns
  (`ClientSigningObservation.EvidenceJson`, persisted by the service). A null signature status or a short
  `getSignaturesForAddress` page proves nothing. A node without that ledger history yields `Unproven`, which parks the
  row for an operator and never settles it.

## §module activation (D-7, round 4)

Algorand declares `IDexTransactionModule` and `IExchangeTransactionModule`; Ethereum and Solana declare
`IDexTransactionModule`; Simulated declares `IExchangeTransactionModule` (§simulated-exchange). Declaration is not activation: each provider re-maps `IBlockchainProvider.TryGetModule<T>`
through `ChainModuleActivation`, which advertises a DEX or exchange module only where
`{Dex|Exchange}:Activation:{Chain}:{Network}` is explicitly `true` (`BlockchainProviderFactory.TryGetModule` delegates to
the provider so the pin applies on every path). `appsettings.Development.json` turns the devnet pins on for fixtures;
production stays off until that chain's protocol fixture passes in the sweep; anything still off at the end goes to
`deferred.md`.

- **Admission only (RV-L5-11).** A pin gates new admissions (DEX quotes, the swap node's admission check, capability
  discovery). Work already admitted resolves its module through `DexModuleResolver.ResolveForExisting` /
  `ChainModuleActivation.TryGetUngated`, so turning a pin off never strands in-flight recovery, stage progress or cleanup.
- **Deployed hosts fail closed.** The Dockerfile pins `ASPNETCORE_ENVIRONMENT=Production`, but a Railway service variable
  can override it, and a deployment running as Development would inherit the development pins. `HostHonoursPins` therefore
  ignores every pin (and `Wtt:Enabled`) on a host carrying Railway's injected `RAILWAY_PROJECT_ID`/`RAILWAY_ENVIRONMENT_ID`
  unless `AZOA:Activation:DeployedHostAcknowledged=true` is also set there explicitly.

## §rpc-http-clients (D9, round 4)

`ChainRpcHttp.Create` builds every chain RPC client: an explicit handler (unit tests) wins, then the host's
`IHttpClientFactory` named client `chain-rpc:{chain}` (production constructors take the factory), else a bare client.
Fake-RPC flows configure the named client instead of reflection. Never put a node URL (it can embed a provider API key)
into a result, log message or chain-info dictionary — `GetChainInfoAsync` no longer returns `rpcEndpoint`.
`ChainRpcHttp.AddChainRpcClients` registers every `chain-rpc:{chain}` client with `RemoveAllLoggers()` (the factory's
default handler logs request URIs at Information, which would print QuickNode-style `/TOKEN/` paths, RV-L5-10), and any
log line that names a node uses `ChainRpcHttp.LogSafeEndpoint` (scheme, host and port only).

## §broadcast-outcome — a failed broadcast POST is not a failed transaction (RV-L3 H1, round 4)

`AlgorandProvider.BuildSignSubmitCoreAsync` signs, then POSTs `/v2/transactions` once (never retried:
`RetrySafety.Broadcast`). The POST can fail AFTER algod accepted the bytes (timeout, reset, 5xx), so the
outcome is classified, not assumed:

- **Algod answered 4xx (not 408)** → the pool refused this exact txid; nothing can land. Definitive error
  (`IsDefinitiveBroadcastRefusal`). A caller may retry under a new key.
- **Anything else** (exception, 5xx, 408) → outcome unknown. The provider polls
  `/v2/transactions/pending/{txid}` like any submit: confirmed → success; pool error → definitive error;
  not seen in the poll window → the ordinary `PendingConfirmation` success carrying the txid (callers see
  `OperationStatus.PendingConfirmationMarker` and record "pending + TxHash", reconciled from chain truth).
  A cancelled request returns the same pending result without polling.

Callers on value-moving paths (fiat collect, reversal clawbacks) treat a provider ERROR as definitive only
when it lacks `OperationStatus.OutcomeUnknownMarker` ("reconcile against chain truth" — the phrase every
provider's unacknowledged-broadcast error carries); with it, the move is recorded ambiguous with the txid
the message names (`OperationStatus.TransactionIdIn`) and parks. Other Algorand broadcast sites (atomic
groups, recipient preparation) and Solana still return the outcome-unknown error rather than the pending
result; their callers must keep honouring the marker.

**Ethereum idempotent re-submit (P6-23).** `EthereumProvider.SubmitPreparationAsync` re-broadcasts the stored
signed wire, so a second submit after the first was mined draws a JSON-RPC refusal (Hardhat `[-32000] Nonce too
low`, geth `already known`). On any JSON-RPC error it reads `eth_getTransactionByHash` for the stored
`TransactionId` (already proven equal to keccak(wire)) and returns quietly ONLY when the node answers a transaction
object with that hash, the prepared sender and the prepared nonce (`NodeHoldsPreparedTransactionAsync`). The error
text is never interpreted. A null answer (the nonce went to a different transaction, or the broadcast was genuinely
lost), a lookup error or exception, or any field mismatch keeps the old `requires reconciliation` throw. Returning
means "submitted", not "landed": confirmation still comes only from `ObservePreparationAsync`'s receipt and finality
checks. Transport failures (non-2xx, timeout) still throw before this branch and are replayed by recovery.

## §simulated-recipient-preparation

`SimulatedBlockchainProvider.RecipientPreparation.cs` implements `IRecipientPreparationModule` so the
`IssueUnits` path (the fiat on-ramp settlement) can run on `Blockchain:Mode=Simulated`. Without it
`CustodialRecipientPreparer` refused every issuance ("not supported on rail Simulated") before any draw.
The in-process ledger has no account minimum or opt-in, so readiness is always `CanReceive` with shortfall
`"0"`; `PrepareRecipientForAssetAsync` is therefore unreachable and refuses rather than fabricating a receipt.

## §simulated-exchange

`SimulatedBlockchainProvider.Exchange.cs` implements `IExchangeTransactionModule` so `Blockchain:Mode=Simulated` can run
the W5.1 reserve exchange (`ReserveExchangeManager` → `ExchangeHoldSourceService`). Without it the D-7 check
(`ReserveExchangeManager.ExchangeDeclared`) refused every exchange and quote with `RAIL_UNAVAILABLE`.

- **Gated like Algorand.** Exchange is a D-7 module, so `SimulatedBlockchainProvider.ModuleActivation.cs` re-maps
  `IBlockchainProvider.TryGetModule<T>` through `ChainModuleActivation.TryGetGated`; only
  `Exchange:Activation:Simulated:Devnet=true` (set in `appsettings.Development.json`) advertises it. Production never
  runs Simulated mode (boot guard), and a Railway host ignores the pin without the deployed-host acknowledgement.
- **Same intent contract, sim addresses.** Validation mirrors `AlgorandProvider.ValidExchangeIntent` (roles, swap:sign
  scope, ≤16 members) but requires `sim:` addresses and protocol identity `sim:<network>`.
- **Stateless, deterministic preparation.** Preparation id is a domain-separated hash of chain/network/source/generation;
  group id `sim:group:` and per-member `sim:tx:` ids also bind the intent hash; member count mirrors the Algorand group
  (readiness, legs, fee payer). Nothing is signed (no-signer provider); submit/observe re-derive and refuse any other candidate.
- **Atomic.** `Submit` computes every member's delta first, then applies the whole group once under one lock keyed by
  preparation id — both legs or neither. Balances are not checked (consistent with sim transfers). Observe is `Unknown`
  until submitted, then `Confirmed` at finalized position `1`; there is no validity window, so never `ExpiredAbsent`.
  The first call therefore ends `Submitted` (SETTLEMENT_PENDING); the caller's retry or the reconciliation worker
  completes it. The submission set is in-process; after a restart observation is `Unknown` and the saved group is re-applied.

## §genesis-replay-key

Platform genesis must not mint twice. `FungibleCreationIntent.ReplayKeyHex` (64 lowercase hex = 32 bytes, optional) is a
chain-neutral replay-window guard the caller derives with `FungibleCreationIdentity.GenesisReplayKeyHex(chain, network, platformTokenId)`
= SHA-256(`azoa-genesis|<chain>|<network>|<platformTokenId>`). Per-network keying stops a discarded op and its replacement
from both landing inside one network's window. **It is a bounded guard, not an exactly-once guarantee.**

- **Algorand lease semantics.** The key becomes the transaction `Lease`. Algod rejects a second transaction with the same
  sender+lease only until the first one's `LastValid` (FirstValid+1000, about 1000 rounds, roughly 47 minutes). After that the
  lease is free and a replacement can land. Exactly-once therefore needs durable dedupe in the service lane: the fence row,
  plus `FindFungibleCreationByReplayKeyAsync` (indexer scan of the creator's acfg transactions for a matching lease) and the
  `IntentHash` note, run before any re-prepare.
- **Overlap is non-terminal.** Submit throws `FungibleCreationLeaseInUseException` when algod answers "overlapping lease": the
  original may still confirm, so wait out the window, then observe or look up by replay key. It is never a creation failure.
- **Lookup verdicts.** `FindFungibleCreationByReplayKeyAsync(intent, priorLastValid)` returns `Confirmed` (asset id and tx id) on a
  lease match. With no match it never trusts an empty page: `Absent` only when the indexer's `current-round` is past the prior
  op's `LastValid` (it can no longer land); `Pending` while the indexer is at or before it (indexer lag); `NeedsOperator`
  when no `priorLastValid` is supplied, the 20-page limit or a malformed continuation stops the scan, or algod or the indexer
  fails (the failure text is in `EvidenceJson`; nothing is thrown). Treat `NeedsOperator` as never-absent.
- **A key match must also match the asset.** The scan returns `Confirmed` only when the receipt's asset params equal the intent
  (creator, total, decimals, names, roles; `FungibleAssetParamsMatch`). A lease match that created a different asset is
  `NeedsOperator` with the receipt as evidence, never "found".
- **Prior bound.** `PreparedFungibleCreation.ValidUntilPosition` (Algorand `LastValid`, set at prepare; null on legacy rows) is
  what the service passes as `priorLastValid` (see Services/Fungible/AGENTS.md §genesis-single-confirm).
- **Legacy unleased ops.** An intent without a replay key (for example a pending mainnet op prepared before leases existed) is
  matched by its `IntentHash` note instead, since the note already carries it.

| Chain | Native primitive | Replay window | Status |
|---|---|---|---|
| Algorand | transaction `Lease` | until `LastValid` (about 1000 rounds) | implemented in `AlgorandProvider.Fungible.cs` and `AlgorandProvider.FungibleSimulation.cs` |
| Solana | deterministic mint address from a PDA seed built from the key | permanent: the account can exist only once | not implemented; no `IFungibleCreationModule` yet |
| Ethereum | CREATE2 salt derived from the key | permanent per deployer and init code; a nonce reservation only lasts until used | not implemented; no `IFungibleCreationModule` yet |
| Simulated | none (preparation id is already deterministic) | n/a; lookup always reports `Absent` | key validated, otherwise ignored |

`MaxNetworkFeeBaseUnits` (optional, base-unit text) is the neutral fee cap: a provider refuses to quote, prepare or simulate when
its computed native fee exceeds it. Each module declares its genesis cap as `IFungibleCreationModule.GenesisMaxNetworkFeeBaseUnits`
(Algorand `"1000"` micro-ALGO, Simulated `"0"`) and `ReserveFungibleTokenMinter` stamps it, with the replay key, on every new genesis intent. Both fields serialize only when set, so
existing intents keep their `IntentHash`.

`SimulateFungibleCreationAsync` returns a `FungibleCreationPreview` (outcome, fee, provider-supplied reserved balance, validity
position and approximate UTC, exact asset fields). Algorand posts a msgpack `SimulateRequest` with `allow-empty-signatures` to
`/v2/transactions/simulate` and reads `txn-groups[0].failure-message`; transport and HTTP failures are returned in the preview, not
thrown. Simulated always succeeds at zero cost.

## §simulated-fungible-creation

`SimulatedBlockchainProvider` implements `IFungibleCreationModule` (`SimulatedBlockchainProvider.Fungible.cs`) so
`Blockchain:Mode=Simulated` can run a project-token genesis without a chain. Discovery is the base `this is T`
`TryGetModule`; fungible creation is not a D-7 gated module, so no activation pin is needed.

- **Stateless, deterministic preparation.** Quote is zero-cost in `SIM` (fee and minimum balance `"0"`), protocol
  identity `sim:<network>`. Preparation id is `FungibleCreationIdentity.PreparationId(intent)`; the tx id is
  `sim:tx:` + digest of it; the "signed wire" is a marked placeholder. Re-preparing yields the same candidate,
  so no journal row is needed; submit/observe re-derive and refuse any candidate that differs.
- **Pending until submitted.** Observe returns `Pending` until `Submit` records the preparation id, then
  `Confirmed` with a positive 63-bit ASA-shaped asset id derived from the preparation id and fixed evidence JSON
  (no timestamps), so repeat observation is identical. This mirrors real-chain semantics and exercises the
  lifecycle's rebroadcast path: `continue` ends at `Submitted`; the next `refresh` (or the 20 s recovery worker)
  confirms and completes. The submission set is in-process like the balance ledger; after a restart the
  lifecycle simply re-submits.
- The asset id is numeric rather than `sim:`-prefixed so it stays shape-compatible with ASA ids (and safe inside
  derived record ids); simulated rows stay partitioned by `ChainType = "Simulated"` and the `sim:` protocol identity.

## §simulated-nft

`SimulatedBlockchainProvider.Nft.cs` implements `INftTransactionModule` so `Blockchain:Mode=Simulated` can run the NFT
lifecycle (`NftLifecycleService`), and with it the workflow Grant node. Without it every mint refused with "This chain
does not offer a verified NFT lifecycle".

- **Not gated.** NFT modules are not D-7 modules on any chain (`ChainModuleActivation.TryGetGated` passes them through),
  so the simulated one carries no activation pin. What it needs instead is a `NftFees:Policies` entry for
  `Simulated`/`Devnet` (zero fees, revision 1): `appsettings.Development.json` carries it; the IntegrationTest
  environment does not load that file, so `ArdanovaSimulatedFactory` sets the same entry in memory.
- **Same intent contract, sim addresses.** Validation is `NftTransactionAuthorization.IsValid` plus `sim:` signer,
  recipient and actor addresses, protocol identity `sim:<network>`, contract identity `sim:nft` (the analogue of
  Algorand's `"ASA"`), currency `SIM` with 0 decimals.
- **What stays refused.** Soulbound credentials (`CredentialAuthorityAddress` is null, so the intent factory refuses:
  there is no simulated credential authority or clawback), the `Accept`/`Deliver`/`Revoke` stages that only those
  credentials reach, protocol cost quotes, and any non-zero fee (a simulated rail must not pretend to collect one).
  Supported stages: `Create`, `Transfer`, `ReturnForBurn`, `Burn`.
- **Stateless, deterministic preparation.** The tx id is `sim:tx:` + digest of the preparation key and the canonical
  intent hash; the "signed wire" is a marked placeholder; re-preparing yields the same candidate and submit/observe
  re-derive it and refuse any other. `Create` mints a positive 63-bit asset id derived from the lifecycle id.
- **Effects apply once, under one lock.** `Submit` records one outcome per tx id. A stage whose precondition fails
  (asset unknown or burned, signer not the current owner, asset id already minted) is recorded as `FailedOnChain`,
  never thrown. Observe is `Unseen` until submitted (the lifecycle's cue to submit), then `Confirmed`/`FailedOnChain`.
- **In-process ledger.** Holdings live in memory like the balance ledger; after a restart `ReadNftOwnershipAsync`
  reports the asset absent, so transfer/burn of a pre-restart asset refuses ("ownership could not be proven") rather
  than trusting the database row.

## §indexer-txid — a txid lookup is decided by its transactions, not its next-token

A `/v2/transactions?txid=` page is complete once it returns the transaction: real indexers (algonode) attach a non-empty `next-token` even then, so only an EMPTY page with a continuation is inconclusive (`Algorand/AlgorandIndexerTxidLookup.cs`); list queries (`address=`, `application-id=`) still treat any `next-token` as incomplete. An algod 400 "transaction already in ledger" on re-broadcast means "already submitted, go observe" (`Algorand/AlgodSubmission.cs`), never a retryable failure. Found on testnet genesis 2026-12-05 (asset 778954680).

## §simulated-rail

`Blockchain:SimulatedRail:Enabled` (default off) runs the Simulated chain as an **additional** rail on a Live node, so a
test tenant can generate synthetic wallets, fungibles, mint/transfer/burn, allocations and NFTs while Algorand testnet
keeps its live provider. `Blockchain:Mode=Simulated` keeps its global meaning; the switch is ignored there.

- **Per-chain routing.** `BlockchainProviderFactory.GetRailProvider` sends only a request naming `Simulated` to
  `SimulatedBlockchainProvider`; every other chain resolves as before. On a Live node a `Blockchain:Chains` Simulated
  entry no longer routes on its own: the rail gate is the only door, and the rail never binds Mainnet.
- **One posture definition.** `SimulatedRail.Evaluate` = switch AND `OperatorAttestationPosture.Evaluate(...).Allowed`
  (refused on mainnet default network or an enabled mainnet endpoint, live fiat, a live commerce key, real-value
  bridging, unreadable config). It is checked at boot (`SimulatedRail.GuardStartup` in `Program.cs`, independent of
  `ASPNETCORE_ENVIRONMENT`, because an environment rename silently disables `IsProduction()` guards) and on every factory call before the provider cache,
  so a posture flip refuses at use (`SimulatedRailUnavailableException`, codes `SIMULATED_RAIL_DISABLED` /
  `SIMULATED_RAIL_REAL_VALUE_POSTURE`). `WalletManager` asks the same `SimulatedRail.RefusalFor`.
- **Custody.** No special case: Platform custody is available on a Live node, and `WalletKeyService` mints the
  Simulated keypair onto the same encrypted `wallet` row (rotation rewraps it). System custodial wallets accept
  `chain: "simulated"` through the same `WalletManager.MintSystemWalletAsync` gate.
- **Isolation** (`SimulatedRail.CrossRailRefusal`, code `SIMULATED_RAIL_CROSS_RAIL`): the bridge refuses a Simulated leg
  paired with any other leg. Platform-token genesis refuses chain `Simulated` unless the node's default rail is
  simulated: there is one platform unit per network and fiat on-ramp issuance, off-ramp payouts and reserve exchange
  all follow its chain, so keeping it off the rail keeps fiat and reserves off it. Reserve exchange is single-chain
  (wallet, reserve ledger and platform asset must share the chain), and the Simulated provider has no DEX module, so
  no swap reaches it. Every simulated address/tx keeps the `sim:` prefix and responses carry the chain.
- **Not on the rail (yet).** Reserve exchange and the atomic exchange group need a platform unit on the Simulated
  chain, which the one-unit-per-network model forbids beside a live genesis. Trigger: per-chain platform units.
- **Durability.** The ledger, fungible submission set and NFT holdings are in-process. After a restart DB rows
  (wallets, token records, operations) persist and stay usable, balances read `0`, NFT ownership reads absent (so
  transfer/burn of a pre-restart NFT refuses), and a fungible creation re-submits. The `simulated-rail` health entry
  states the ledger start time. More than one API replica would give each its own ledger; run one.
- **Health.** `simulated-rail` (tag `blockchain`, not `ready`): Healthy when off or served; Degraded when switched on
  but refused, never Healthy.
- **Review fixes (2026-12-05).** The posture is `Services/Posture/RealValuePosture` (strict: an enabled mainnet section
  arms even without a URL; attestation alone keeps the URL leniency, KYC simulation keeps its own rule - see
  `Services/Posture/AGENTS.md`). `GetAllEnabledProviders` skips a Simulated `Blockchain:Chains` entry unless the
  node serves the rail, and binds it Testnet/Devnet only, so DEX description and bridge routes never throw. Lookups
  trim chain names. Simulated mints (`MintAsync`, per destination account) and Simulated wallet mints (per user;
  system wallets share one partition) are limited by `SimulatedRailRateLimiter`
  (`Blockchain:SimulatedRail:RateLimit:PermitsPerMinute`, default 30, `SIMULATED_RAIL_RATE_LIMITED`; off in global
  Simulated mode). Responses carry `simulated` (wallet, system wallet, allocation, fungible creation, NFT lifecycle,
  portfolio, analytics entries/positions, treasury destination); positions are per chain and asset, so sim amounts
  never join a live total. Reconciliation: `GetTransactionStatusAsync` is stateless for `sim:tx:` ids, so rows from a
  previous process reconcile Completed after a restart instead of failing or flagging; the exchange reconciler is
  unreachable on the rail (no simulated platform unit).
