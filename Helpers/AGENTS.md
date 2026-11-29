# Shared helpers

`UnsignedIntegerText` parses canonical nonnegative decimal strings into BigInteger
without narrowing; signs, whitespace, leading zeroes, fractional/exponent forms
and non-ASCII numerals are invalid. Providers separately impose uint64/uint256
limits. NativeOperationAuthorization.Amount delegates to this shared grammar.

`CanonicalJson` defines application intent encoding v1: recursively ordinal-sorted object keys, preserved array order and numeric tokens, JSON-escaped decoded strings, UTF-8 without whitespace. Duplicate keys and undefined values are rejected. Distinct numeric spellings intentionally produce distinct hashes. `HashCanonical` hashes persisted exact bytes and must not be used as a substitute for validating an input was canonical. This is an application contract, not an assertion of RFC 8785 compatibility.

Helpers in this directory are pure, reusable application-boundary conversions;
domain policy stays in its owning manager or service. `SurrealRecordGuid`
normalizes either a bare GUID/hex id or a `table:id` link so manager response
mappers do not maintain private copies of transport parsing. `BareId` also
normalizes SurrealDB's backtick/double-quoted textual-id rendering before it is
used in a typed record comparison or GUID conversion.

`NftHolonFactory` is the shared pure mapping for guarded NFT metadata writes.
It contains no KYC, governance, fee, persistence, or operation policy; callers
must make those decisions before persisting its result.

`WalletBootstrapIdentity` is the shared canonical chain normalizer and
SHA-256-derived wallet id used by both wallet creation and tenant status reads.
Changing its v1 input is an identity migration, not a formatting refactor.

## §tenant-child-correlation

`TenantChildCorrelation` owns the tenant member identity: SHA-256 over
`azoa:tenant-user:v1:{tenant:N}:{externalUserId}`, first 16 bytes as the user id (pinned by
`TenantChildCorrelationTests`; changing it is an identity migration). `IsCorrelated(user,
tenant)` is true while `OwnerTenantId == tenant`, or after a claim (`OwnerTenantId` null and
`AuthNotBefore` set, the stamp every claim writes) when the account's id is still that tenant's
deterministic id for its `ExternalUserId`; `IsClaimed` is that second branch alone, the same rule
the custody fence's `Classify` applies. Another
tenant can never correlate with a claimed account: its deterministic id for the same external
user is a different account. Correlation grants nothing by itself; every caller pairs it with
a live grant check (`Managers/AGENTS.md` §claimed-continuity).

## BCL names

Never give a helper type the short name of a BCL type (`Encoding`, `Encoder`,
`Convert`, `Path`, `File`, `Random`, …). The byte/hex helper was once called
`Encoding`; every file importing both `AZOA.WebAPI.Helpers` and `System.Text`
then failed with CS0104, and inside this namespace `Encoding.UTF8` silently bound
to the helper (CS0117). It is `ByteEncoding` since round 4. Third-party clashes
(`Algorand.Utils.Encoder` vs `System.Text.Encoder`) use a file-local alias
(`using AlgorandEncoder = Algorand.Utils.Encoder;`), never a renamed BCL import.

## §rail-amount-json

`RailAmountBaseUnitStringJsonConverter` is the HTTP/replay boundary converter for
base-unit amounts. It always writes a decimal JSON string so JavaScript clients
never round values above `Number.MAX_SAFE_INTEGER`; numeric reads remain accepted
only for compatibility with already-materialized internal payloads, and only up to
64 bits — a producer that emitted a larger JSON *number* has already lost
precision in its own number type, so the string form stays the contract.

It replaced `UlongDecimalStringJsonConverter` in the D13 widening (`Core/AGENTS.md`
§rail-amount). The wire form is byte-identical, so no client saw a change; only the
in-process type widened from `ulong` to `RailAmount`. The old converter was deleted
rather than kept, because a converter for the retired type invites a new amount
field to be typed `ulong` again.

## Development provider aliases

`DevelopmentProviderSecrets` loads only explicit allowlisted names from the ignored content-root
`.env`, and only under Development. Existing nonblank configuration wins. The Stripe DEV alias
must contain an sk_test_ key; live aliases and provider enablement/environment flags are never
read. Canonical optional workflow/callback settings are allowlisted individually. No values are
logged. `TenantAuthority` is the shared active-owner/provisioning-credential check used by the
KYC control plane and KYB services; unexpected storage exceptions reach the host boundary.

## §tenant-authority-resolver

