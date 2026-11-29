---
type: persona
name: Community member
role: person whose identity lives on the node
product: AZOA identity and consent grants
status: hypothesis
---

# Community member

**Evidence.** [E] Members grant a tenant consent; revocation emits `consent.revoked`, and a repeated revoke answers
`revokedCount: 0` (`Services/Consent/AGENTS.md:24-41`). [E] Delegated credentials are refused once revoked or
expired (`Services/Consent/DelegatedChildCredentialGate.cs:41`). [E] Member claim/consent track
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
- Revocation stops future delegated use; history stays (`Services/Consent/AGENTS.md:24-41`).
- Registration on the hosted node is closed; members come in through their app or an invitation.
