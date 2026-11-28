# Hosted OIDC screens

Plan: `docs/design/oidc-provider.md` §4. Routes: `/oidc/{login,create,consent,logout,error}`, `/account`, `/account/devices`; all in `PRIVATE_PREFIXES`.

- The frontend only ever holds `?request=<opaque id>`; the server computes `consentRequired`, the page cannot waive it.
- Credentials go through the existing `useAzoaAuth().login/register`; nothing here stores tokens or duplicates credential logic.
- `prompt=login` always shows the form (server checks `auth_time`); otherwise an existing session skips to consent. `prompt=create` goes to `/oidc/create`.
- Consent auto-completes when `consentRequired` is false (returning member).
- `/oidc/error` renders fixed copy by code and never links onward.
- Redirects after `complete`/`deny`/`endsession` go through `navigateToClient` (http/https only).
- Contract assumptions the backend must match (not in plan §2.1/§3.4): `POST connect/authorize/{id}/deny`, `GET api/stepup/enrolment-tokens/{approvalId}`, DTO field names in `oidcApi.ts`, `FRESH_LOGIN_REQUIRED` refusal code.
