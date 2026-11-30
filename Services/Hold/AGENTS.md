# `Services/Hold` — durable custody commands (D14 / W3.4, B2)

A hold is units committed for a named person and parked where nobody can spend them until a
stated time has passed. Every change to a hold is a **durable command**. The command is
admitted under the caller's actual authority, its accounting is committed atomically with an
immutable receipt, and any value that moves on a rail goes through exact saved wire. There is no
legacy `PlatformHoldService`, `HoldController`, sweep worker or separate reserve-draw writer any
more. Their callers were migrated in round 3 (B3-09).

## §holding-account — why the holding account is the reserve account

A separately derived "holding wallet" cannot satisfy the custodial recipient guard: acceptance
needs the recipient's own key, and a platform context there would mean the node accepted on a
person's behalf. So the holding account **is** the platform reserve account. It already holds
every asset this node creates, and `ReserveDrawKind.Hold` models units committed but not yet
gone. A reserve-backed `Open` is refused unless the exact network/protocol reserve ledger row
exists (`SurrealHoldCommandStore.CommitLocalAsync`). An asset the reserve never registered is one
the holding account may not be able to receive.

## §command-model — local accounting versus rail movement

- **Local commands** (`Open`, `Refund`, `ReleaseIntoHold`) are calculated by
  `HoldLocalCommandPlan` and `HoldReserveMutationPlan`, which are pure. The store then writes the
  liability, the partition counters, the command and the immutable receipt in **one**
  transaction. Replaying the same request key returns the saved receipt, even after authority
  is lost.
- **Rail commands** (release out, funder in) save a rail plan. `HoldRailExecutor` separates
  interactive preparation from restricted recovery, and recovery may only observe or rebroadcast
  bytes already submitted. Accounting projects only from finalized evidence of the exact saved
  wire (`HoldRailCompletionPlan`).
- Actual recipient acceptance is its own stage. It has its own request identity, authority and
  signed bytes. Transfer consent cannot manufacture it, and timers never synthesize it.

## §chained-holds — `ReleaseIntoHold` and the window rule

A child window may never end earlier than its parent's. Otherwise a chain of instant holds would
be a way out of the funder's window. The child inherits the parent's partition commitment
(`InheritsReserveCommitment`), so exactly one row in a chain performs the terminal draw. A parent
cannot refund after its child has committed.

## §purchased-liabilities — economic sources settle only through their source

A liability with `EconomicSourceId` (opened by an exchange purchase) was paid for by the
participant. `HoldLocalCommandPlan` therefore refuses ordinary local `Refund` and
`ReleaseIntoHold` for it (B3-04). Only three things can settle it:

1. the original exchange source: settlement, or compensation once absence is proved;
2. a release to its beneficiary, including the exact purchase mandate fenced by
   `HoldReleaseExchangeFence`;
3. an exact fiat reversal recovery (`Services/Fiat/Reversal` §provenance).

The store's local transition `WHERE` repeats `EconomicSourceId == null`, so a racing source
commitment cannot slip in between the read and the write.

## §mandates — automatic release

`HoldReleaseMandateService` persists the server-produced disclosure before explicit owner
acceptance, and its worker drives releases through the same `HoldRailExecutor`. It can never
obtain recipient acceptance or start a new transaction generation. Two closing rules keep a
mandate from outliving the liability it serves:

- A local `Refund` or `ReleaseIntoHold` of a hold with an Active mandate cancels that mandate and
  clears `ActiveReleaseMandateId` in the same transaction. The transition `WHERE` pins the
  mandate pointer that was read.
- A rail completion that leaves a *different* Active mandate behind cancels it atomically
  (`SurrealHoldCommandStore.Completion`).

Owners manage mandates with revoke and reauthorize. The `/holds` page journals each request
before sending it (`HoldMandatePanel`).

## §participant-renewal — stages do not stall on login expiry (B3-14)

Participant stages store the authority that was current when each step was taken. They do not
store the login session. When a credential expires, it is renewed explicitly; time alone never
renews it:

- transfer cost consent: `/continue` with a new request (`AuthorizeRailAsync` replaces
  `CurrentAuthorityJson` but keeps the quote, stage and saved bytes);
