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
2. The member opens the page and TYPES the code (never pre-filled from a link). `POST api/devkit/pairings/lookup { code }` (a POST, never a query string: codes in URLs land in access logs, proxy logs and client debug logs) shows the sanitised
   client name, the permissions in plain words and the key lifetime in days, a coarse requester hint (masked address only; request text such as User-Agent never reaches the screen).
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
| Guessing the 8-character code | ~39 bits, 10 minute life; one counter row per member per fixed 10 minute window (`devkit_code_attempt`, key = member + window number), incremented by compare-and-set so parallel guesses cannot share a slot; at the ceiling nothing is written, so retries neither extend the lockout nor grow the table; the 6th entry in a window is refused even when right; a found code gives its slot back; answers are only found / not found |
| Double redeem | `TryRedeemAsync` is one guarded UPDATE (`status = approved AND expires_at > now` -> `redeemed`); of N concurrent redeems exactly one affects a row and only that caller mints. A mint failure after the swap needs a fresh pairing (fail closed, never two keys) |
| Key leaks | The raw key exists only in the 200 response (`Cache-Control: no-store`); the pairing stores only hashes of the code and challenge; the key is never logged |
| A DevKit key spawns more keys | `POST api/apikey` is `FirstPartyLogin`, which authenticates through the login-token scheme only; `DevKitPairingFlowTests` proves a DevKit key is refused |
| Wider scope than the preset | Scopes come from `DevKitPresets.AuthorScopes`, never from the request; the only preset is `author` |
| Real-value deployments | Start, approve and redeem all re-evaluate `OperatorAttestationPosture` and refuse outside a test posture; an unreadable posture is not a test posture |
| Demotion while the tool waits | Redeem reads the stored role again before minting |

## State

`devkit_pairing` (record key = pairing id; unique index on the code hash): status `pending | approved | denied | redeemed`, expiry, the hashes,
requester hint, who decided, last poll time. `devkit_code_attempt`: one counter row per member per window (see the table above).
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
| `VerificationBaseUrl` | first valid of `Auth:FrontendBaseUrl`, `Oidc:FrontendBaseUrl` (never the claim-invite `HostedBaseUrl`: that is another page for another purpose, and its default would send a bare node to the project domain) | origin of the approval page (`/devkit-pair`). Only a bare absolute https origin counts (http on loopback for local dev); a path, query, userinfo or relative value is skipped. If none qualifies `POST api/devkit/pairings` answers 503 `DEVKIT_NOT_CONFIGURED` instead of a relative link: the login CLI (`judgeVerificationUrl`) rejects relative links, and the first live deploy broke on one |

## Reserved key names

`ApiKeyController.Create` refuses names starting with `AZOA DevKit` (case-insensitive, after trim and NFKC), so the prefix identifies keys minted by this flow. The DevKit mint path does not go through the controller. There is no key rename route; rotate keeps the name.

## Sweep and deployment notes

`DevKitSweepWorker` (hosted, first run after 1 minute, then every 10) deletes pairings 1 hour past expiry and stale attempt counters in batches of 200 and stays quiet on failure (expired rows are inert). Startup logs one warning when `DevKit:Enabled` is true and forwarded-header handling is off: behind a proxy the per-address limiter would collapse to one bucket.

## Accepted

- Mint after redeem: the pairing is consumed first, then the key is created. If the mint fails the tool starts a new pairing. This order is intended: the alternative risks two keys. A key row created without its scopes is deleted in the failure path, and the log carries only fixed text and the exception type.
- L3 and L4 of the security review of PR #54 are accepted as they stand.

## Deferred

- The key is not tagged `source=devkit`: `ApiKey` has no column for it and adding one to a shipped table needs a baseline. The name prefix `AZOA DevKit (` is the marker.
- The per-pairing wrong-code counter in the design is a per-member counter: a wrong code names no pairing, so the member is the only identity to bind it to.
- The approval page (`frontend/.../devkit-pair`) and the local MCP server are separate slices.
