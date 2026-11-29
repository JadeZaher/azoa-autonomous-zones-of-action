---
type: persona
name: Finance approver
role: approver before value moves
product: AZOA action runs (economic consent)
status: hypothesis
---

# Finance approver

**Evidence.** [E] Preview of a run's economic effects is a read-only GET (`Controllers/ActionController.cs:188`).
[E] A run that acknowledges economic effects must send `ExpectedPublishedHash`; a sent hash that
does not match refuses the run (`Managers/ActionManager.cs:1732,1766`); the action's owner skips the economic consent
check (`:231-232`). [E] "Finance reviewer at the release gate" appears in copy at
`frontend/src/content/workflows.ts:914`, but author/approver separation is **not enforced** (four-eyes deferred,
`Services/NodeAdmin/AGENTS.md:384`). The person is [H].

## Situation
Grants officer, finance committee member or the second signatory on a group's account. Rarely builds a workflow;
is asked to approve one, often on a phone, between other things.

## Job to be done
Approve exactly what was shown, and be sure that what runs is what they approved.

## What they know from other parts of life [H]
- Print production: signing page proofs before the press run; any later change needs a new proof.
- Notaries: a numbered register, a sealed document, nothing added after the seal.
- Construction draw requests: inspector signs off a stage before the next payment is released.
- Cheque signing: two signatures, amount in words and figures.

## Vocabulary
approve, sign off, version, amount, payee, cap, "what changed since I looked". Wary of "click to accept".

## Fears and distrust
- Bait-and-switch: approving one thing, another runs.
- Being the rubber stamp who carries the blame.
- Claims of "audited" or "compliant" with nothing behind them.

## Would share a piece that
Gives a clear test their committee can apply to any approval tool: does the approval bind to a version?

## Facts that matter to them
- `Managers/ActionManager.cs:1732` requires the hash only when `acknowledgeEconomicEffects` is true; `:1766` checks it whenever a hash is sent; `EnforceEconomicConsent` returns early for the action's owner (`:231-232`), so owner-run actions skip the economic consent check. Do not overstate it to all runs.
- Four-eyes approval is deferred.
- Managed delegation's "approve once, run under caps" binding is a plan (`conductor/tracks/managed-tenant-delegation_20261128/spec.md` D3).
