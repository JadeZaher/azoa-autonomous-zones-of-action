# Diagnostics boundaries

## One owner for unhandled request exceptions

`DebugExceptionMiddleware` is the outer exception boundary. It emits one
`Critical` structured log and shapes the generic HTTP 500 response. The later
`JsonlExceptionMiddleware` observes completed 4xx/5xx responses only; it must not
catch or log exceptions, or each failure is recorded twice.

Lower layers return `AZOAResult<T>` for expected outcomes that callers can act
on, such as validation failures, compare-and-set conflicts, unavailable remote
features, or a provider's documented error result. Unexpected database,
serialization, provider, and programming exceptions bubble to the nearest host
boundary. Request middleware, hosted-service loop boundaries, and command-line
entrypoints are the places that log unexpected exceptions. When touching a
method, prune blanket `catch (Exception)` blocks that merely copy `ex.Message`
into an `AZOAResult<T>`; retain narrow catches only where the exception is a
documented, expected domain outcome.

Anonymous evidence endpoints can opt into `SuppressDebugExceptionDetails`.
`DebugExceptionMiddleware` still records the original exception once at
`Critical`, but its wire response stays generic even when process-wide debug
responses are enabled. Use this marker only for public surfaces whose error body
must never reveal infrastructure detail.

## Severity and sinks

.NET `Logging:LogLevel` is the common severity knob. The base configuration is
the medium-volume `Information` default, Development emits `Debug`, and
Production emits `Critical` only; unhandled exceptions are always `Critical`.
Console logging is the production default and carries W3C trace scopes.

The JSONL sink is enabled in Development and Production. Production records only
`Critical` entries by default; disable it explicitly when the platform's console
collector is the sole durable sink. Configure it through
`Diagnostics:JsonlExceptionLogger` or environment variables:

- `Enabled` activates the sink.
- `Directory` selects an absolute or application-relative path.

Do not add a sink-specific severity setting. `Logging:LogLevel` filters every
registered provider consistently, including JSONL.

The writer uses bounded admission and drains every accepted entry during a
normal host shutdown. A full or closed queue rejects the new entry explicitly;
it never evicts an accepted older entry. Queue, write, and forced-drain failures increment
`JsonlExceptionWriter.FailureCount` and emit a generic message directly to
standard error so reporting cannot recurse through `ILogger`. Entry-size
fallbacks are re-serialized summaries (or `{}` for an unusually tiny limit),
never sliced JSON text, so each persisted line remains valid JSON.

The provider consumes external scopes, so request id, method, path, status,
trace id, and span id survive into JSONL records. Redaction applies to configured
structured values, JSON-shaped messages, inner chains, and captured Surreal
parameters. Do not put secrets in exception types, stack-frame names, plain-text
exception messages, or unstructured scope values.

## Redaction

`JsonlExceptionLoggerOptions.RedactionKeys` is a case-insensitive key-substring deny-list. Beyond
credentials (password, token, secret, api key, mnemonic, private key) it covers personal and bank
fields by default — `email`, `first_name`, `last_name`, `birthday`, `date_of_birth`, `citizenship`,
`person_key`, `account_number`, `routing_number`, `id_number`, `ssn`, with their unseparated
spellings — because a SurrealForge fault attaches the failing query's parameters as
`SurrealParams`, and the KYC identity binding (`SurrealKycIdentityStore`) binds a person's name,
birthday, citizenship and person keys as `_binding_first_name`, `_binding_birthday`, and so on.
Typed `SurrealWriter` writes bind each column as `_f_<column>` (`_f_first_name`; a `User` write
binds `_f_email`), so the same substrings catch them. `email` is a substring match, so every
email-bearing key (`email_at_link`, `notification_email`) is redacted too. Matching is per parameter KEY; a value nested inside an object-valued
parameter is not inspected, so bind personal fields as their own named parameters. The
configuration binder appends to this list, so configuration can widen it but never drop a default.

Key-name matching cannot see a secret filed under an innocent key or pasted into a message, so
`RedactionFilter.RedactSecretValues` adds a value-pattern pass: `sk_live_`, `sk_test_`, `rk_live_`, `rk_test_`
and `whsec_` followed by `[A-Za-z0-9_]+` become `[REDACTED]`. It runs on JSON-shaped messages, inner chains
and exception messages (via `RedactJson`), the `SurrealStatement`, and every string value in `SurrealParams`,
including strings nested in dictionaries and lists. The prefix is the signal, so the rule ignores key names.
Coverage is the Stripe prefixes only; other provider key formats still need a deny-list key or a new pattern.

## OpenTelemetry

OpenTelemetry exports ASP.NET Core, HTTP-client, and custom AZOA/Surreal traces
and metrics. It does not replace `ILogger` exception records. Configure the OTLP
endpoint and protocol under `OpenTelemetry:Otlp`; leave the endpoint unset when
no collector is available. Export exception type and error status, but never an
exception message, request body, query text, or parameter value as a span tag.

## Member delivery redaction

Default redaction includes delivery, email and token keys. The handoff service encrypts
message/link bytes before any store call; database exception parameters therefore never
carry the raw invitation. Operator detail endpoints return no-store content only after
recent-operator authorization; do not log those response bodies.
