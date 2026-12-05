# Services/Posture

## §real-value-posture

`RealValuePosture.Evaluate` is the node's one real-value evaluator: it returns every armed signal
(`RealValuePosture.Signals`: real-value bridging, live fiat, live commerce key, mainnet default/endpoint,
`mainnet-enabled` = an enabled mainnet section with no URL, unknown network, unreadable configuration).
Mainnet rule: `RealValuePosture.IsMainnetEnabled` - a chain's bound `Mainnet.IsEnabled` is true ⇒ armed,
whatever the URL (Simulated entries never bind mainnet). Bound semantics: a chain entry with no `Mainnet` section binds
`IsEnabled=true` (the class default the factory also uses), so it arms; set `Mainnet:IsEnabled=false` explicitly.

Readers:
- **Simulated rail** (`Providers/Blockchain/SimulatedRail.cs`): strict, every signal refuses.
- **Readiness** (`Observability/RealValueReadinessHealthCheck`): reports the posture label and uses
  `IsMainnetEnabled` for its per-chain platform-key sweep.
- **Operator attestation** (`OperatorAttestationPosture`): delegates, but ignores `mainnet-enabled`
  (its long-standing rule needs a URL; its tests pin that). Known gap, docs/node-operations/known-gaps.md.
- **KYC simulation** (`Services/Kyc/KycRuntimeSafety`) keeps its own Development + Simulated-mode + bridging-off
  rule and is not changed here (known gap).