Today's endpoints are scope-gated: they check that the principal holds `tenant:provision` and take the subject tenant
from the token (the key's owning user). That check is `ProvisioningScopeGate.HasProvisioningScope`, a plain bool that
names no tenant and proves no tenant match. `TenantAuthorityResolver.Resolve` is the only tenant-checking entry point, and
the one new callers must use. It is not yet wired to any endpoint; the inline `act_as_tenant` decisions listed below are not
yet routed through it (stage 2).

`Resolve(principal, subjectTenantId, scope)` (also `ITenantAuthorityResolver.ResolveAsync`) returns the closed `TenantAuthorityDecision` (private constructor, nested records
only, so a new case such as a later `ManagerGrant` forces every `is`/switch site to be reviewed):

- `Owner(tenantId)`: the principal holds the scope, names no acting tenant, and its own tenant (token `UserId`/subject, never
  `act_as_tenant`; not `GetActingTenantOrPrincipalTenantId`) equals the explicit subject. One tenant's key asked about another is `Denied`.
- `ChildCredential(actingTenantId)`: the principal holds the scope and its `act_as_tenant` claim
  (`ClaimsPrincipalExtensions.GetActingTenantId`) equals the explicit subject.
- `Denied(requiredScope)`: no scope, an empty subject, an owner key for a different tenant, or an `act_as_tenant` naming a different tenant.

The resolver only reads claims. It does not replace `DelegatedChildCredentialGate` (node switch, per-endpoint
`[DelegatedChildCredential]` allowlist, live grant and issuing-key checks on every request, `Services/Consent/AGENTS.md`
§Delegated child credentials): the gate runs in `OnTokenValidated` first, so a `ChildCredential` decision means the gate
already admitted the token. The subject tenant is always passed explicitly, never read from the token.

The five routed call sites (the former `ResolveTenant` callers in FiatCheckout/FiatPayout/ProjectTreasuryTenant/TenantPriceSchedule/
TenantPayoutBalance, and the `TenantScope`/`TenantBusinessVerification` policy lambdas) use `ProvisioningScopeGate`: scope alone
decides, and an acting-tenant mismatch stays each endpoint's own refusal ("The principal names two different acting tenants."),
so status codes and problem details are unchanged from before the resolver existed.
`TenantAuthorityResolver.CheckStoredOwnerAsync` is the stored-state check (active user plus live provisioning key, delegating to
`TenantAuthority.CheckAsync`) and is what `ConsumerGovernanceService(.Finalization)`, `KybService` and
`KybHostedSessionOutcomeHandler` call. `ActionDesignerController` (x2) and `KycControlPlaneManager` still call
`TenantAuthority.CheckAsync` directly: their files were outside this lane (Controllers/, Managers/); switch them to
`CheckStoredOwnerAsync`.

Endpoints that accept a child credential (every `[DelegatedChildCredential]` action; the live source is
`DelegatedChildCredentialCatalog.Endpoints()`), all in `DeploymentsController` (`api/deployments`):

| Endpoint | Scope | Signing scopes |
| --- | --- | --- |
| `POST bundles/{bundleId}/generate`, `GET artifacts/{artifactId}`, `POST quote`, `GET` (list), `GET {id}`, `GET request`, `POST {id}/cancel` | `dapp:manage` | none |
| `POST` (start), `POST {id}/continue` | `dapp:manage` | `contract:deploy:sign`, `contract:call:sign`, `solana:account:sign` |

`tenant:provision` is never delegated, so no `TenantScope` endpoint is reachable by a child credential, and
`TenantBusinessVerification` refuses any acting tenant outright.

Every `tenant:provision` authority-decision site is classified, including policy attributes. `TenantAuthorityBoundaryTests` pins the allow-list
per `Type.Member` (lanes: consent binding, storage predicate, scope catalog, resolver; a new check added to an allow-listed file
outside its listed members fails, proven by a self-test over an in-test source string), fails on any other member naming `TenantProvision`
(any qualifier, alias or `using static`) or the `"tenant:provision"` literal, and fails on `HasScope(...)` whose argument is that
constant or a name assigned from it.

| Site | Class | Lane |
| --- | --- | --- |
| FiatCheckout/FiatPayout `AuthoriseSubjectAsync`, ProjectTreasuryTenant (`TryResolveTenant`), TenantPriceSchedule, TenantPayoutBalance `ResolveTenant` | caller authority, scope only | `ProvisioningScopeGate` |
| Program.cs `TenantScope` and `TenantBusinessVerification` policy lambdas | caller authority, scope only | `ProvisioningScopeGate` |
| `[Authorize(Policy = "TenantScope")]`: WalletAuthController:70, MemberHandoffController:14, TenantController:25, TenantConsentController:13, ProjectTreasuryTenantController:61 | caller authority, scope only (no tenant binding; the tenant is the key owner) | policy → `ProvisioningScopeGate` |
| `[Authorize(Policy = "TenantBusinessVerification")]`: TenantBusinessVerificationController:14 | caller authority (rejects acting tenants; API keys need the scope) | policy → `ProvisioningScopeGate` |
| `KybService` x2, `KybHostedSessionOutcomeHandler`, `ConsumerGovernanceService` and `.Finalization` | caller authority, stored owner | resolver (`CheckStoredOwnerAsync`) |
| `ActionDesignerController` x2, `KycControlPlaneManager.HasCurrentTenantAuthorityAsync` | caller authority, stored owner | `TenantAuthority.CheckAsync` directly; route in a lane owning those files |
| `FiatRailProvider.cs:524` `kyb.RequireVerifiedTenantAsync` | KYB capability gate, not an authority decision; authority was decided by the calling controller and `KybService`'s stored-owner check | no scope named; nothing to route |
| `TenantController`, `MemberHandoffService`, `ConsentLifecycleService`, `WebhookRegistrationManagement`, `TenantCustodialAccountManager`, `TenantManager.cs:40`, Surreal stores using `SigningAuthorityFence.ForConsent` / `TenantCustodialAuthorityFence` | consent binding | allow-list: consent binding |
| `SurrealUserStore.cs:337`, `SurrealGovernanceStore.cs:127` | DB-side scope predicate over stored keys | allow-list: storage predicate |
| `RateLimitPartitionKey.cs:29`, `ApiKeyController` tenant key list, `TenantManager.cs:279` (removed from the delegable list), `AzoaScopes` definition | scope catalog (partition, issuance, constant) | allow-list: scope catalog |

### Inline `act_as_tenant` / tenant-matching decisions (not yet routed, stage 2)

These are made inline and are not covered by the table above. Each is "not yet routed (stage 2)"; line numbers verified against this tree.

| Site | Decision |
| --- | --- |
| `AllocationController.cs:146`, `ExchangeController.cs:225`, `PlatformReserveController.cs:189`, `TenantPriceScheduleController.cs:292` | key owner vs acting tenant; a mismatch is a refusal |
| `PlatformReserveController.cs:156`, `TenantPriceScheduleController.cs:310` | node-operator branch requires no acting tenant |
| `BlockchainOperationController.cs:72` | operation's `ActingTenantId` must equal the caller's acting tenant |
| `BridgeController.cs:202`, `KycController.cs:42,56,69,81,94,103,133,145`, `TenantController.cs:227`, `WalletController.cs:184`, `ActionDesignerController.cs:55` | refuse (or branch on) an acting tenant |
| `TenantPayoutBalanceController.cs:98` (`Services/Fiat/OffRamp`) | acting tenant other than the caller is never that tenant's treasurer |
| `Program.cs` policy lambdas :247, :502, :541, :573, :587, :653, :666 and the inline logic :607 (`TenantBusinessVerification`) | a present acting tenant is refused |
| `Services/NodeAdmin/OperatorActorResolver.cs:41`, `Services/Signing/SigningAdmissionAuthorityFactory.cs:35` (there is no `SigningAdmissionAuthorityFence.cs`; the fence type is only referenced by name), `Services/Consent/DelegatedChildCredentialGate.cs:33` | operator identity, signing-witness tenant, child-credential gate |
| `NftController.cs:107` | attribution only: `GetActingTenantOrPrincipalTenantId` names the reserve owner and decides no authority |

## Hosted lease transaction guard

`HostedSessionLeaseFence` contributes a write-lock plus assertion to a caller's
multi-record transaction. It must always run between BEGIN and COMMIT together
with the protected domain mutation. Its raw statement is retained for that atomic
invariant, not ordinary CRUD: a lease read followed by a separate domain write
would allow an expired owner to approve after takeover. The database evaluates
expiry using its own time and the assertion aborts the whole transaction on loss.

## Hosted create and callback alias fences

HostedKycCreationFence runs within the send-start transaction. It write-locks the
unexpired pending attempt and checks tenant selection/provider trust revisions.
Shared authority guard writes serialize it with authority retirement. Node-default
configuration is process configuration, checked by KycManager's resolved policy.
HostedSessionAliasFence reserves deterministic provider/flow/alias records in the
same transaction as attachment, including legacy-row collision checks. Parent and
child bind distinct parameters; Combine is flat and merges parameter maps without
renaming. These raw statements implement cross-record atomic invariants.

## NFT authorization and identity

`NftLifecycleIdentity` partitions application request keys by authenticated tenant, actor and operation; it never invents blockchain IDs. `NftFeeQuoteIdentity` hashes the complete immutable native-fee terms, and `NftTransactionAuthorization` checks logical actor/issuer, stage, preparation generation, final-effect fee placement and explicit zero quotes before provider signing. `NftBindingPermissions` treats explicit map values as authoritative, including false denial, and named read/write/admin levels as exact permissions rather than an implicit privilege hierarchy.

## Chain address identity

NFT ownership and wallet matching use ChainAddressIdentity: Ethereum 20-byte hexadecimal addresses compare independently of checksum casing; all other encodings remain ordinal. Returned ownership must name the expected address; asset existence alone does not grant authority. Stored signed intents and provider-derived canonical asset identifiers remain immutable.

## Identity evidence serialization

`KycEvidenceFence.Create` belongs inside a flat multi-record transaction before
reading the latest subject evidence. It writes the existing
`kyc_authority_guard:attempt-{user}-{tenant|direct}` record, shared with submission
creation, approval changes, identity binding/erasure and AML append/erasure.
Governance takes the same fence before selecting current proof, preventing a new
HIT or rejected submission from appearing between latest-proof selection and vote
commit. Multiple subjects use one `CreateScopes` call with sorted guard IDs;
combining multiple calls would collide on its parameter name. Typed record
mutations remain typed; the raw guard is retained only as part of the atomic
evidence/decision invariant. Null-subject screening records cannot authorize a
user and contribute no subject guard.

The guard is a single `UPSERT $_evidence_guards` over an array of
`SurrealRecordParam.Of("kyc_authority_guard", id)` links, sorted by guard ID so
concurrent writers lock in the same order. Two constraints shape it: (1) it must
stay **exactly one statement** — about fifteen callers read later results by
position (`GetValues(2)`, `statements.Count - 2`), so splitting it into one
statement per guard would silently shift every index; (2) it must not declare a
`FOR $var` (or closure `|$var|`) — SurrealForge's strict `Validate` exempts only
`LET $x =` targets, so a loop variable is reported as an unbound parameter and
the whole batch throws before reaching the database (fixed 2026-10-16).


## Person-operation claim mutation fence

PersonOperationClaimFence joins a typed claim create/update and a database-time cutoff guard in one flat transaction. A preceding typed snapshot only constructs the writer: exact existence/version/holder/release/cutoff and immutable domain are checked again inside the transaction, and the typed CAS repeats those predicates. Missing Version means legacy NONE only; literal NULL in authority fields is corrupt and cannot become an unowned claim. The guard rejects closed windows and exhausted/corrupt versions. Generic store callers must treat zero affected rows as conflict, never as successful acquisition or release. An unchanged incumbent is returned through an in-transaction typed read. Governance continues using its dedicated command store and generic APIs reject its namespace.

## Unsigned chain identifiers

UInt64Text validates canonical decimal text without signs, whitespace or leading zeroes, preserving the full uint64 range across JSON/JavaScript. Public AVM application/asset identities use strings; convert to ulong only at the provider wire boundary. Schema counts and box foreign-array offsets are bounded counts, not asset identities.
# Consent lifecycle identity

`ConsentLifecycleIdentity` normalizes immutable grant intent before hashing. Scope
order and duplicate spelling do not change the command; comma/control characters
cannot smuggle multiple CSV scopes. Participation retains the inbound credit floor
and rejects value-signing authority. Command keys bind the authenticated grantor and
original request ID; intent hashes must be compared on replay. Transition IDs bind
grant and transition kind, while the body hash additionally binds the exact persisted
transition time and original grant receipt. A different timestamp at the same ID is
a conflict, not another lifecycle event. Store transactions enforce that distinction.

ConsentNotificationEvidence compares immutable consent transition evidence with the full original notification identity, canonical body, business time and destination. Notification delivery never grants authority or reconstructs an accepted transition from current mutable grants.

## NFT protocol cost receipts

NftProtocolCostContract binds an immutable server-issued receipt, including original expiry, actor/tenant, physical network, payer wallet/address, lifecycle/draft, stage/generation, standard and canonical provider evidence. Network fee, retained rent and spent levy are independent limits; surplus in one cannot subsidize another. IsAuthorized checks exact historical acceptance only: fresh lifecycle admission must separately fence receipt expiry at database time. Never regenerate expiry when comparing an accepted quote.

NftLifecycleIntentFactory is the shared pure construction path for NFT protocol cost quotation and preparation. It preserves signer/fee-payer separation, recipient stages, tenant scopes and original authorization fields; the cost receipt is attached only to Create.

NftWorkflowCostAcceptanceIdentity partitions client acceptance keys by actor/tenant/exact execution ID and hashes the expected version, original frozen intent and exact cost authorization. Its structural binding checks do not replace current database authority fences. Original workflow and actual accepting credential witnesses are retained separately.

## Role-bound dApp policies

`HasDappDevelopAccess` / `HasDappManageAccess` (`ClaimsPrincipalExtensions`) are the bodies of the
`DappDevelop` / `DappManage` policies in `Program.cs`. The caller's dApp role is always required; a
`dapp:develop` or `dapp:manage` scope alone never admits (RV-L4-01). Per principal:

- *Login JWT:* the `dapp_role` claim stamped at login (its dApp scopes are implied by that role).
- *API key:* the owner's live role (re-read per request by `ApiKeyAuthenticationHandler`) and, for a
  scoped key, the explicit scope; an all-forbidden CSV (`ScopesRestricted`) is denied.
- *Delegated (child credential or `act_as_tenant`):* the delegated scope AND the role read from the
  `azoa-live-role` identity that `DelegatedChildCredentialGate` adds after loading the user from the store.
  A `dapp_role` claim inside the token itself is ignored, so neither a tenant nor a forged claim can
  confer the role.

`AzoaDappRoles.GrantsScope` is the single role-to-scope rule; API-key self-issuance, child-credential
issuance and the gate all use it.

## Username rules

`UsernameRules` is the single username alphabet: 3-50 characters of letters, digits, `_` and `-`.
Node-generated handles (`wallet-…`, `oauth-…`, `onboard-…`) always used hyphens while the validators
allowed only `[a-zA-Z0-9_]`, so a wallet user could never save a profile (QA H4). Widening the alphabet
would have let anyone register a generated handle ahead of its owner — the wallet and OAuth handles are
deterministic from public inputs — and break that person's first sign-in at the `user_username` UNIQUE
index. So the generated prefixes are reserved: registration, tenant provisioning and a profile RENAME
refuse them, while a user who already holds a generated handle may keep resending it.

## §principal-tenant

`GetActingTenantOrPrincipalTenantId` answers "which tenant owns what this principal registers", the question the reserve partitions door (`Controllers/PlatformReserveController.cs` `RequireDeclarationAuthority`, lane 2) already answers from the principal alone (launch-readiness L1.1: never from the body). Precedence: an explicit `act_as_tenant` claim (delegated/acting child credential) wins; else an API-key principal's tenant IS the key's owning user (AZOA has no separate Tenant entity); else null — a first-party human session registers the node's own unit. It is deliberately NOT `GetActingTenantId`: that one is the *delegation* axis (consent grants, signing `ActingAs`, credential witness matching) and must stay null for a tenant's own key, or every signing seam would demand a self-consent grant.

## §opaque-token-digest

`OpaqueTokenDigest` is the at-rest form of a bearer token a person redeems (claim invites today; the
later consent-request and hosted-page links are meant to reuse it): `"h1:" + lowercase hex SHA-256`
of the UTF-8 token. A store holds only the digest, so reading the table yields nothing redeemable —
and because the presented value is always hashed before comparison, presenting a stored digest fails
too. SHA-256 without a salt or KDF is correct here because the input is a 256-bit random nonce, not a
human secret; a password would need BCrypt.

`Matches` is the authority and runs in constant time (`CryptographicOperations.FixedTimeEquals`). It
refuses any stored value that is not a well-formed v1 digest, so a row written before hashing (the raw
token itself) is never compared in plaintext — the right outcome for legacy claim invites, which lived
15 minutes. The `h1:` tag leaves room for a future `h2:` (e.g. a keyed HMAC) without ambiguity; a new
version must keep refusing unknown tags rather than falling back.

## §tenant-role-decision
`TenantAuthorityDecision.TenantRole(tenantId, role)` is the fourth case. `ITenantAuthorityResolver.ResolveRoleAsync(principal, subjectTenant, role)` grants it only to a first-party login subject (never an API key or child credential) holding that role in an ACTIVE `tenant_membership` of the explicit subject tenant (lookup through `ITenantRoleDirectory`, implemented over `IOidcStore`). Roles never imply each other; `member` needs only the membership. The `TenantRole*` policies in `Program.cs` call it through `TenantRoleAuthorizationHandler`; no inline role or scope check exists elsewhere. `StepUpApprovalsController` now resolves its tenant API key through `Resolve(..., AzoaScopes.StepUpRequest)` (`Owner` only).
