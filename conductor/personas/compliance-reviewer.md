---
type: persona
name: Compliance-minded reviewer
role: reviews KYC/KYB/AML set-up and records
product: per-node identity verification, audit trail
status: hypothesis
---

# Compliance-minded reviewer

**Evidence.** [E] KYC/KYB/AML is per-node admin configuration; one provider per node, Identomat named
(`conductor/tracks/marketplace-commerce_20261128/spec.md` O5). [E] The fake provider registers only in Development;
production config selects an unavailable provider unless set (`Providers/Kyc/AGENTS.md:9-13`). [E] Provider-neutral
AML lineage and a Didit screening source exist (`Services/Kyc/KycAmlLineage.cs`, `Services/Kyc/DiditScreeningSource.cs`).
[E] Gold task "find the history of changes to identity verification policy" → "KYC audit trail" (`uxqa/study.md`).
Live verification on the hosted node is **not confirmed**. Person is [H].

## Situation
In-house or contract compliance lead, auditor or board member asked "is this safe to use for our members' money?"

## Job to be done
Find out who decides how identity is checked, what is recorded, and what the software does when a check
is missing or ambiguous.

## What they know from other parts of life [H]
- Building inspection: sign-off per stage, the inspector's stamp, "no occupancy certificate, no move-in".
- Sports officiating: the referee's report, the rule book versus the call on the pitch.
- Customs: declarations, a seal on a container, inspection on arrival.
- Food safety: temperature logs written at the time, not filled in later.

## Vocabulary
KYC, KYB, AML, screening, sanctions list, policy, control, evidence, audit trail, segregation of duties, retention.

## Fears and distrust
- Marketing that says "compliant", "regulated", "audited" or "bank-grade" with no artefact.
- Self-approval; logs that can be edited.
- A provider swap that silently lowers the bar.

## Would share a piece that
States limits plainly, names what is not done (four-eyes deferred), and points to the configuration file.

## Facts that matter to them
- A tenant key can never self-approve KYC (`Providers/Kyc/AGENTS.md:11`).
- Four-eyes approval deferred (`Services/NodeAdmin/AGENTS.md:384`).
- AZOA is not a tax or regulator authority (`conductor/product.md`, "What AZOA is not").
- Nothing here implies regulatory approval.
