---
type: doc
scope: Services/DevKit
---

# Services/DevKit - developer-tool login (device-style pairing on API keys)

A developer tool (a CLI or an editor plugin) signs in as a member without ever handling a password or token: it starts a pairing,
the member types the short code on a signed-in page and approves, and the tool redeems a short-lived API key once. No OIDC client is
created or touched (OIDC tokens cannot call the API anyway) and `StepUp:RequiredActions` is unchanged.

## Protocol

1. `POST api/devkit/pairings` (anonymous, limiter `devkit-pairing`, `DevKit:PairingsPerHour` per address): `{ clientName, preset: "author", codeChallenge }`.
   The tool keeps a PKCE verifier (43-128 unreserved characters) and sends `codeChallenge = base64url(SHA-256(verifier))`.
   Answer: `pairingId` (128 random bits), `userCode` (8 characters from a 31-letter alphabet with no 0/O/1/I/L), `verificationUrl`,
   `intervalSeconds` (5), `expiresInSeconds` (600).
2. The member opens the page and TYPES the code (never pre-filled from a link). `GET api/devkit/pairings/lookup?code=` shows the sanitised
   client name, the permissions in plain words and a coarse requester hint (masked address, short client string).
3. `POST api/devkit/pairings/approve` or `/deny` with `{ code }`. First-party login only (`FirstPartyLogin`: no API key, no delegated token).
   Approve is refused unless the member's STORED role holds developer access (never the token claim) and the deployment is a test posture.
   Deny needs only a signed-in member, so a phishing code can always be killed.
4. `POST api/devkit/pairings/{pairingId}/token { codeVerifier }` (anonymous). Answers: `authorization_pending` 400, `slow_down` 429,
   `expired_token` 410, `access_denied` 403, `invalid_grant` 400 (unknown id, wrong verifier, already used), or 200 with the key once.
5. The key: name `AZOA DevKit (<client>)`, scopes fixed server-side to `dapp:develop` + `action:execute`, lifetime `DevKit:KeyLifetimeDays`
   (default 14, capped at 30), minted through `IApiKeyStore` at redeem time. `GET api/devkit/whoami` and `DELETE api/devkit/session`
   accept the API-key scheme only; the second revokes the calling key.

## Threats and what answers them

| Threat | Answer |
|---|---|
| Phisher gets a victim to approve the phisher's pairing | The key is redeemable only with the verifier the starting tool holds; the approval page lists the permissions and says to approve only after starting a sign-in yourself; 10 minute TTL; single use |
| Attacker who learns a pairing id | Verifier is compared (constant time, `CryptographicOperations.FixedTimeEquals` over hashed S256 challenge) before any status is revealed, so a wrong verifier sees only `invalid_grant` |
| Guessing the 8-character code | ~39 bits, 10 minute life; every lookup or decision inserts an attempt marker FIRST then counts the member's markers in the window, so parallel guesses cannot share one slot; the 6th wrong code in 10 minutes is refused even when it is right; a found code deletes its marker; answers are only found / not found |
| Double redeem | `TryRedeemAsync` is one guarded UPDATE (`status = approved AND expires_at > now` -> `redeemed`); of N concurrent redeems exactly one affects a row and only that caller mints. A mint failure after the swap needs a fresh pairing (fail closed, never two keys) |
| Key leaks | The raw key exists only in the 200 response (`Cache-Control: no-store`); the pairing stores only hashes of the code and challenge; the key is never logged |
| A DevKit key spawns more keys | `POST api/apikey` is `FirstPartyLogin`, which authenticates through the login-token scheme only; `DevKitPairingFlowTests` proves a DevKit key is refused |
| Wider scope than the preset | Scopes come from `DevKitPresets.AuthorScopes`, never from the request; the only preset is `author` |
| Real-value deployments | Start, approve and redeem all re-evaluate `OperatorAttestationPosture` and refuse outside a test posture; an unreadable posture is not a test posture |
| Demotion while the tool waits | Redeem reads the stored role again before minting |

## State

`devkit_pairing` (record key = pairing id; unique index on the code hash): status `pending | approved | denied | redeemed`, expiry, the hashes,
requester hint, who decided, last poll time. `devkit_code_attempt`: one marker row per member attempt (see the table above).
`slow_down` is a guarded UPDATE of `last_polled_at` (`null` or older than the interval), so it is atomic too.

## Settings (`DevKit:*`)

| Key | Default | Meaning |
|---|---|---|
| `Enabled` | `true` | off switch; routes refuse outside a test posture whatever this says |
| `PairingTtlSeconds` | 600 | 30-900 |
| `PollIntervalSeconds` | 5 | 0-60; 0 disables the throttle (tests) |
| `KeyLifetimeDays` | 14 | 1-30 |
| `WrongCodeCeiling` / `AttemptWindowMinutes` | 5 / 10 | per member |
| `PairingsPerHour` | 30 | per client address |
| `VerificationBaseUrl` | `Auth:FrontendBaseUrl` | origin of the approval page (`/devkit-pair`) |

## Deferred

- No purge of expired pairings or old attempt markers yet; the start limiter bounds growth. Add a hosted sweep when the table is large enough to matter.
- The key is not tagged `source=devkit`: `ApiKey` has no column for it and adding one to a shipped table needs a baseline. The name prefix `AZOA DevKit (` is the marker.
- The per-pairing wrong-code counter in the design is a per-member counter: a wrong code names no pairing, so the member is the only identity to bind it to.
- The approval page (`frontend/.../devkit-pair`) and the local MCP server are separate slices.
