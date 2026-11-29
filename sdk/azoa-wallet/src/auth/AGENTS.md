# `src/auth`: OIDC relying-party kit

Plan: `docs/design/oidc-provider.md` §5. WebCrypto only; no runtime dependency beyond `@msgpack/msgpack`.

## §verify
`verifyEs256Jwt` pins `alg=ES256` before key lookup (`none`/HS*/RS* never reach `JwksResolver`), requires a 64-byte raw `r||s` signature, and checks `iss`, `aud`, `exp`, `iat`, `nbf` with skew. `JwksResolver` refetches once on an unknown `kid`; known kids are cached for the resolver's life (a retired key stays trusted until the process/page restarts: add a max-age if that matters).

## §client
`state` is the key of the stored `{verifier, nonce}`; `takePending` deletes on read, so replayed, forged or expired callbacks fail `invalid_state` before any network call. The session lives in memory only; persistence is the host's choice. Identity is `iss`+`sub`, never `email`.

## §elements
Shadow DOM, one `<button>` / one status `<div>`, no `<input>`. Classes are built inside factory functions so importing the module under SSR never touches `HTMLElement`. `azoa-approve` polls the host's `status-url`, never AZOA directly (the API key stays on the host backend).

## §react
Mirrors `src/react/AGENTS.md` §provider: `identity` token via `useMemo`, reset during render, answers for a previous identity dropped via a committed ref, host callbacks wrapped in `callHost`. Default slots are borrowed from `src/react/slots.tsx`.

## §build
Needs `tsup.config.ts` entries `src/auth/index.ts`, `src/auth/react/index.ts`, `src/auth/node.ts` and the `use-client-directive` plugin extended to `dist/auth/react/index.{js,cjs}` (out of this lane).
