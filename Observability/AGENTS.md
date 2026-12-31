# Observability

`OpenTelemetryExtensions` owns trace and metric registration plus W3C request
correlation. Keep exporter configuration optional so a missing collector never
prevents startup. Domain code should create spans only for meaningful operations
and attach stable identifiers, never credentials, addresses containing private
material, raw payloads, signing data, query text, or exception messages. Failure
spans carry error status plus exception type only.

Exception logging policy and file-sink configuration live in
`Core/Diagnostics/AGENTS.md`. OpenTelemetry currently exports traces and metrics;
structured exception logs remain on the standard `ILogger` pipeline.

`OpenTelemetry:ServiceName` defaults to `AZOA.WebAPI`.
`OpenTelemetry:ExportEnabled` defaults to `true` and controls only registration
of the OTLP trace exporter and metric reader. Setting it to `false` keeps resource
metadata, activity sources, meters, ASP.NET/HTTP instrumentation and request
correlation available to local listeners. Integration hosts set it before eager
registration so their shutdown never depends on an external collector.
When export remains enabled, `OpenTelemetry:Otlp:Endpoint` and `Protocol` retain
their existing behavior: an omitted endpoint uses SDK defaults or its environment
override, and the application protocol defaults to gRPC (`http/protobuf` opts in).
An omitted endpoint is not a no-op; the SDK defaults to localhost.

These choices follow the packaged OpenTelemetry OTLP exporter 1.15.3 README
(`core-1.15.3`, repository commit `d622e6c7c899527638b53a6b06919859f5752add`):
`AddOtlpExporter` adds a batch trace processor or periodic metric reader, and its
HTTP/protobuf `HttpClientFactory` option supports an in-process transport in
`OpenTelemetryExtensionsTests`. The tests retain local collection and verify
default/explicit enablement versus explicit refusal without a real collector.

## Real-value readiness

`RealValueReadinessHealthCheck` is inert while
`Blockchain:Bridge:RealValueEnabled=false`, which keeps a fresh production node
bootable without custody secrets. Arming real value makes `/health` fail closed
unless the deployment explicitly selects the live Algorand provider and network,
configures a platform mnemonic and valid Algorand vault, and keeps the default
bridge mode on `Trusted`. It also requires an explicitly selected, available KYC
authority and `Kyc:SubmissionExpiryDays > 0`; real value cannot become ready
while approvals would be indefinite or new verification work is unavailable.
The general storage check covers the shared authoritative ledger. Wormhole is
not launch-ready and is not a configurable readiness bypass.

## §simulated-rail-health

`SimulatedRailHealthCheck` (`simulated-rail`, tag `blockchain`, deliberately not `ready`) reports the switch through
`SimulatedRail.Evaluate`: Healthy when off or served (with the in-process ledger's start time, since balances reset on
restart), Degraded when switched on but refused by the posture gate. Never Healthy while refused; never Unhealthy, because a
refused test rail must not take the live rails out of rotation. See `Providers/Blockchain/AGENTS.md` §simulated-rail.
`RealValueReadinessHealthCheck` names the shared posture label when bridging is off and uses
`RealValuePosture.IsMainnetEnabled` in its platform-key sweep (`Services/Posture/AGENTS.md`).

## Operator Alerting

`IOperatorAlertSink` (`Services/Notifications/IOperatorAlertSink.cs`) delivers best-effort
operational alerts without blocking or throwing on domain paths. The default implementation,
`EmailOperatorAlertSink`, sends alerts through the singleton `IOutboundEmailSender`
(Resend when configured, stub otherwise).

- `Alerts:OperatorEmail` — optional destination email address for operator alerts. When unset or
  whitespace, `EmailOperatorAlertSink` logs one structured warning and no-ops cleanly.
- `Alerts:CooldownMinutes` — per-key suppression window in minutes (default `15`). Tracked in a
  bounded in-process dictionary (max `500` keys; evicts expired entries first, then oldest) so
  alert storms never flood the mail provider.

Alert subjects and bodies carry only stable operational identifiers, severities, and reason
codes — never secrets, API keys, tokens, raw payloads, or PII. Current producers include
`CommerceNodeKeyBreaker` (circuit-open and webhook signature-failure burst) and
`CommerceHoldService` (transfer reversal failure during hold refund).
