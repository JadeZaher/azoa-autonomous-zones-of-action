---
type: persona
name: Group treasurer / small marketplace owner
role: business tenant owner (non-technical)
product: AZOA tenant
status: hypothesis
---

# Group treasurer / small marketplace owner

**Evidence.** [E] Taawun's users ("Architect, Maintainer, Viewer"; mosques, charities, founders) and the
escrow, split, donation and principal-only loan surfaces are named in `conductor/product.md`. [E] "A non-crypto
user ... should barely feel that a blockchain is involved" (`conductor/product.md`, D46). [E] Aevani (multi-seller
store) and Glitxz (art auctions) are first-party tenants in a **plan** (`conductor/tracks/marketplace-commerce_20261128/spec.md` §1).
[E] UX persona `qa-uxqa-ai-tenant`, "tenant developer designing a synthetic cooperative workflow". No real treasurer
has been interviewed: the person below is [H].

## Situation
Volunteer or part-time treasurer of a co-op, mutual-aid fund, congregation or a five-seller shop. Keeps the
books in a spreadsheet, answers to members at the annual meeting, and inherited the job.

## Job to be done
Move the group's money and record who agreed to what, so that nobody can later say "I never approved that"
and nothing is paid twice.

## What they know from other parts of life [H]
- Bookkeeping: double entry, the receipt book with numbered stubs, petty-cash float and the reconciliation at month end.
- Kitchens: mise en place, the ticket rail, "86" an item, nobody plates before the order is fired.
- Community events: the sign-up sheet, the raffle stub, the cash box counted by two people.
- Allotments or shared workshops: the key rota, who may use the bandsaw unsupervised.

## Vocabulary
balance, float, receipt, sign-off, minutes, budget line, refund, reimbursement, "who approved this". Not:
saga, idempotent, DAG, ASA, wallet.

## Fears and distrust
- Personal liability for an error; being blamed by members.
- Crypto hype, tokens that "go up", anything that sounds like investing.
- Losing access when a vendor changes terms (lock-in).
- Jargon that hides who is responsible.

## Would share a piece that
Explains a money practice they already half-know (two signatures, numbered receipts) in a way they can
show their committee, useful even without AZOA.

## Facts that matter to them
- Card commerce and fiat settlement are not available (`app/terms/page.tsx` §01; commerce plan Phase 0 unchecked `conductor/tracks/marketplace-commerce_20261128/plan.md`).
- Self-registration is closed on this node by configuration; the operator provisions accounts (`Managers/UserManager.cs:434-445`, `Registration:Enabled`; Production also requires `Registration:AllowPublicSelfServiceInProduction`).
- A request is admitted once per key (`Core/Idempotency/`); the browser keeps the key per scope and user across reloads (`frontend/src/lib/persisted-request-key.ts:14,17`).
- Each compensation is enqueued atomically with its step's status change (`Services/Sagas/AGENTS.md:170-178`).