- recipient acceptance: `/accept` with a new `RequestId` (replaces
  `CurrentAcceptanceAuthorityJson`);
- mandate: `/reauthorize` (`SurrealHoldReleaseMandateStore.ChangeAuthorityAsync`).

Bytes that are already submitted keep reconciling with no live authority at all.

Round 4 verified the converse for workflow stages: the frozen `WorkflowSigningWitness` is fenced on
revocation (user active + `auth_not_before` watermark), never on its login's `ExpiresAt`
(`SigningAuthorityFence.Credential` checks expiry only when `direct`). So a workflow hold opening
admitted hours after the run's login expired still admits, while the participant's own consent
stage refuses the expired login and accepts a renewed one without restarting the quote, stage or
generation (`SurrealHoldCommandTests.LoginExpiry.cs`).

## §workers and §durable-registration

`HoldRegistration.AddPlatformHold` checks its prerequisites, then registers the following with
`TryAddScoped`: `SurrealHoldCommandStore` (as `IHoldCommandStore` and `IExchangeHoldSourceStore`),
`SurrealHoldReleaseMandateStore` (as `IHoldReleaseMandateStore`), `HoldRailExecutor`,
`HoldCommandService`, `HoldReleaseMandateService` and `ActionHoldOperationService`. The last is
also registered as an `IActionExternalOperationResolver`. Two hosted workers are added:

- `HoldReconciliationWorker`: observes and rebroadcasts submitted transfer and acceptance bytes
  only;
- `HoldReleaseMandateWorker`: prepares only stages that an Active mandate already authorized.

Neither worker signs for a participant.

## §node-quartet — four descriptors, one durable adapter

`Hold`, `Release`, `HoldRefund` and `ReleaseIntoHold` are Tier-2 descriptors. Each one declares
its rail (`ResolveSettlementRailId`) and returns `HoldNodeRail.RequiresDurableAdmission()` if
anything invokes it directly. Effects run only through `ActionHoldOperationService`. That service
admits the frozen node input under the run's saved signing witness. Its key is
`action:{run}:{node}:hold`, so a retried step addresses the same command. It reports the
command's progress, and outputs `HoldNodeResult.From(view, intent)` only from the completed
immutable receipt. Signing scope is `transfer:sign` (`ActionSigningScopes`). `AutoRelease`
defaults to `false`. A workflow mandate needs an explicit `Mandate` selection and
`RecipientWalletId`. `HoldRefund` exists because `ActionNodeType.Refund` is the NFT reversal node.
One node type cannot have two handlers.

## §tenant-scope and §reads

An `Open` draws a reserve partition only under `ReservePartitionScope.Refuse` with the caller's
actual draw authority: the credential's tenant, the reserve's own tenant, or a node operator. A
partition one tenant declared cannot be overdrawn by another.

Settling an existing liability (local `Refund`, rail `Release` and `FundedRefund`) also requires
`HoldCustodyScope.AdmitsSettlement`. That means the owner's or beneficiary's own login (no tenant),
or the exact tenant holding custody. A child credential that another tenant issued for the same
person cannot refund or release a hold this tenant does not hold. `ReleaseIntoHold`, the opening
and the mandates already enforce the same rule. Discovery is scoped server-side:
tenant callers see only their exact actor/tenant commands; a person sees commands they acted on
or receive.

## §liability-reads — what backs direct hold admission

`HoldLiabilityReadService` (`GET /api/hold-commands/liabilities`, `/liabilities/{holdRecordId}`,
`/reserve-assets`) gives a participant the reads an admission UI needs without granting authority:

- **Liabilities** mirror command discovery. A login caller (no acting tenant) sees liabilities it
  owns with no custody tenant, liabilities it is the beneficiary of, and liabilities it holds in
  custody as a tenant (`tenant_id = user:<caller>`). A child-credential caller sees only liabilities
  in the acting tenant's custody that it owns or receives. The store query and `Visible` apply the
  same rule; a hidden liability reads exactly like a missing one.
