---
type: index
title: AZOA reader profiles
status: hypothesis
---

# Reader profiles

Profiles of the people AZOA's public writing is for. They steer the content loop
(`conductor/content/editorial-rules.md`, `conductor/content/editorial-calendar.md`) and the
bridges in `metaphor-bridges.md`.

**Evidence rule.** No interviews, customers or analytics stand behind these files. Every profile is
`status: hypothesis` overall. Lines marked **[E]** cite a repo file that shows the role exists in the
product, a track or a UX study persona. Lines marked **[H]** are reasoned guesses about a reader and must
not be quoted as findings. The "other life" sections are raw material for metaphor, not claims about
any real person.

| File | Reader | Product surface they touch |
|---|---|---|
| `node-operator.md` | Runs the node | operator console, node-admin CLI, parked runs, transparency |
| `tenant-owner.md` | Non-technical owner of a group's money (co-op treasurer, small marketplace) | tenant, workflows, consent |
| `finance-approver.md` | Signs off before value moves | preview, published hash, economic acknowledgement |
| `integrating-developer.md` | Builds a relying-party product on AZOA | API keys, child credentials, idempotency keys, (OIDC when merged) |
| `compliance-reviewer.md` | Checks KYC/KYB/AML set-up and the record | per-node identity provider, audit trail |
| `managing-agency.md` | Acts for client tenants under caps (plan) | managed-tenant delegation (not built) |
| `community-member.md` | Their identity lives on the node | consent grants, revocation |

Prior persona work reused: UX study handles in `uxqa/passes/05-release-readiness/personas.json`
(operator, keyboard/zoom developer, low-literacy newcomer, tenant designer) and
`uxqa/fixtures/tenant-designer.md`.
