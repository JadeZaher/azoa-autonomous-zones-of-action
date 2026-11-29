---
type: persona
name: Community member
role: person whose identity lives on the node
product: AZOA identity and consent grants
status: hypothesis
---

# Community member

**Evidence.** [E] Members grant a tenant consent (`Controllers/ConsentController.cs:28`). Separately, a tenant can
relinquish a claimed member's grants; that flow emits `consent.revoked`, and as a documented limitation a lost
response is not replayed, so a retry answers `revokedCount: 0` (`Services/Consent/AGENTS.md:20-41`). [E] A delegated credential is refused once the member's
grant to the issuing tenant no longer covers the scope (`Services/Consent/DelegatedChildCredentialGate.cs:52-53`).
[E] A member revokes an owned grant with `DELETE /api/consent/{id}`, which returns the original revocation receipt
(`Controllers/ConsentController.cs:54-59`). [E] Member claim/consent track
(`conductor/tracks/member-claim-consent_20261101`). [E] UX persona `qa-uxqa-mobile`, "newcomer, low literacy, visible
text only", 390px width (`uxqa/passes/05-release-readiness/personas.json`). Taawun's "Viewer (congregant/donor)"
(`conductor/product.md`). Person is [H].

## Situation
A member of a co-op, congregation or creator group whose app runs on a node. Uses a phone. Did not choose AZOA
and may never see its name.

## Job to be done
Know what an app may do as them, stop it when they want, and trust that a donation or payout happened once.

## What they know from other parts of life [H]
- Libraries: a card, a loan record, returning a book ends the loan but the history stays.
- Gym or club membership: a fob that stops working when you cancel.
- Giving a neighbour a spare key, and asking for it back.
- Raffle tickets and receipts.

## Vocabulary
account, permission, cancel, receipt, "who can see this", privacy. Not: tenant, grant, scope.

## Fears and distrust
- Data being sold; not being able to leave.
- Crypto scams; anything about tokens gaining value.
- Fine print.

## Would share a piece that
Is short, plain and answers "what happens when I say stop?"

## Facts that matter to them
- Revocation stops future delegated use at the credential gate (`Services/Consent/DelegatedChildCredentialGate.cs:52-53`); `consent.revoked` events and `Revoked` audit rows stay as the record (`Services/Consent/AGENTS.md:39-41`).
- Self-registration is closed on this node by configuration; the operator provisions accounts (`Managers/UserManager.cs:434-445`, `Registration:Enabled`; Production also requires `Registration:AllowPublicSelfServiceInProduction`).
- [H] How a given app brings its members onto the node is that app's choice; do not generalise.