- **Decided rule (round 4, L6 #5): what is owed to you is yours to see.** A login caller sees a
  liability it is the beneficiary of *whatever tenant holds custody* — the entitlement belongs to the
  person, not to the app they received it through (self-sovereignty: one person, many tenants). What
  stays tenant-confidential is the *sending* side: a liability the caller merely owns (opened, funded)
  under tenant T's custody is visible only under T's credential, never from the bare login. The earlier
  integration fixture expected owed-under-a-tenant rows hidden from the login; it was test drift, now
  aligned. Table: `tests/AZOA.WebAPI.Tests/Hold/HoldLiabilityVisibilityTests.cs`.
- **Reserve assets** list the exact `HoldAssetIdentity` (including the holding address an `Open`
  must name) and per-partition availability for every reserve row `Open` would let this caller
  draw: the store's own `ReservePartitionScope.Refuse` with the same authority derivation as
  `CommitLocalAsync` (credential tenant, else the caller when it registered the asset; node operator
  only for the platform unit).

### §tenant-key-draw — a plain tenant key on its own partition (F18)

A tenant's own API key carries no `act_as_tenant` claim, so its captured credential tenant is
null, and it MUST stay null (`Helpers/AGENTS.md` §principal-tenant: it is the delegation axis the
intent and every signing fence match). The hold door therefore takes no
`GetActingTenantOrPrincipalTenantId` substitution. Unlike F17's registration door, it does not
need one: the `Open` draw already answers "whose budget" at the store
(`SurrealHoldCommandStore.CommitLocalAttemptAsync`: credential tenant, else the actor when the
reserve row's tenant IS the actor), and `/reserve-assets` derives the same authority. Another
tenant's row and the platform unit still refuse a plain key. Flow tests:
`SurrealHoldCommandTests.TenantKeyDraw.cs`. The hold-record id a tenant derives to address
`/liabilities/{id}` is pinned in `tests/AZOA.WebAPI.Tests/Helpers/HoldCommandIdentityContractTests.cs`.

Captured-null negatives for `FindOwnedHoldAsync` and the workflow-mandate run guard live in
`SurrealHoldCommandTests.CapturedNull.cs` / `.WorkflowMandate.cs` (`TenantedRun`).

### §replay-conflict — same key, different intent (F31)

The operation id is `hash(actor, tenant, requestKey)`, and the WHOLE intent is hashed: a reserve
`ReleaseIntoHold` replay must carry the identical `NextReleaseNotBefore` (to the 100 ns tick) or it
is a different command under a key that already completed. `AdmitAsync` keeps that refusal but
names it (`HoldCommandService.ReplayConflict`) instead of the generic "operation not found", which
it still returns for a foreign actor/tenant. Found live: ArdaNova's first approve committed the
continuation, then failed locally and rolled back its window instant; every retry recomputed
`now + window` and was refused as "not found". The node was right to refuse; callers must persist
the instant at a precision they can round-trip (whole seconds) before calling, or adopt the
committed child's `releaseNotBefore` from `/liabilities`. Flow tests:
`SurrealHoldCommandTests.TenantKeyDraw.cs` (`PlainTenantKeyContinuation*`).

### §offer-inputs — what a partner reads to build a release offer

`HoldLiabilityView.Version` and `.DefinitionHash` are `HoldLedger.Version` / `.DefinitionHash`
(SHA-256 of the canonical `HoldDefinition` JSON, fixed at admission; `ReleaseIntoHold` children get
their own at `HoldAggregateProjection.Create`). They are the `holdVersion` and `terms.definitionHash` an
offer must echo (`HoldReleaseMandateIdentity.ValidTerms`). They are not secrets: every offer is
authorised by `OwnerUserId == actor`, the same custody tenant, a live `transfer:sign` consent and a
server-authored quote, none of which a hash substitutes for. A beneficiary who is not the owner can read
them and still cannot offer. `Version` moves on every hold change (mandate activation included), so a
read is only good until the next write. The recipient wallet (`id`, `address`) and the chain's
native currency/decimals are NOT in this view: the partner needs the beneficiary's wallet from the
beneficiary, and the offer refuses a wallet row that is not the beneficiary's (`RECIPIENT_MISMATCH`).

### §mandate-codes — offer and accept refusals

`HoldMandateErrorCodes` are the stable `code` of a refused `POST hold-release-mandates/offers|accept`
(the human `message` stays). `TERMS_CHANGED`, `HOLD_BUSY`, `IMMUTABLE_CONFLICT` answer 409,
`QUOTE_UNAVAILABLE` 503, all others 400. Retry guidance: re-read the liability and re-offer on
`TERMS_CHANGED`; wait on `HOLD_BUSY` and `QUOTE_UNAVAILABLE`; re-offer with fresh terms on
`MANDATE_EXPIRED`/`QUOTE_EXPIRED`/`WINDOW_NOT_OPEN`/`COSTS_EXCEED_MAXIMUM`; never retry
`HOLD_NOT_RELEASABLE`, `IMMUTABLE_CONFLICT` (use a new `requestId`), `RECIPIENT_MISMATCH`. Mandate
status is `Active`, `Revoked`, `Completed`, `Cancelled`; only `Active` is non-terminal, and expiry
is a time check on an `Active` row, not a status. `Completed` is written only by `CompleteRailAsync` from
confirmed on-chain evidence of the exact submitted transfer.

### §mandate-expiry — an unexecuted mandate expires and frees its hold

Statuses are `Active`, `Revoked`, `Completed`, `Cancelled`, `Expired`; only `Active` is non-terminal. Before this
change nothing ever left `Active` on a missed deadline, so `HoldLedger.ActiveReleaseMandateId` kept blocking every
new offer (`HoldReleaseMandateIdentity.ValidTerms`) while execution refused (`ExpiresAt <= now`). Now
`SurrealHoldReleaseMandateStore.ExpireAsync` runs one transaction: the mandate goes `Active -> Expired` (CAS on
version, status, `OperationId == null`, `ExpiresAt <= now`) and the hold's pointer is unset only if it still names
that mandate and no command is active. It is applied lazily on a mandate read or list, on a new offer or accept for
the hold (`SettleHoldPointerAsync`), and by `HoldReleaseMandateWorker.SweepAsync`. A mandate that already claimed a
transfer (`OperationId` set) is never expired: its in-flight operation may still settle, and the owner revokes it.
`_mandate_renew_expiry` in `ChangeAuthorityAsync` only stops a reauthorize from reviving an expired mandate; there is
no way to extend `ExpiresAt`, so a replacement is a fresh offer. Revoke needs owner authority with no acting tenant
(`credential.OwnerAuthority && TenantId is null`); an API key with restricted scopes or a tenant credential cannot.
`GET hold-release-mandates?holdRecordId=` narrows the caller's own list (index `hold_release_mandate_hold`).

Expiry rules and caveats:
- Only mandates with both `WorkflowSourceJson` and `ExchangeSourceJson` null expire: exchange absence settlement returns null when the hold pointer names a non-Active mandate, so expiring one would block cancellation. The filter is in the store's CAS and in `ListExpiredAsync`.
- The CAS pre-filters on the app clock, but the transaction throws `HOLD_MANDATE_CHANGED` unless `expires_at <= time::now()` (database clock, as in `HoldReleaseMandateFence`).
- Lazy expiry runs only after the owner/tenant check (offer, accept). Reads log and return the row as read on any expiry failure; List does at most 10 lazy expiry writes per page, the sweep does the rest. The sweep isolates each row in its own try/catch.
- The hold version is not bumped on expiry, so an older pending offer by the owner on the same hold version becomes acceptable after expiry; it is owner-authored and bounded by quote expiry.
- Revoke needs a direct owner credential with no tenant (`SurrealHoldReleaseMandateStore.Management.cs:53`) and does not free a hold whose release transfer is already claimed; recovery is command reconciliation. A partner holding only a tenant-bound or scope-restricted key can offer and accept but never revoke.
- `DefinitionHash` covers the free-text `purpose`, so a beneficiary or custodian can confirm a guessable purpose offline; never put sensitive low-entropy text in `purpose`.

## History

The source-slice record for this design is in
`conductor/tracks/platform-stub-closeout_20261015/round3-hold-*.md` and
`round3-lane-B-resume.md`. Source acceptance is not runtime proof. The integrated sweep is still
outstanding.
